using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Cntryl.Portia;

// One executor per ownership callback, with a fresh scope for each admitted pass.
sealed partial class WorkloadPass(
    IServiceScopeFactory scopes,
    WorkerAdmission gate,
    WorkloadRegistration registration,
    WorkloadIdentity identity,
    WorkloadNotifications? notifications,
    ProcessorRuntimeStatus? observation,
    ILogger? logger,
    DispatchTurn? turn = null,
    CancellationToken ownershipLost = default)
{
    static readonly TimeSpan SaveLimit = TimeSpan.FromSeconds(2);
    readonly string[] _dependencies = registration.Dependencies;
    bool _initial = true;
    EventStreamPattern? _boundPattern;
    readonly ProjectionScan? _scan = registration.Descriptor.Kind == ProcessorKinds.Projector &&
        !registration.Processing.CheckpointSkippedEvents ? new ProjectionScan() : null;
    readonly ProjectionVersionOwner? _versionOwner = registration.ProjectionIdentity?.Version is null
        ? null : new ProjectionVersionOwner();

    [LoggerMessage(EventId = 2008, Level = LogLevel.Warning,
        Message = "Workload {Component} (tenant {Tenant}) is still running after {Threshold} and gave its worker slot back")]
    static partial void LogStalled(ILogger logger, string component, string? tenant, TimeSpan threshold);

    // The pass keeps running. Later work, including work it can be waiting for, gets its slot.
    void ReleaseSlot()
    {
        observation?.SetPermit(false);
        turn?.Leave();

        try
        {
            if (logger is not null)
                LogStalled(logger, identity.Name, identity.Tenant?.Value, gate.StallThreshold);
        }
        catch (Exception exception) when (!FatalFailure.Contains(exception))
        {
            // A failed log write must not end the loop that takes slots back.
        }
    }

    internal void ConfigureObservation() => observation?.SetAdmission(gate, _dependencies);

    internal async ValueTask FlushSkippedAsync(TimeProvider clock, TimeSpan? available = null)
    {
        var time = available < SaveLimit ? available.Value : SaveLimit;

        // Unsaved skips cost only a replay.
        if (time <= TimeSpan.Zero || _scan?.Source is null || ownershipLost.IsCancellationRequested)
            return;

        // The work token is already cancelled. Bound admission and the final write together,
        // even when a single-process worker has no ownership-loss token.
        using var timeout = new CancellationTokenSource(time, clock);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, ownershipLost);

        try
        {
            var result = await RunAsync(true, limit.Token, flushSkipped: true).ConfigureAwait(false);

            if (result.Failure is { } failure)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        }
        catch (OperationCanceledException) when (limit.IsCancellationRequested)
        {
            // The next owner resumes from the durable checkpoint.
        }
    }

    internal async ValueTask<Result> RunAsync(bool woken, CancellationToken ct, bool flushSkipped = false)
    {
        observation?.Set("waiting_for_admission", "pass", next: "wait_for_capacity");
        var waiting = PortiaTelemetry.StartTimestamp();
        var permit = flushSkipped
            ? await gate.EnterAsync(_dependencies, true, ct).ConfigureAwait(false)
            : await AdmitAsync(woken, ct).ConfigureAwait(false);

        if (permit is null)
            return new Result(Disposition.AdmissionDeferred);

        var admissionWait = Stopwatch.GetElapsedTime(waiting);
        observation?.SetPermit(true);
        permit.OnStalled(ReleaseSlot);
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
                    // Preparations of one database run one at a time. A long queue of them comes back later
                    // instead of keeping every dispatch slot from prepared work.
                    if (turn?.TryPrepare() == false)
                        throw new PreparationDeferredException();

                    observation?.SetPermit(false);
                    permit.Dispose();
                    observation?.Set("processing", "prepare_schema", next: "prepare_version");
                    await prepare().ConfigureAwait(false);
                    observation?.Set("waiting_for_admission", "prepared_schema", next: "wait_for_capacity");
                    permit = await gate.EnterAsync(_dependencies, true, ct).ConfigureAwait(false);
                    observation?.SetPermit(true);
                    permit.OnStalled(ReleaseSlot);
                    ct.ThrowIfCancellationRequested();
                };
            }

            observation?.Set("loading", "scope", next: "load_progress");
            scope = scopes.CreateAsyncScope();
            result = await RunScopedAsync(scope.Value.ServiceProvider, admissionWait, flushSkipped, ct).ConfigureAwait(false);
        }
        catch (PreparationDeferredException)
        {
            result = new Result(Disposition.PreparationDeferred);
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

        return result;
    }

    async Task<WorkerAdmission.Permit?> AdmitAsync(bool woken, CancellationToken ct)
    {
        if (!_initial || notifications is null || registration.Descriptor.DeclaredPattern is not { } pattern)
            return await WaitAsync(gate.TryEnterAsync(_dependencies, woken, ct)).ConfigureAwait(false);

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
            return await WaitAsync(admission).ConfigureAwait(false);
        }
        finally
        {
            await notifications.EndWatchAsync(watch, lifetime).ConfigureAwait(false);
        }
    }

    Task<WorkerAdmission.Permit?> WaitAsync(Task<WorkerAdmission.Permit?> admission) => turn?.WaitAsync(admission) ?? admission;

    async ValueTask<Result> RunScopedAsync(
        IServiceProvider provider,
        TimeSpan admissionWait,
        bool flushSkipped,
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

        if (!flushSkipped && notifications is not null)
            await notifications.RefreshAsync(pattern).ConfigureAwait(false);

        ct.ThrowIfCancellationRequested();
        var started = gate.PassStarted();
        var yielded = false;
        var processing = gate.LimitProcessing(registration.Processing) with
        {
            ConfiguredBatchSize = registration.Processing.MaxBatchSize,
            AdmissionWait = admissionWait,
            OwnershipLost = ownershipLost,
            Scan = _scan,
            FlushSkipped = flushSkipped,
            ShouldYield = () => yielded = gate.ShouldYield(started),
            ObserveStage = observation is null ? null : observation.ObserveProcessing,
            RecordProgress = observation is null ? null : observation.RecordProgress
        };

        if (_versionOwner is not null)
            processing = processing with { VersionOwner = _versionOwner };

        observation?.Set("loading", "checkpoint", next: "load_progress");
        var checkpoint = await descriptor.LoadCheckpoint(provider, processing, ct).ConfigureAwait(false);

        ct.ThrowIfCancellationRequested();
        observation?.Set("processing", "pass", next: "continue_processing");
        var pass = await descriptor.RunPass(provider, processing, checkpoint, ct).ConfigureAwait(false);
        return new Result(pass.ContinueImmediately ? Disposition.Continue : Disposition.WaitForEvents,
            ConfirmedCheckpoint: pass.Checkpoint != checkpoint ? pass.Checkpoint : null,
            Yielded: yielded);
    }

    internal enum Disposition
    {
        WaitForEvents,
        Continue,
        AdmissionDeferred,
        PreparationDeferred,
        Failed
    }

    sealed class PreparationDeferredException : Exception;

    internal readonly record struct Result(
        Disposition Next,
        Exception? Failure = null,
        ProjectionCheckpoint? ConfirmedCheckpoint = null,
        bool Yielded = false);
}
