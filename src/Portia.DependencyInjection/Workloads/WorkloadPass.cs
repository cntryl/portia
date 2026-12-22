using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Cntryl.Portia;

// One executor per ownership callback, with a fresh scope for each admitted pass.
sealed class WorkloadPass(
    IServiceScopeFactory scopes,
    WorkerAdmission gate,
    WorkloadRegistration registration,
    WorkloadIdentity identity,
    IOperationalStore? journal,
    WorkloadNotifications? notifications,
    ProcessorRuntimeStatus? observation,
    ILogger? logger,
    Func<OperationalProcessorState, bool>? retentionDue = null)
{
    readonly string[] _dependencies = journal is null ? registration.Dependencies
        : registration.Dependencies.Append(WorkerAdmission.Operations).Distinct(StringComparer.Ordinal).ToArray();
    bool _initial = true;
    EventStreamPattern? _boundPattern;
    readonly ProjectionVersionOwner? _versionOwner = registration.ProjectionIdentity?.Version is null
        ? null : new ProjectionVersionOwner();

    internal void ConfigureObservation() => observation?.SetAdmission(gate, _dependencies);

    internal async ValueTask<Result> RunAsync(OperationalSession? session, bool woken, CancellationToken ct)
    {
        observation?.Set("waiting_for_admission", "pass", next: "wait_for_capacity");
        var waiting = PortiaTelemetry.StartTimestamp();
        var permit = await AdmitAsync(woken, ct).ConfigureAwait(false);

        if (permit is null)
            return new Result(Disposition.AdmissionDeferred);

        var admissionWait = Stopwatch.GetElapsedTime(waiting);
        observation?.SetPermit(true);
        var result = default(Result);
        AsyncServiceScope? scope = null;
        Exception? disposalFailure = null;

        try
        {
            ct.ThrowIfCancellationRequested();

            if (_versionOwner is not null)
            {
                _versionOwner.ReportSchemaConflict = () => permit.Pressure(WorkerAdmission.Projections);
                _versionOwner.PrepareSeparately = async prepare =>
                {
                    observation?.SetPermit(false);
                    permit.Dispose();
                    observation?.Set("processing", "prepare_schema", next: "prepare_version");
                    await prepare().ConfigureAwait(false);
                    observation?.Set("waiting_for_admission", "prepared_schema", next: "wait_for_capacity");
                    permit = await gate.EnterAsync(_dependencies, true, ct).ConfigureAwait(false);
                    observation?.SetPermit(true);
                    ct.ThrowIfCancellationRequested();
                };
            }

            observation?.Set("loading", "scope", next: "load_progress");
            scope = scopes.CreateAsyncScope();
            result = await RunScopedAsync(scope.Value.ServiceProvider, session, admissionWait, ct).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            result = new Result(Disposition.Failed, Failure: exception);
        }
        finally
        {
            try
            {
                if (scope is { } owned)
                {
                    observation?.Set("disposing", "scope", next: "release_admission");
                    await owned.DisposeAsync().ConfigureAwait(false);
                }
            }
            catch (Exception exception)
            {
                disposalFailure = exception;
            }
            finally
            {
                if (_versionOwner is not null)
                {
                    _versionOwner.PrepareSeparately = null;
                    _versionOwner.ReportSchemaConflict = null;
                }

                observation?.SetPermit(false);

                using (permit)
                {
                    if (result.Failure is { } error)
                        permit.Fail(error);
                    else if (disposalFailure is null && result.Next is Disposition.Continue or Disposition.WaitForEvents)
                        permit.Succeed();
                }
            }
        }

        if (disposalFailure is not null)
        {
            if (result.Failure is { } failure)
            {
                ProcessorFailureException.RecordCleanup(failure, disposalFailure);

                if (failure is OperationCanceledException && ct.IsCancellationRequested)
                {
                    PortiaTelemetry.RecordRunnerFault(nameof(PortiaWorkloadService), RunnerFaultStage.Cleanup,
                        logger: logger);
                }

                return result;
            }

            return result with
            {
                Next = Disposition.Failed,
                Failure = new ProcessorFailureException(
                    CheckpointIdentity.FromGeneration(identity.Name, _boundPattern!, registration.ProjectionIdentity?.RebuildId),
                    result.ConfirmedCheckpoint, ProcessorFailureStage.Disposing, innerException: disposalFailure)
            };
        }

        // Finalize a successful pass only once its scope has disposed successfully. Native commits and
        // their receipts were already handled in the scope, so this transition needs no pass permit.
        if (session is not null && result.Next is Disposition.Continue or Disposition.WaitForEvents)
        {
            try
            {
                observation?.Set("finalizing", "journal", next: "finish_pass");
                await session.PassSucceededAsync(ct).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                return new Result(Disposition.Failed, Failure: exception);
            }
        }

        return result;
    }

    async Task<WorkerAdmission.Permit?> AdmitAsync(bool woken, CancellationToken ct)
    {
        if (!_initial || notifications is null || registration.Descriptor.DeclaredPattern is not { } pattern)
            return await gate.TryEnterAsync(_dependencies, woken, ct).ConfigureAwait(false);

        _initial = false;
        _boundPattern = identity.Tenant is { } tenant ? pattern.BindTenant(tenant) : pattern;
        Task? signal = null;
        var admission = gate.TryEnterAsync(_dependencies, woken, ct,
            () => Volatile.Read(ref signal)?.IsCompletedSuccessfully == true);

        if (admission.IsCompleted)
        {
            var immediate = await admission.ConfigureAwait(false);
            return immediate;
        }

        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var watch = notifications.WatchAsync(_boundPattern, lifetime.Token);
        Volatile.Write(ref signal, watch);

        try
        {
            return await admission.ConfigureAwait(false);
        }
        finally
        {
            await notifications.EndWatchAsync(watch, lifetime).ConfigureAwait(false);
        }
    }

    async ValueTask<Result> RunScopedAsync(
        IServiceProvider provider,
        OperationalSession? session,
        TimeSpan admissionWait,
        CancellationToken ct
    )
    {
        provider.GetRequiredService<WorkloadContext>().Initialize(identity, registration.Name);
        var descriptor = registration.Descriptor;
        descriptor.Bind(provider, identity, registration.Name);
        var pattern = descriptor.Pattern(provider);

        if (_boundPattern is not null && pattern != _boundPattern)
        {
            throw new InvalidOperationException(
                $"Workload '{identity.Name}' ({registration.Scope}) changed its event-stream pattern from area '{_boundPattern.Area ?? "*"}' to area '{pattern.Area ?? "*"}' across dependency-injection scopes.");
        }

        _boundPattern = pattern;

        if (notifications is not null)
            await notifications.RefreshAsync(pattern).ConfigureAwait(false);

        ct.ThrowIfCancellationRequested();
        var started = gate.PassStarted();
        var yielded = false;
        var processing = gate.LimitProcessing(registration.Processing) with
        {
            ConfiguredBatchSize = registration.Processing.MaxBatchSize,
            AdmissionWait = admissionWait,
            ShouldYield = () => yielded = gate.ShouldYield(started),
            ObserveStage = observation is null ? null : observation.ObserveProcessing,
            RecordProgress = observation is null ? null : observation.RecordProgress
        };

        if (_versionOwner is not null)
            processing = processing with { VersionOwner = _versionOwner };

        if (journal is not null && session is null)
        {
            var target = new OperationalTarget(registration.Name, pattern.ToString(),
                new OperationalScope(identity.Tenant?.Value), registration.ProjectionIdentity?.RebuildId);
            observation?.Set("loading", "journal", next: "check_journal");
            var recorded = await journal.ReadAsync(target, ct).ConfigureAwait(false);
            observation?.Set("loading", "checkpoint", next: "load_progress");
            var probe = await descriptor.LoadCheckpoint(provider, processing, ct).ConfigureAwait(false);

            observation?.Set("loading", "source_probe", next: "check_source");

            try
            {
                var needsJournal = _versionOwner is not null
                                   || recorded is not null && (!IsQuiet(recorded, probe) || retentionDue?.Invoke(recorded) == true)
                                   || await HasEventsAsync(provider, pattern, probe, ct).ConfigureAwait(false);
                return needsJournal ? new Result(Disposition.AcquireJournal, target) : new Result(Disposition.WaitForEvents);
            }
            catch (NewerEventSchemaVersionException schema)
            {
                throw new ProcessorFailureException(target.Identity, probe, ProcessorFailureStage.Reading, innerException: schema);
            }
        }

        session?.BeginPass();
        observation?.Set("loading", "checkpoint", next: "load_progress");
        var checkpoint = await descriptor.LoadCheckpoint(provider, processing, ct).ConfigureAwait(false);

        if (session is not null)
        {
            observation?.Set("loading", "journal", next: "prepare_pass");

            if (!await session.PrepareAsync(checkpoint, ct).ConfigureAwait(false))
                return new Result(Disposition.Deferred);

            provider.GetRequiredService<OperationalExecution>().Session = session;
            // Interrupted work and approved repairs must replay their recorded source set exactly.
            processing = session.BoundOptions(processing);
        }

        ct.ThrowIfCancellationRequested();
        observation?.Set("processing", "pass", next: "continue_processing");
        var pass = await descriptor.RunPass(provider, processing, checkpoint, ct).ConfigureAwait(false);
        return new Result(pass.ContinueImmediately ? Disposition.Continue : Disposition.WaitForEvents,
            ConfirmedCheckpoint: pass.Checkpoint != checkpoint ? pass.Checkpoint : null,
            Yielded: yielded);
    }

    static bool IsQuiet(OperationalProcessorState state, ProjectionCheckpoint checkpoint) =>
        state.Block is null && state.ConsecutiveFailures == 0 && state.Plans.Count == 0
        && state.Checkpoint == checkpoint.Cursor.Value
        && !state.Repairs.Any(repair => repair.Status is OperationalRepairStatuses.Queued or OperationalRepairStatuses.Running)
        && !state.Attempts.Any(attempt =>
            attempt.Outcome is OperationalAttemptOutcomes.Running or OperationalAttemptOutcomes.Interrupted);

    static async ValueTask<bool> HasEventsAsync(
        IServiceProvider provider,
        EventStreamPattern pattern,
        ProjectionCheckpoint checkpoint,
        CancellationToken ct
    )
    {
        await foreach (var _ in provider.GetRequiredService<IDomainEventReader>()
                           .ReadAsync(pattern, checkpoint.Cursor, ct).ConfigureAwait(false))
        {
            return true;
        }

        return false;
    }

    internal enum Disposition
    {
        WaitForEvents,
        Continue,
        Deferred,
        AdmissionDeferred,
        AcquireJournal,
        Failed
    }

    internal readonly record struct Result(
        Disposition Next,
        OperationalTarget? JournalTarget = null,
        Exception? Failure = null,
        ProjectionCheckpoint? ConfirmedCheckpoint = null,
        bool Yielded = false);
}
