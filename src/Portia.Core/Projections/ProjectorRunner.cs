using System.Runtime.ExceptionServices;

namespace Cntryl.Portia;

/// <summary>
///     Runs datastore-agnostic projectors in bounded, checkpointed batches.
/// </summary>
/// <param name="reader">The domain-event reader.</param>
sealed class ProjectorRunner(IDomainEventReader reader)
{
    readonly IDomainEventReader _reader = reader ?? throw new ArgumentNullException(nameof(reader));

    /// <summary>
    ///     Projects one bounded pass beginning at a checkpoint. Resume from the returned checkpoint until a pass makes no progress.
    /// </summary>
    /// <param name="projector">The projector to run.</param>
    /// <param name="checkpoint">The first scope offset to read.</param>
    /// <param name="options">The transactional batch size and source-record pass budget.</param>
    /// <param name="ct">A token that can cancel the operation.</param>
    /// <returns>The checkpoint after the last committed batch in this pass; unchanged when no progress was made.</returns>
    public async ValueTask<ProjectionCheckpoint> RunAsync(
        Projector projector,
        ProjectionCheckpoint checkpoint,
        ProjectionRunOptions? options = null,
        CancellationToken ct = default
    )
        => (await RunPassAsync(null, projector, checkpoint, options, ct).ConfigureAwait(false)).Checkpoint;

    // The journaled form of a pass. Hosting supplies the workload's operational session here, so whether
    // a pass is journaled is decided by its caller's arguments and never by state set on the runner.
    internal async ValueTask<ProjectionCheckpoint> RunAsync(
        OperationalSession session,
        Projector projector,
        ProjectionCheckpoint checkpoint,
        ProjectionRunOptions? options = null,
        CancellationToken ct = default
    )
        => (await RunPassAsync(session, projector, checkpoint, options, ct).ConfigureAwait(false)).Checkpoint;

    internal async ValueTask<ProjectionPassResult> RunPassAsync(
        OperationalSession? session,
        Projector projector,
        ProjectionCheckpoint checkpoint,
        ProjectionRunOptions? options = null,
        CancellationToken ct = default
    )
    {
        ArgumentNullException.ThrowIfNull(projector);

        if (projector.Pattern.IsTenantTemplate)
        {
            throw new InvalidOperationException(
                "An unbound tenant stream template cannot be run manually. Register it as a PerTenant workload.");
        }


        options ??= ProjectionRunOptions.Default;
        options.Validate();

        var startingCheckpoint = checkpoint;
        var batchSize = options.MaxBatchSize;
        projector.ValidateStore();
        var identity = projector.Identity;
        IVersionedProjectionStore? versioned = null;

        if (identity.Version is { } version)
        {
            options.ObserveStage?.Invoke("prepare_version");
            versioned = (IVersionedProjectionStore)projector.Store;
            await versioned.PrepareVersionAsync(identity, version, options.VersionOwner ?? new ProjectionVersionOwner(), _reader, ct)
                .ConfigureAwait(false);
        }

        options.ObserveStage?.Invoke("verify_resume");
        await VerifyResumeAsync(projector.Store, identity, checkpoint, ct).ConfigureAwait(false);
        var trace = ProcessorPassTrace.Start(projector.Name, "projector", options);

        if (session is null && versioned is null && !options.CheckIdle && projector.EventTypes.Count > 0 &&
            projector.Store is IProjectionSourceStore or IFilteredProjectionCheckpointStore && _reader is IFilteredProcessorSource filtered)
        {
            var result = await TryRunFilteredPassAsync(filtered, projector, checkpoint, options, trace, ct).ConfigureAwait(false);

            if (result is { } filteredResult)
                return filteredResult;
        }

        var records = new List<DomainEventRecord>(Math.Min(batchSize, options.MaxEventsPerPass));
        var processed = 0;
        var budgetExhausted = false;
        await using var source = new ProcessorEventStream(_reader, identity, checkpoint, ct);

        try
        {
            while (await ReadNextAsync().ConfigureAwait(false))
            {
                if (options.CheckIdle)
                    return new ProjectionPassResult(checkpoint, ContinueImmediately: true);

                var record = source.Current;
                records.Add(record);
                processed++;

                if (records.Count == batchSize)
                {
                    options.ObserveStage?.Invoke("projection_batch");
                    checkpoint = await CommitAsync(session, projector, records, checkpoint, identity, trace, batchSize, ct)
                        .ConfigureAwait(false);
                    source.Checkpoint = checkpoint;
                    options.RecordProgress?.Invoke();
                }

                if (processed >= options.MaxEventsPerPass ||
                    records.Count == 0 && options.ShouldYield?.Invoke() == true)
                {
                    budgetExhausted = true;
                    break;
                }
            }

            if (records.Count != 0)
            {
                options.ObserveStage?.Invoke("projection_batch");
                checkpoint = await CommitAsync(session, projector, records, checkpoint, identity, trace, batchSize, ct)
                    .ConfigureAwait(false);
                options.RecordProgress?.Invoke();
            }

            source.Checkpoint = checkpoint;
            session?.EnsureRecoveryCompleted(checkpoint);

            if (versioned is not null)
            {
                options.ObserveStage?.Invoke("activate_version");
                await versioned.ActivateVersionAsync(checkpoint, !budgetExhausted, ct).ConfigureAwait(false);
            }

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

        ValueTask<bool> ReadNextAsync()
        {
            options.ObserveStage?.Invoke("source_read");
            return source.MoveNextAsync();
        }
    }

    static async ValueTask<ProjectionPassResult?> TryRunFilteredPassAsync(
        IFilteredProcessorSource filtered,
        Projector projector,
        ProjectionCheckpoint checkpoint,
        ProjectionRunOptions options,
        ProcessorPassTrace? trace,
        CancellationToken ct
    )
    {
        var identity = projector.Identity;
        var scanned = 0;

        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                options.ObserveStage?.Invoke("source_read");
                var remaining = Math.Min(options.MaxBatchSize, options.MaxEventsPerPass - scanned);
                var page = await filtered.ReadProcessorPageAsync(identity.Pattern, checkpoint.Cursor,
                    projector.EventTypes, remaining, ct).ConfigureAwait(false);

                if (page is null)
                    return scanned == 0 ? null : new ProjectionPassResult(checkpoint, ContinueImmediately: true, scanned);

                if (page.Scanned == 0)
                    return new ProjectionPassResult(checkpoint, ContinueImmediately: false, scanned);

                options.ObserveStage?.Invoke("projection_batch");
                checkpoint = await CommitAsync(null, projector, page.Events.ToList(), checkpoint, identity, trace,
                    options.MaxBatchSize, ct, page).ConfigureAwait(false);
                scanned += page.Scanned;
                options.RecordProgress?.Invoke();

                if (page.CaughtUp || scanned >= options.MaxEventsPerPass || options.ShouldYield?.Invoke() == true)
                    return new ProjectionPassResult(checkpoint, ContinueImmediately: !page.CaughtUp, scanned);
            }
        }
        catch (Exception ex) when (ex is not ProcessorFailureException &&
                                   (ex is not OperationCanceledException || !ct.IsCancellationRequested))
        {
            throw new ProcessorFailureException(identity, checkpoint, ProcessorFailureStage.Reading, innerException: ex);
        }
    }

    async ValueTask VerifyResumeAsync(
        IProjectionStore store,
        CheckpointIdentity identity,
        ProjectionCheckpoint checkpoint,
        CancellationToken ct
    )
    {
        ct.ThrowIfCancellationRequested();

        if (checkpoint == ProjectionCheckpoint.Start)
            return;

        try
        {
            var context = new ProjectionBatchContext(identity, checkpoint);
            var source = store switch
            {
                IProjectionSourceStore required => await required.ReadCheckpointSourceAsync(context, ct).ConfigureAwait(false),
                IFilteredProjectionCheckpointStore filtered => await filtered.ReadFilteredCheckpointAsync(context, ct).ConfigureAwait(false),
                _ => null
            };

            if (source is null ? store is IProjectionSourceStore : !await source.MatchesAsync(_reader, ct).ConfigureAwait(false))
                throw new InvalidOperationException("The projection checkpoint's source record is missing or has changed. Rebuild from retained history.");
        }
        catch (Exception error) when (error is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            throw new ProcessorFailureException(identity, checkpoint, ProcessorFailureStage.Reading, innerException: error);
        }
    }

    static async ValueTask<ProjectionCheckpoint> CommitAsync(
        OperationalSession? session,
        Projector projector,
        List<DomainEventRecord> records,
        ProjectionCheckpoint checkpoint,
        CheckpointIdentity identity,
        ProcessorPassTrace? trace,
        int limit,
        CancellationToken ct,
        FilteredProcessorPage? page = null
    )
    {
        var started = PortiaTelemetry.StartTimestamp();
        var count = records.Count;
        var first = count == 0 ? null : records[0];
        var last = count == 0 ? null : records[^1];
        var nextCheckpoint = new ProjectionCheckpoint(page?.NextCursor ?? last!.NextCursor);
        var outcome = "success";
        var stage = ProcessorFailureStage.Beginning;
        var confirmed = checkpoint;
        var committed = false;
        var outcomeUnknown = false;
        IProjectionBatch? batch = null;
        Exception? failure = null;
        using var span = trace?.StartBatch(records, limit);

        try
        {
            if (session is { } operations)
            {
                span?.Enter(ProcessorBatchTrace.JournalStart);
                _ = await operations.BeginAsync(records, checkpoint, ct).ConfigureAwait(false);
            }

            var context = new ProjectionBatchContext(identity, checkpoint);
            span?.Enter(ProcessorBatchTrace.StoreBegin);
            batch = await projector.Store.BeginAsync(context, ct).ConfigureAwait(false);
            stage = ProcessorFailureStage.Handling;
            span?.Enter(ProcessorBatchTrace.Handler);
            ct.ThrowIfCancellationRequested();
            using var observation = session?.Observe();

            if (count > 0)
            {
                var result = await projector.ProjectAsync(records, new ProjectorContext(identity), ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();

                if (!result.IsSuccess)
                    throw new ProcessorFailureException(identity, checkpoint, stage, first, last, error: result.Error);
            }

            if (projector.Store is IProjectionSourceStore sourceStore)
                await sourceStore.StageCheckpointSourceAsync(page?.Source ?? DomainEventPosition.FromRecord(last!), ct).ConfigureAwait(false);
            else if (page?.Source is { } position && projector.Store is IFilteredProjectionCheckpointStore filteredStore)
                await filteredStore.StageFilteredCheckpointAsync(nextCheckpoint, position, ct).ConfigureAwait(false);

            stage = ProcessorFailureStage.Committing;
            span?.Enter(ProcessorBatchTrace.Commit);
            await batch.CommitAsync(nextCheckpoint, ct).ConfigureAwait(false);
            committed = true;
            confirmed = nextCheckpoint;
            records.Clear();
        }
        catch (Exception ex)
        {
            span?.EndStage();
            var commitOutcome = (batch as IProjectionCommitEvidence)?.CommitOutcome;

            if (stage == ProcessorFailureStage.Committing && commitOutcome == ProjectionCommitOutcome.Committed)
            {
                committed = true;
                confirmed = nextCheckpoint;
            }

            outcomeUnknown = stage == ProcessorFailureStage.Committing &&
                             commitOutcome is null or ProjectionCommitOutcome.Unconfirmed &&
                             ex is not (ProjectionConcurrencyException or
                                 ProcessorFailureException { InnerException: ProjectionConcurrencyException });

            if (ex is OperationCanceledException && ct.IsCancellationRequested)
            {
                outcome = outcomeUnknown ? "commit_unknown" : "canceled";
                failure = ex;
            }
            else
            {
                var diagnostic = ex as ProcessorFailureException
                                 ?? new ProcessorFailureException(identity, confirmed, stage, first, last,
                                     UninitializedResult.Is(ex)
                                         ? UninitializedResult.ReturnedBy("projector", projector.ApplicationType ?? projector.GetType(), ex)
                                         : ex);
                diagnostic.CommitOutcomeUnknown = outcomeUnknown;
                outcome = outcomeUnknown ? "commit_unknown" : "fault";
                failure = diagnostic;
            }
        }


        try
        {
            if (batch is not null)
                await batch.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception cleanup) when (failure is not null)
        {
            ProcessorFailureException.RecordCleanup(failure, cleanup);
        }
        catch (Exception cleanup)
        {
            outcome = "fault";
            failure = new ProcessorFailureException(identity, confirmed, ProcessorFailureStage.Disposing,
                first, last, cleanup);
        }
        finally
        {
            PortiaTelemetry.ProcessorBatchFinished(started, projector.Name, "projector", outcome,
                committed ? count : 0, committed ? last?.Event.Metadata.OccurredOn : null);
        }

        if (failure is not null)
        {
            span?.Settle(outcome);

            if (session is { } operations && !(failure is OperationCanceledException && ct.IsCancellationRequested))
            {
                await operations.RecordFailureAsync(failure, committed ? confirmed : null, ct, outcomeUnknown)
                    .ConfigureAwait(false);
            }

            ExceptionDispatchInfo.Capture(failure).Throw();
        }

        if (session is { } confirmation)
        {
            // The repository has already committed, so a confirmation failure belongs to the commit
            // stage and to the checkpoint the repository now holds.
            try
            {
                await confirmation.ConfirmProjectionAsync(confirmed, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                span?.Settle("canceled");
                throw;
            }
            catch (OperationalJournalSizeException ex)
            {
                var diagnostic = new ProcessorFailureException(identity, confirmed, ProcessorFailureStage.Committing,
                    first, last, ex);
                await confirmation.RecordFailureAsync(diagnostic, confirmed, ct).ConfigureAwait(false);
                throw diagnostic;
            }
            catch (Exception ex)
            {
                throw new ProcessorFailureException(identity, confirmed, ProcessorFailureStage.Committing, first,
                    last, ex);
            }
        }

        span?.Settle("success");
        return confirmed;
    }
}
