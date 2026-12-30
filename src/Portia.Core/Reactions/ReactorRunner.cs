namespace Cntryl.Portia;

/// <summary>Runs reactions and persists progress through the reactor's constructor dependency.</summary>
/// <param name="reader">Reads the durable events the reactor consumes.</param>
/// <param name="principals">
///     Selects the system principal each reaction runs as, or
///     <see langword="null" /> to use Portia's own system principal.
/// </param>
/// <param name="timeProvider">
///     The clock reaction executions are stamped with, or
///     <see langword="null" /> to use <see cref="TimeProvider.System" />.
/// </param>
sealed class ReactorRunner(
    IDomainEventReader reader,
    IReactorPrincipalProvider? principals = null,
    TimeProvider? timeProvider = null)
{
    // Leaves most of the shortest default stop grace, five seconds, for the rest of the worker's cleanup.
    static readonly TimeSpan StopSaveTimeout = TimeSpan.FromSeconds(2);
    readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    readonly IReactorPrincipalProvider _principals = principals ?? new SystemReactorPrincipalProvider();
    readonly IDomainEventReader _reader = reader ?? throw new ArgumentNullException(nameof(reader));

    /// <summary>
    ///     Processes one bounded pass. Generated reactors save progress after each successful batch. A
    ///     failure or a stop inside a batch saves the events already handled. A crash can replay external effects.
    /// </summary>
    /// <param name="reactor">The reactor to run.</param>
    /// <param name="checkpoint">The authoritative progress the pass starts from.</param>
    /// <param name="maxBatchSize">The upper bound on events per committed batch. The pass budget remains independent.</param>
    /// <param name="ct">A token that can cancel the operation.</param>
    /// <returns>The progress reached by this pass. Resume from it until a pass makes no progress.</returns>
    /// <exception cref="InvalidOperationException">The principal provider returned a non-system principal.</exception>
    public async ValueTask<ProjectionCheckpoint> RunAsync(
        Reactor reactor,
        ProjectionCheckpoint checkpoint,
        int maxBatchSize = 512,
        CancellationToken ct = default
    )
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBatchSize);
        return await RunPassAsync(reactor, checkpoint,
            ProjectionRunOptions.Default with { MaxBatchSize = maxBatchSize }, ct).ConfigureAwait(false);
    }

    /// <summary>Processes a bounded pass using the supplied batch and pass limits.</summary>
    public async ValueTask<ProjectionCheckpoint> RunPassAsync(
        Reactor reactor,
        ProjectionCheckpoint checkpoint,
        ProjectionRunOptions options,
        CancellationToken ct = default
    )
        => (await ExecutePassAsync(reactor, checkpoint, options, ct: ct).ConfigureAwait(false)).Checkpoint;

    internal async ValueTask<ProjectionPassResult> ExecutePassAsync(
        Reactor reactor,
        ProjectionCheckpoint checkpoint,
        ProjectionRunOptions options,
        IProjectionCheckpointStore? checkpointStore = null,
        CancellationToken ct = default
    )
    {
        ArgumentNullException.ThrowIfNull(reactor);

        if (reactor.Pattern.IsTenantTemplate)
        {
            throw new InvalidOperationException(
                "An unbound tenant stream template cannot be run manually. Register it as a PerTenant workload.");
        }

        ArgumentNullException.ThrowIfNull(options);
        options.Validate();

        var checkpoints = checkpointStore ?? reactor.Checkpoints;

        if (checkpoints is not IConditionalProjectionCheckpointStore conditional)
        {
            throw new InvalidOperationException(
                $"Reactor checkpoint store '{checkpoints.GetType().FullName}' must implement " +
                $"{nameof(IConditionalProjectionCheckpointStore)} for conditional compare-and-advance saves.");
        }

        var actor = PrincipalSnapshot.Copy(_principals.GetPrincipal(reactor.Name));

        if (!RequestActor.IsSystem(actor))
        {
            throw new InvalidOperationException("A reactor principal provider must return a system principal.");
        }

        var startingCheckpoint = checkpoint;
        var identity = new CheckpointIdentity(reactor.Name, reactor.Pattern);
        var effectIdentity = reactor.EffectIdentity;
        var batchSize = reactor.IsBatch || reactor.SupportsCheckpointBatching ? options.MaxBatchSize : 1;
        var records = new List<DomainEventRecord>();
        var bufferedBytes = 0;
        var processed = 0;
        var budgetExhausted = false;
        var sourceCheckpoints = checkpoints as IReactionCheckpointSourceStore;
        var trace = ProcessorPassTrace.Start(reactor.Name, "reactor", options);
        await using var source = new ProcessorEventStream(_reader, identity, checkpoint, ct);

        try
        {
            if (checkpoint != ProjectionCheckpoint.Start && sourceCheckpoints is not null)
                await VerifyResumeAsync().ConfigureAwait(false);

            if (sourceCheckpoints is not null && _reader is IFilteredProcessorSource filtered && reactor.EventTypes.Count > 0)
            {
                var outcome = await TryRunFilteredAsync(filtered).ConfigureAwait(false);

                if (outcome is { } filteredResult)
                    return filteredResult;
            }

            while (await ReadNextAsync().ConfigureAwait(false))
            {
                var payloadBytes = source.PayloadBytes;

                if (records.Count != 0 && payloadBytes > ProcessorEventStream.MaxBatchPayloadBytes - bufferedBytes)
                    await CommitBufferedAsync().ConfigureAwait(false);

                records.Add(source.Current);
                bufferedBytes += payloadBytes;
                processed++;

                if (records.Count == batchSize || bufferedBytes >= ProcessorEventStream.MaxBatchPayloadBytes)
                    await CommitBufferedAsync().ConfigureAwait(false);

                if (processed >= options.MaxEventsPerPass ||
                    records.Count == 0 && options.ShouldYield?.Invoke() == true)
                {
                    budgetExhausted = true;
                    break;
                }
            }

            if (records.Count != 0)
                await CommitBufferedAsync().ConfigureAwait(false);

            source.Checkpoint = checkpoint;
            return new ProjectionPassResult(checkpoint, budgetExhausted && checkpoint != startingCheckpoint, processed);
        }
        catch (OperationCanceledException ex) when (ct.IsCancellationRequested)
        {
            source.Failure = ex;
            throw;
        }
        catch (ProcessorFailureException ex)
        {
            source.Failure = ex;
            throw;
        }
        catch (Exception ex)
        {
            var failure = new ProcessorFailureException(identity, checkpoint, ProcessorFailureStage.Reading,
                innerException: ex);
            source.Failure = failure;
            throw failure;
        }

        async ValueTask CommitBufferedAsync()
        {
            checkpoint = await CommitAsync().ConfigureAwait(false);
            source.Checkpoint = checkpoint;
            bufferedBytes = 0;
            options.RecordProgress?.Invoke();
        }

        async ValueTask<ProjectionPassResult?> TryRunFilteredAsync(IFilteredProcessorSource filtered)
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                options.ObserveStage?.Invoke("source_read");
                var remaining = Math.Min(batchSize, options.MaxEventsPerPass - processed);
                var page = await filtered.ReadProcessorPageAsync(reactor.Pattern, checkpoint.Cursor, reactor.EventTypes, remaining, ct)
                    .ConfigureAwait(false);

                if (page is null)
                    return processed == 0 ? null : new ProjectionPassResult(checkpoint, ContinueImmediately: true, processed);

                if (page.Scanned == 0)
                    return new ProjectionPassResult(checkpoint, ContinueImmediately: false, processed);

                if (page.Source is null || page.Scanned < 0 || page.Scanned > remaining || page.NextCursor == checkpoint.Cursor)
                    throw new InvalidEventCursorException();

                checkpoint = await CommitAsync(page).ConfigureAwait(false);
                source.Checkpoint = checkpoint;
                processed += page.Scanned;
                options.RecordProgress?.Invoke();

                if (page.CaughtUp || processed >= options.MaxEventsPerPass || options.ShouldYield?.Invoke() == true)
                    return new ProjectionPassResult(checkpoint, ContinueImmediately: !page.CaughtUp, processed);
            }
        }

        async ValueTask VerifyResumeAsync()
        {
            var position = await sourceCheckpoints!.ReadCheckpointSourceAsync(identity, checkpoint, ct).ConfigureAwait(false);

            if (position is null || !await position.MatchesAsync(_reader, ct).ConfigureAwait(false))
                throw new InvalidOperationException("The reactor checkpoint's source record is missing or has changed.");
        }

        IReactorContext CreateContext(DomainEventRecord record) =>
            ReactionExecutionContext.FromSystemSnapshot(record, actor, _clock, effectIdentity);

        ValueTask<bool> ReadNextAsync()
        {
            options.ObserveStage?.Invoke("source_read");
            return source.MoveNextAsync();
        }

        async ValueTask<ProjectionCheckpoint> CommitAsync(FilteredProcessorPage? page = null)
        {
            var started = PortiaTelemetry.StartTimestamp();
            var batch = page?.Events ?? records;
            var count = batch.Count;
            var first = count == 0 ? null : batch[0];
            var last = count == 0 ? null : batch[^1];
            var next = new ProjectionCheckpoint(page?.NextCursor ?? last!.NextCursor);
            var lastOccurrence = page?.Source?.OccurredOn ?? last!.Event.Metadata.OccurredOn;
            var outcome = "success";
            var stage = ProcessorFailureStage.Handling;
            var handled = 0;
            var progress = checkpoint;
            using var span = trace?.StartBatch(batch, batchSize, lastOccurrence);

            try
            {
                options.ObserveStage?.Invoke("handler");
                span?.Enter(ProcessorBatchTrace.Handler);
                ct.ThrowIfCancellationRequested();

                // Filtered gaps split handler calls, but the page remains one unit of progress.
                if (reactor.IsBatch && count != 0)
                {
                    await ReactBatchAsync().ConfigureAwait(false);
                    handled = count;
                    ct.ThrowIfCancellationRequested();
                }

                // Single-event handlers can keep the successful prefix of a failed batch.
                while (handled < count)
                {
                    ct.ThrowIfCancellationRequested();
                    var record = batch[handled];

                    if (page is null && !Handles(record))
                    {
                        DomainEventValidation.Validate(record.Event);
                        handled++;
                        continue;
                    }

                    var result = await reactor.ReactAsync([CreateContext(record)], ct).ConfigureAwait(false);

                    if (result.IsSuccess)
                        handled++;

                    CheckResult(result);
                }

                stage = ProcessorFailureStage.Committing;
                options.ObserveStage?.Invoke("checkpoint_commit");
                span?.Enter(ProcessorBatchTrace.Commit);

                await SaveAsync(next, last, page?.Source?.Position, ct).ConfigureAwait(false);
                progress = next;
                records.Clear();
                return next;
            }
            catch (Exception exception)
            {
                span?.EndStage();
                var outcomeUnknown = stage == ProcessorFailureStage.Committing &&
                                     exception is not ProjectionConcurrencyException;
                outcome = outcomeUnknown ? "commit_unknown" : PortiaTelemetry.ExceptionOutcome(exception, ct);

                var stopping = exception is OperationCanceledException && ct.IsCancellationRequested;
                var unsaved = handled > 0 && (stopping || stage == ProcessorFailureStage.Handling)
                    ? await SaveHandledAsync(stopping).ConfigureAwait(false)
                    : null;

                if (stopping)
                {
                    if (unsaved is not null)
                        ProcessorFailureException.RecordCleanup(exception, unsaved);

                    throw;
                }

                if (stage == ProcessorFailureStage.Handling && !reactor.IsBatch && handled < count)
                    first = last = batch[handled];

                var known = exception as ProcessorFailureException;
                var diagnostic = new ProcessorFailureException(identity, progress, stage, first, last,
                    known is null
                        ? UninitializedResult.Is(exception)
                            ? UninitializedResult.ReturnedBy("reactor", reactor.ComponentType, exception)
                            : exception
                        : known.InnerException, known?.Error)
                {
                    CommitOutcomeUnknown = outcomeUnknown
                };

                if (unsaved is not null)
                    ProcessorFailureException.RecordCleanup(diagnostic, unsaved);

                throw diagnostic;
            }
            finally
            {
                // Only events behind the checkpoint count, because the lag measures the checkpoint.
                var committed = outcome == "success" ? lastOccurrence
                    : progress != checkpoint ? batch[handled - 1].Event.Metadata.OccurredOn : (DateTimeOffset?)null;
                span?.Settle(outcome);
                PortiaTelemetry.ProcessorBatchFinished(started, reactor.Name, "reactor", outcome,
                    committed is null ? 0 : handled, committed);
            }

            bool Handles(DomainEventRecord record)
            {
                var types = reactor.EventTypes;

                for (var index = 0; index < types.Count; index++)
                {
                    if (types[index].IsInstanceOfType(record.Event))
                        return true;
                }

                return types.Count == 0;
            }

            async ValueTask ReactBatchAsync()
            {
                var start = 0;

                if (page?.GroupStarts is { } starts)
                {
                    foreach (var end in starts)
                    {
                        await ReactGroupAsync(start, end).ConfigureAwait(false);
                        ct.ThrowIfCancellationRequested();
                        start = end;
                    }
                }

                await ReactGroupAsync(start, count).ConfigureAwait(false);
            }

            async ValueTask ReactGroupAsync(int start, int end)
            {
                var contexts = new IReactorContext[end - start];

                for (var index = start; index < end; index++)
                    contexts[index - start] = CreateContext(batch[index]);

                var result = await reactor.ReactAsync(contexts, ct).ConfigureAwait(false);

                if (!result.IsSuccess)
                    CheckResult(result);
            }

            void CheckResult(Result result)
            {
                ct.ThrowIfCancellationRequested();

                if (!result.IsSuccess)
                    throw new ProcessorFailureException(identity, checkpoint, stage, error: result.Error);
            }

            // Returns why progress could not be saved. The handled events then replay, and the original
            // failure or stop stays the one reported.
            async ValueTask<Exception?> SaveHandledAsync(bool stopping)
            {
                // A worker that lost its ownership can already have a successor, which would have to repeat its
                // batch if the progress it started from changed.
                if (stopping && options.OwnershipLost.IsCancellationRequested)
                    return null;

                // The stop has already cancelled the pass, so this save gets its own short limit.
                using var timeout = stopping ? new CancellationTokenSource(StopSaveTimeout, _clock) : null;
                using var limit = timeout is null ? null
                    : CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, options.OwnershipLost);
                var completed = batch[handled - 1];
                var saved = new ProjectionCheckpoint(completed.NextCursor);

                try
                {
                    await SaveAsync(saved, completed, null, limit?.Token ?? ct)
                        .ConfigureAwait(false);
                }
                catch (Exception failure)
                {
                    return failure;
                }

                progress = saved;
                source.Checkpoint = saved;
                options.RecordProgress?.Invoke();
                return null;
            }

            ValueTask SaveAsync(
                ProjectionCheckpoint reached,
                DomainEventRecord? record,
                DomainEventPosition? position,
                CancellationToken token
            ) =>
                sourceCheckpoints is null
                    ? conditional.SaveAsync(identity, checkpoint, reached, token)
                    : sourceCheckpoints.SaveAsync(identity, checkpoint, reached, position ?? DomainEventPosition.FromRecord(record!), token);
        }
    }
}
