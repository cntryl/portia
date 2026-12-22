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
    readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    readonly IReactorPrincipalProvider _principals = principals ?? new SystemReactorPrincipalProvider();
    readonly IDomainEventReader _reader = reader ?? throw new ArgumentNullException(nameof(reader));

    /// <summary>
    ///     Processes one bounded pass. Generated reactors save progress after each successful batch.
    ///     Failures can replay external effects.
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
        => (await ExecutePassAsync(null, reactor, checkpoint, options, ct: ct).ConfigureAwait(false)).Checkpoint;

    // The journaled forms of a pass. Hosting supplies the workload's operational session here, so whether
    // a pass is journaled is decided by its caller's arguments and never by state set on the runner.
    internal async ValueTask<ProjectionCheckpoint> RunAsync(
        OperationalSession session,
        Reactor reactor,
        ProjectionCheckpoint checkpoint,
        int maxBatchSize = 512,
        CancellationToken ct = default
    )
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBatchSize);
        return (await ExecutePassAsync(session, reactor, checkpoint,
            ProjectionRunOptions.Default with { MaxBatchSize = maxBatchSize }, ct: ct).ConfigureAwait(false)).Checkpoint;
    }

    internal async ValueTask<ProjectionCheckpoint> RunPassAsync(
        OperationalSession session,
        Reactor reactor,
        ProjectionCheckpoint checkpoint,
        ProjectionRunOptions options,
        CancellationToken ct = default
    )
        => (await ExecutePassAsync(session, reactor, checkpoint, options, ct: ct).ConfigureAwait(false)).Checkpoint;

    internal async ValueTask<ProjectionPassResult> ExecutePassAsync(
        OperationalSession? session,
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
        var journal = checkpoints as IOperationalReactionCheckpointStore;
        var conditional = checkpoints as IConditionalProjectionCheckpointStore;

        if (session is not null && journal is null)
            throw new InvalidOperationException("Operations requires the registered operational reactor checkpoint store.");

        if (session is null && conditional is null)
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
        // The events of a failed batch run one at a time, so a block names only the event that fails.
        var isolating = !reactor.IsBatch && session?.IsIsolating(checkpoint) == true;
        var isolated = false;
        var batchSize = BatchSize();
        var contexts = new List<IReactorContext>();
        var processed = 0;
        var budgetExhausted = false;
        var sourceCheckpoints = session is null
            ? checkpoints as IReactionCheckpointSourceStore
            : null;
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
                AddContext(source.Current);
                processed++;

                if (contexts.Count == batchSize)
                {
                    checkpoint = await CommitAsync().ConfigureAwait(false);
                    source.Checkpoint = checkpoint;

                    if (isolated)
                        return new ProjectionPassResult(checkpoint, ContinueImmediately: true, processed - batchSize);

                    options.RecordProgress?.Invoke();

                    if (isolating)
                    {
                        isolating = session!.IsIsolating(checkpoint);
                        batchSize = BatchSize();
                    }
                }

                if (processed >= options.MaxEventsPerPass ||
                    contexts.Count == 0 && options.ShouldYield?.Invoke() == true)
                {
                    budgetExhausted = true;
                    break;
                }
            }

            if (contexts.Count != 0)
            {
                var pending = contexts.Count;
                checkpoint = await CommitAsync().ConfigureAwait(false);
                source.Checkpoint = checkpoint;

                if (isolated)
                    return new ProjectionPassResult(checkpoint, ContinueImmediately: true, processed - pending);

                options.RecordProgress?.Invoke();
            }

            source.Checkpoint = checkpoint;
            session?.EnsureRecoveryCompleted(checkpoint);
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
        catch (OperationalJournalConfigurationException ex)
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

                foreach (var record in page.Events)
                    AddContext(record);

                checkpoint = await CommitAsync(page).ConfigureAwait(false);
                source.Checkpoint = checkpoint;
                processed += page.Scanned;
                options.RecordProgress?.Invoke();

                if (page.CaughtUp || processed >= options.MaxEventsPerPass || options.ShouldYield?.Invoke() == true)
                    return new ProjectionPassResult(checkpoint, ContinueImmediately: !page.CaughtUp, processed);
            }
        }

        int BatchSize() => !isolating && (reactor.IsBatch || reactor.SupportsCheckpointBatching) ? options.MaxBatchSize : 1;

        async ValueTask VerifyResumeAsync()
        {
            var position = await sourceCheckpoints!.ReadCheckpointSourceAsync(identity, checkpoint, ct).ConfigureAwait(false);

            if (position is not null && !await position.MatchesAsync(_reader, ct).ConfigureAwait(false))
                throw new InvalidOperationException("The reactor checkpoint's source record is missing or has changed.");
        }

        void AddContext(DomainEventRecord record) =>
            contexts.Add(ReactionExecutionContext.FromSystemSnapshot(record, actor, _clock, effectIdentity));

        ValueTask<bool> ReadNextAsync()
        {
            options.ObserveStage?.Invoke("source_read");
            return source.MoveNextAsync();
        }

        async ValueTask<ProjectionCheckpoint> CommitAsync(FilteredProcessorPage? page = null)
        {
            var started = PortiaTelemetry.StartTimestamp();
            var count = contexts.Count;
            var first = count == 0 ? null : contexts[0].Source;
            var last = count == 0 ? null : contexts[^1].Source;
            var next = new ProjectionCheckpoint(page?.NextCursor ?? last!.NextCursor);
            var outcome = "success";
            var stage = ProcessorFailureStage.Beginning;
            var records = session is null && trace is null ? null : contexts.ConvertAll(static context => context.Source);
            using var span = trace?.StartBatch(records!, batchSize);

            try
            {
                if (session is { } operations)
                {
                    options.ObserveStage?.Invoke("journal_attempt");
                    span?.Enter(ProcessorBatchTrace.JournalStart);
                    _ = await operations.BeginAsync(records!, checkpoint, ct).ConfigureAwait(false);
                }

                stage = ProcessorFailureStage.Handling;
                options.ObserveStage?.Invoke("handler");
                span?.Enter(ProcessorBatchTrace.Handler);
                ct.ThrowIfCancellationRequested();
                using var observation = session?.Observe();

                if (session is not null)
                {
                    foreach (var context in contexts)
                    {
                        ProcessingObservation.Record("execution", reactor.Name,
                            context.Source.Event.Metadata.EventId.ToString(),
                            context.ExecutionId.ToString(), "started");
                    }
                }

                if (count > 0)
                {
                    var result = await reactor.ReactAsync(contexts, ct).ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();

                    if (!result.IsSuccess)
                        throw new ProcessorFailureException(identity, checkpoint, stage, first, last, error: result.Error);
                }

                stage = ProcessorFailureStage.Committing;
                options.ObserveStage?.Invoke("checkpoint_commit");
                span?.Enter(ProcessorBatchTrace.Commit);

                if (page is not null)
                    await sourceCheckpoints!.SaveAsync(identity, checkpoint, next, page.Source!, ct).ConfigureAwait(false);
                else if (session is { } operational)
                    await operational.CommitReactionAsync(journal!, checkpoint, next, ct).ConfigureAwait(false);
                else
                    await conditional!.SaveAsync(identity, checkpoint, next, ct).ConfigureAwait(false);

                contexts.Clear();
                return next;
            }
            catch (Exception exception)
            {
                span?.EndStage();
                var outcomeUnknown = stage == ProcessorFailureStage.Committing &&
                                     exception is not (ProjectionConcurrencyException or OperationalJournalSizeException);
                outcome = outcomeUnknown ? "commit_unknown" : PortiaTelemetry.ExceptionOutcome(exception, ct);

                if (exception is OperationCanceledException && ct.IsCancellationRequested)
                    throw;

                var failure = exception as ProcessorFailureException
                              ?? new ProcessorFailureException(identity, checkpoint, stage, first, last,
                                  UninitializedResult.Is(exception)
                                      ? UninitializedResult.ReturnedBy("reactor", reactor.ComponentType, exception)
                                      : exception);
                failure.CommitOutcomeUnknown = outcomeUnknown;

                if (session is { } operations)
                {
                    // An approved repair replays exactly its sources, so its failure settles the whole set.
                    isolated = stage == ProcessorFailureStage.Handling && count > 1 && !reactor.IsBatch
                               && operations.ActivePlan is null && !FatalFailure.Contains(failure);
                    await operations.RecordFailureAsync(failure, null, ct, outcomeUnknown, isolated).ConfigureAwait(false);

                    if (isolated)
                    {
                        contexts.Clear();
                        return checkpoint;
                    }
                }

                throw failure;
            }
            finally
            {
                // Only a committed batch processed its events and moved the checkpoint the lag measures.
                var committed = outcome == "success";
                span?.Settle(outcome);
                PortiaTelemetry.ProcessorBatchFinished(started, reactor.Name, "reactor", outcome,
                    committed ? count : 0, committed ? last?.Event.Metadata.OccurredOn : null);
            }
        }
    }
}
