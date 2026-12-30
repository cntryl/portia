using System.Data.Common;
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
        => (await RunPassAsync(projector, checkpoint, options, ct).ConfigureAwait(false)).Checkpoint;

    internal async ValueTask<ProjectionPassResult> RunPassAsync(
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

        var batchSize = options.MaxBatchSize;
        projector.ValidateStore();
        var identity = projector.Identity;
        IVersionedProjectionStore? versioned = null;

        if (identity.Version is { } version)
        {
            options.ObserveStage?.Invoke("prepare_version");
            versioned = (IVersionedProjectionStore)projector.Store;

            try
            {
                await versioned.PrepareVersionAsync(identity, version, options.VersionOwner ?? new ProjectionVersionOwner(), _reader, ct)
                    .ConfigureAwait(false);
            }
            catch (NewerEventSchemaVersionException newer)
            {
                // Preparation reads retained events too. An unsupported one pauses the projector like any other read.
                throw new ProcessorFailureException(identity, checkpoint, ProcessorFailureStage.Reading, innerException: newer);
            }
            catch (DbException error)
            {
                throw new ProcessorFailureException(identity, checkpoint, ProcessorFailureStage.PreparingVersion,
                    innerException: error);
            }
        }

        options.ObserveStage?.Invoke("verify_resume");
        var scan = options.Scan ?? new ProjectionScan();
        scan.Resume(identity, checkpoint);
        await VerifyResumeAsync(projector.Store, identity, checkpoint, scan.Source?.Position, ct).ConfigureAwait(false);
        var startingPosition = scan.Position;
        var trace = ProcessorPassTrace.Start(projector.Name, "projector", options);
        var processed = 0;
        var more = false;
        var failureStage = ProcessorFailureStage.Reading;

        try
        {
            if (options.FlushSkipped)
            {
                if (scan.Source is { } skipped)
                    await SaveAsync([], scan.Position, skipped).ConfigureAwait(false);

                return new ProjectionPassResult(checkpoint, ContinueImmediately: false);
            }

            if (options.CheckIdle || projector.EventTypes.Count == 0 ||
                projector.Store is not IProjectionSourceStore ||
                _reader is not IFilteredProcessorSource source || !await ReadFilteredAsync(source).ConfigureAwait(false))
            {
                await ReadFullAsync().ConfigureAwait(false);
            }

            // A manual pass has no owner to retain the scan. Rebuilds must also reach their
            // captured target durably before the new model can serve reads.
            if (scan.Source is { } trailing && (options.Scan is null || versioned?.ActivationPending == true))
                await SaveAsync([], scan.Position, trailing).ConfigureAwait(false);

            if (versioned is not null && (!options.CheckIdle || !more))
            {
                failureStage = ProcessorFailureStage.ActivatingVersion;
                options.ObserveStage?.Invoke("activate_version");
                await versioned.ActivateVersionAsync(checkpoint, !more, ct).ConfigureAwait(false);
            }

            return new ProjectionPassResult(checkpoint, more && (options.CheckIdle || scan.Position != startingPosition), processed);
        }
        catch (Exception ex) when (ex is not ProcessorFailureException &&
                                   (ex is not OperationCanceledException || !ct.IsCancellationRequested))
        {
            throw new ProcessorFailureException(identity, checkpoint, failureStage, innerException: ex);
        }

        async ValueTask<bool> ReadFilteredAsync(IFilteredProcessorSource reader)
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                options.ObserveStage?.Invoke("source_read");
                var remaining = Math.Min(batchSize, options.MaxEventsPerPass - processed);
                var page = await reader.ReadProcessorPageAsync(identity.Pattern, scan.Position.Cursor,
                    projector.EventTypes, remaining, ct).ConfigureAwait(false);

                if (page is null)
                {
                    more = processed != 0;
                    return more;
                }

                if (page.Scanned == 0)
                    return true;

                if (page.Source is null || page.Scanned < 0 || page.Scanned > remaining || page.NextCursor == scan.Position.Cursor)
                    throw new InvalidEventCursorException();

                await ProcessAsync(page.Events, new ProjectionCheckpoint(page.NextCursor), page.Source.Value, page.Scanned, page.GroupStarts)
                    .ConfigureAwait(false);
                processed += page.Scanned;

                if (page.CaughtUp || processed >= options.MaxEventsPerPass || options.ShouldYield?.Invoke() == true)
                {
                    more = !page.CaughtUp;
                    return true;
                }
            }
        }

        async ValueTask ReadFullAsync()
        {
            var records = new List<DomainEventRecord>(Math.Min(batchSize, options.MaxEventsPerPass));
            var bufferedBytes = 0;
            await using var source = new ProcessorEventStream(_reader, identity, scan.Position, ct);
            source.Checkpoint = checkpoint;

            try
            {
                while (await ReadNextAsync().ConfigureAwait(false))
                {
                    if (options.CheckIdle)
                    {
                        more = true;
                        return;
                    }

                    var payloadBytes = source.PayloadBytes;

                    if (records.Count != 0 && payloadBytes > ProcessorEventStream.MaxBatchPayloadBytes - bufferedBytes)
                        await ProcessRecordsAsync().ConfigureAwait(false);

                    records.Add(source.Current);
                    bufferedBytes += payloadBytes;
                    processed++;

                    if (records.Count == batchSize || bufferedBytes >= ProcessorEventStream.MaxBatchPayloadBytes)
                        await ProcessRecordsAsync().ConfigureAwait(false);

                    if (processed >= options.MaxEventsPerPass ||
                        records.Count == 0 && options.ShouldYield?.Invoke() == true)
                    {
                        more = true;
                        break;
                    }
                }

                if (records.Count != 0)
                    await ProcessRecordsAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                source.Failure = ex;
                throw;
            }

            ValueTask<bool> ReadNextAsync()
            {
                options.ObserveStage?.Invoke("source_read");
                return source.MoveNextAsync();
            }

            async ValueTask ProcessRecordsAsync()
            {
                var last = records[^1];
                await ProcessAsync(records, new ProjectionCheckpoint(last.NextCursor),
                    new ProcessorSource(last), records.Count).ConfigureAwait(false);
                source.Checkpoint = checkpoint;
                records.Clear();
                bufferedBytes = 0;
            }
        }

        async ValueTask ProcessAsync(
            IReadOnlyList<DomainEventRecord> records,
            ProjectionCheckpoint next,
            ProcessorSource source,
            int scanned,
            IReadOnlyList<int>? groupStarts = null
        )
        {
            ct.ThrowIfCancellationRequested();

            if (HasHandler(projector, records))
            {
                await SaveAsync(records, next, source, groupStarts).ConfigureAwait(false);
                return;
            }

            // Keep the last page retryable until its checkpoint is confirmed.
            if (scan.ReachesLimit(scanned))
                await SaveAsync([], next, source).ConfigureAwait(false);
            else
                scan.Skip(next, source, scanned);
        }

        async ValueTask SaveAsync(
            IReadOnlyList<DomainEventRecord> records,
            ProjectionCheckpoint next,
            ProcessorSource source,
            IReadOnlyList<int>? groupStarts = null
        )
        {
            options.ObserveStage?.Invoke("projection_batch");
            checkpoint = await CommitAsync(projector, records, groupStarts, checkpoint, next, source, trace, batchSize,
                    options.Abandoning, ct)
                .ConfigureAwait(false);
            scan.Committed(checkpoint);
            options.RecordProgress?.Invoke();
        }
    }

    static bool HasHandler(Projector projector, IReadOnlyList<DomainEventRecord> records)
    {
        // Dispatch registered without selection metadata must see every event.
        if (projector.EventTypes.Count == 0)
            return records.Count != 0;

        foreach (var record in records)
        {
            foreach (var type in projector.EventTypes)
            {
                if (type.IsInstanceOfType(record.Event))
                    return true;
            }
        }

        return false;
    }

    async ValueTask VerifyResumeAsync(
        IProjectionStore store,
        CheckpointIdentity identity,
        ProjectionCheckpoint checkpoint,
        DomainEventPosition? skipped,
        CancellationToken ct
    )
    {
        ct.ThrowIfCancellationRequested();

        if (checkpoint == ProjectionCheckpoint.Start && skipped is null)
            return;

        try
        {
            if (checkpoint != ProjectionCheckpoint.Start && store is IProjectionSourceStore required)
            {
                var source = await required.ReadCheckpointSourceAsync(new ProjectionBatchContext(identity, checkpoint), ct)
                    .ConfigureAwait(false);

                if (source is null || !await source.MatchesAsync(_reader, ct).ConfigureAwait(false))
                    throw new InvalidOperationException("The projection checkpoint's source record is missing or has changed. Rebuild from retained history.");
            }

            if (skipped is not null && !await skipped.MatchesAsync(_reader, ct).ConfigureAwait(false))
                throw new InvalidOperationException("The skipped source record is missing or has changed. Rebuild from retained history.");
        }
        catch (Exception error) when (error is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            throw new ProcessorFailureException(identity, checkpoint, ProcessorFailureStage.Reading, innerException: error);
        }
    }

    static async ValueTask<ProjectionCheckpoint> CommitAsync(
        Projector projector,
        IReadOnlyList<DomainEventRecord> records,
        IReadOnlyList<int>? groupStarts,
        ProjectionCheckpoint checkpoint,
        ProjectionCheckpoint nextCheckpoint,
        ProcessorSource source,
        ProcessorPassTrace? trace,
        int limit,
        Func<bool>? abandoning,
        CancellationToken ct
    )
    {
        var started = PortiaTelemetry.StartTimestamp();
        var count = records.Count;
        var first = count == 0 ? null : records[0];
        var last = count == 0 ? null : records[^1];
        var identity = projector.Identity;
        var outcome = "success";
        var stage = ProcessorFailureStage.Beginning;
        var confirmed = checkpoint;
        var committed = false;
        IProjectionBatch? batch = null;
        Exception? failure = null;
        using var span = trace?.StartBatch(records, limit, source.OccurredOn);

        try
        {
            var context = new ProjectionBatchContext(identity, checkpoint);
            span?.Enter(ProcessorBatchTrace.StoreBegin);
            batch = await projector.Store.BeginAsync(context, ct).ConfigureAwait(false);
            stage = ProcessorFailureStage.Handling;
            span?.Enter(ProcessorBatchTrace.Handler);
            ct.ThrowIfCancellationRequested();

            if (count > 0)
            {
                var result = await DispatchAsync(projector, records, groupStarts, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();

                if (!result.IsSuccess)
                    throw new ProcessorFailureException(identity, checkpoint, stage, first, last, error: result.Error);
            }

            if (projector.Store is IProjectionSourceStore sourceStore)
                await sourceStore.StageCheckpointSourceAsync(source.Position, ct).ConfigureAwait(false);

            stage = ProcessorFailureStage.Committing;
            span?.Enter(ProcessorBatchTrace.Commit);
            await batch.CommitAsync(nextCheckpoint, ct).ConfigureAwait(false);
            committed = true;
            confirmed = nextCheckpoint;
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

            var outcomeUnknown = stage == ProcessorFailureStage.Committing &&
                                 commitOutcome is null or ProjectionCommitOutcome.Unconfirmed &&
                                 ex is not (ProjectionConcurrencyException or
                                     ProcessorFailureException { InnerException: ProjectionConcurrencyException });

            if (ex is OperationCanceledException && ct.IsCancellationRequested &&
                (!(outcomeUnknown || committed) || abandoning?.Invoke() != true))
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

            if (failure is OperationCanceledException && abandoning?.Invoke() == true)
            {
                outcome = "fault";
                failure = new ProcessorFailureException(identity, confirmed, ProcessorFailureStage.Disposing,
                    first, last, failure);
            }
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
                committed ? count : 0, committed ? source.OccurredOn : null);
        }

        span?.Settle(outcome);

        if (failure is not null)
            ExceptionDispatchInfo.Capture(failure).Throw();

        return confirmed;
    }

    static async ValueTask<Result> DispatchAsync(
        Projector projector,
        IReadOnlyList<DomainEventRecord> records,
        IReadOnlyList<int>? groupStarts,
        CancellationToken ct
    )
    {
        var context = new ProjectorContext(projector.Identity);

        if (groupStarts is null)
            return await projector.ProjectAsync(records, context, ct).ConfigureAwait(false);

        // Each run has its own dispatch boundary, but the entire page shares one write batch.
        var events = records.ToArray();
        var start = 0;

        foreach (var next in groupStarts)
        {
            var group = new ArraySegment<DomainEventRecord>(events, start, next - start);
            var result = await projector.ProjectAsync(group, context, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();

            if (!result.IsSuccess)
                return result;

            start = next;
        }

        return await projector.ProjectAsync(new ArraySegment<DomainEventRecord>(events, start, events.Length - start),
            context, ct).ConfigureAwait(false);
    }
}
