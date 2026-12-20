using System.Runtime.ExceptionServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Cntryl.Portia;

sealed partial class PortiaWorkloadService(
    IServiceScopeFactory scopes,
    IEnumerable<WorkloadRegistration> registrations,
    IServiceProviderIsService available,
    IEnumerable<IWorkloadCoordinator> workloadCoordinators,
    ITenantDirectory? tenantDirectory = null,
    IDomainEventNotifier? notifier = null,
    TimeProvider? timeProvider = null,
    ILogger<PortiaWorkloadService>? logger = null,
    ILogger<MultiTenantRunner>? tenantLogger = null,
    PortiaDependencyStartup? startup = null,
    IOperationalStore? operationalStore = null,
    OperationalOptions? operationalOptions = null,
    IApplicationTopology? topology = null,
    IProcessorStatusRpcRegistrar? statusRpc = null,
    ProcessorRuntimeStatusRegistry? processorRuntime = null,
    PortiaWorkerOptions? workerOptions = null,
    IEnumerable<BootstrapRegistration>? bootstrapRegistrations = null,
    IEnumerable<CapacityClassifier>? classifiers = null,
    IOperationalFailureRedactor? failureRedactor = null,
    IWorkerHostPressureSampler? hostPressureSampler = null,
    WorkerAdmission? workerAdmission = null,
    IEnumerable<ITransientExceptionClassifier>? transientExceptionClassifiers = null,
    PortiaWorkerDrain? drain = null,
    IEnumerable<IWorkloadPartitionCoordinator>? partitionCoordinators = null) : BackgroundService, IHostedLifecycleService
{
    [LoggerMessage(Level = LogLevel.Error,
        Message = "Workload {Component} stopped because the operational journal cannot fit its required control state. Check the Fitz client and broker frame limits")]
    static partial void LogJournalConfigurationFailure(ILogger logger, string component, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Worker host pressure sampling failed; admission remains at its current target")]
    static partial void LogPressureSamplingFailure(ILogger logger, Exception exception);

    static readonly Action<ILogger, string, string, string, string, DateTimeOffset, Exception?> LogJournalWait =
        LoggerMessage.Define<string, string, string, string, DateTimeOffset>(LogLevel.Warning, new EventId(2002),
            "Workload {Component} ({Scope}) is waiting for journal transition {Transition}; reason {Reason}, next retry {NextRetry}");
    static readonly Action<ILogger, string, string, string, TimeSpan, int, Exception?> LogJournalWaitEnded =
        LoggerMessage.Define<string, string, string, TimeSpan, int>(LogLevel.Information, new EventId(2003),
            "Workload {Component} ({Scope}) left journal wait for {Transition} after {Duration} and {Attempts} retries");
    static readonly Action<ILogger, string, string, int, TimeSpan, Exception?> LogHandoffOverdue =
        LoggerMessage.Define<string, string, int, TimeSpan>(LogLevel.Warning,
            new EventId(2007, "HandoffOverdue"),
            "Workload {Component} ({Scope}) is waiting for a previous owner beyond stop timeout {Timeout} after {Attempts} retries");
    static readonly Action<ILogger, string, string?, int, string, Exception?> LogBootstrapFailure =
        LoggerMessage.Define<string, string?, int, string>(LogLevel.Error, new EventId(2004, "BootstrapFailed"),
            "Bootstrap {Component} (tenant {Tenant}) failed after {Attempts} attempts with {FailureKind}");
    static readonly Action<ILogger, int, int, Exception?> LogPoolLimit =
        LoggerMessage.Define<int, int>(LogLevel.Warning, new EventId(2005),
            "Worker ceiling {Maximum} exceeds the projection connection pool limit {PoolLimit}");
    static readonly PortiaRetryOptions BootstrapRetry = new();

    readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    readonly IWorkerHostPressureSampler _hostPressureSampler = hostPressureSampler ?? new RuntimeWorkerHostPressureSampler();
    readonly ILogger<PortiaWorkloadService>? _logger = logger;
    readonly WorkloadRegistration[] _registrations = [.. registrations];
    readonly BootstrapRegistration[] _bootstraps = [.. bootstrapRegistrations ?? []];
    readonly ITransientExceptionClassifier[] _transientExceptionClassifiers = [.. transientExceptionClassifiers ?? []];
    readonly Lock _startingGate = new();

    // Bounds concurrent passes, journal acquisition, and bootstrap attempts; waits hold no permit.
    readonly WorkerAdmission _passes = workerAdmission ?? WorkerAdmission.Create(workerOptions, hostPressureSampler,
        timeProvider ?? TimeProvider.System, classifiers);
    IWorkloadCoordinator? _coordinator;
    IWorkloadPartitionCoordinator? _partitionCoordinator;
    Task? _starting;

    bool HasWorkloads => _registrations.Length != 0 || _bootstraps.Length != 0;

    // The host calls StartingAsync and then StartAsync, which also validates for callers that start the
    // service directly. Validation runs once; a failed or cancelled attempt may be retried.
    public Task StartingAsync(CancellationToken cancellationToken)
    {
        lock (_startingGate)
        {
            if (_starting is null || _starting.IsFaulted || _starting.IsCanceled)
                _starting = ValidateStartupAsync(cancellationToken);

            return _starting;
        }
    }

    async Task ValidateStartupAsync(CancellationToken cancellationToken)
    {
        if (!HasWorkloads)
        {
            return;
        }

        if (_registrations.Length != 0)
            Require(typeof(IDomainEventReader));

        if (_registrations.Any(item => item.Scope == WorkloadScope.PerTenant) ||
            _bootstraps.Any(item => item.Scope == WorkloadScope.PerTenant))
        {
            Require(typeof(ITenantDirectory));
        }


        IWorkloadCoordinator[] coordinators = [.. workloadCoordinators];
        IWorkloadPartitionCoordinator[] partitions = [.. partitionCoordinators ?? []];
        var coordinatorCount = coordinators.Length + partitions.Length;

        if (coordinatorCount != 1)
        {
            throw new InvalidOperationException(
                $"Portia workers require exactly one '{nameof(IWorkloadPartitionCoordinator)}' or '{nameof(IWorkloadCoordinator)}' but found {coordinatorCount}. " +
                "Register a distributed coordinator such as AddFitz(...), " +
                $"or call {nameof(PortiaBuilder.UseSingleProcessWorkloads)}() when exactly one worker replica runs.");
        }


        _coordinator = coordinators.SingleOrDefault();
        _partitionCoordinator = partitions.SingleOrDefault();

        if (_partitionCoordinator is { ReconciliationInterval: var interval } &&
            (interval <= TimeSpan.Zero || interval > TimeSpan.FromMilliseconds(uint.MaxValue - 1)))
        {
            throw new InvalidOperationException("The workload partition reconciliation interval must be positive and fit in a timer.");
        }

        if (_logger is not null && _passes.PoolLimit is { } limit)
            LogPoolLimit(_logger, _passes.Maximum, limit, null);

        _passes.Register(_registrations.SelectMany(item => item.Dependencies));

        if (operationalStore is not null)
            _passes.Register([WorkerAdmission.Operations]);

        if (((object?)_partitionCoordinator ?? _coordinator) is IAdmissionCoordinator fleet)
            fleet.Admission = _passes;

        if (_registrations.Length != 0 && operationalStore is not null)
        {
            if (operationalOptions is null || topology is null || !available.IsService(typeof(OperationalExecution)))
            {
                throw new InvalidOperationException(
                    "Operational workers require the complete operations registration from their infrastructure builder.");
            }

            operationalOptions.Validate();
            await using var operationalScope = scopes.CreateAsyncScope();
            var checkpoints = operationalScope.ServiceProvider.GetServices<IProjectionCheckpointStore>().ToArray();

            if (checkpoints.Length != 1 || !ReferenceEquals(checkpoints[0],
                    operationalScope.ServiceProvider.GetService<IOperationalReactionCheckpointStore>()))
            {
                throw new InvalidOperationException(
                    "Operational workers require exactly one operational checkpoint registration.");
            }
        }

        foreach (var registration in _registrations)
        {
            await using var scope = scopes.CreateAsyncScope();
            var validationIdentity = registration.Scope == WorkloadScope.PerTenant
                ? new WorkloadIdentity(registration.Name, new TenantId("portia-startup-validation"))
                : new WorkloadIdentity(registration.Name);
            scope.ServiceProvider.GetRequiredService<WorkloadContext>()
                .Initialize(validationIdentity, registration.Name);
            var pattern = registration.Descriptor.Pattern(scope.ServiceProvider);
            var valid = registration.Scope == WorkloadScope.PerTenant
                ? pattern.IsTenantTemplate
                : !pattern.IsTenantTemplate;

            if (!valid)
            {
                var expected = registration.Scope == WorkloadScope.PerTenant
                    ? "EventStreamPattern.ForTenant(...)"
                    : "EventStreamPattern.ForPattern(...)";
                throw new InvalidOperationException(
                    $"Workload '{registration.Name}' uses scope '{registration.Scope}' but pattern '{pattern}'. " +
                    $"Use {expected} for this scope.");
            }


            registration.Descriptor.Validate(scope.ServiceProvider, registration.Name, registration.Processing);
        }

        foreach (var registration in _bootstraps)
        {
            foreach (var prerequisite in registration.Prerequisites)
            {
                if (!available.IsService(prerequisite))
                {
                    throw new InvalidOperationException(
                        $"Bootstrap '{registration.Name}' requires scoped prerequisite '{prerequisite.Name}'. Register it before activating workers.");
                }
            }
        }

        return;

        void Require(Type type)
        {
            if (!available.IsService(type))
            {
                throw new InvalidOperationException(
                    $"Portia workers require '{type.Name}'. Register its application or infrastructure implementation.");
            }
        }
    }

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        await StartingAsync(cancellationToken).ConfigureAwait(false);
        await base.StartAsync(cancellationToken).ConfigureAwait(false);
    }

    public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (drain is null)
        {
            await RunWorkerAsync(stoppingToken).ConfigureAwait(false);
            return;
        }

        using var workerLifetime = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, drain.Token);
        Exception? failure = null;

        try
        {
            await RunWorkerAsync(workerLifetime.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (workerLifetime.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            failure = exception;
            throw;
        }
        finally
        {
            drain.Complete(failure);
        }
    }

    async Task RunWorkerAsync(CancellationToken stoppingToken)
    {
        if (startup is not null && !await startup.WaitForAdmissionAsync(stoppingToken).ConfigureAwait(false))
            return;

        if (!HasWorkloads)
        {
            await MonitorHostPressureAsync(stoppingToken).ConfigureAwait(false);
            return;
        }

        var declared = _registrations.Select(item => new CoordinatedWorkload(item.Name, item.Scope,
                (identity, ct) => RunAsync(item, identity, ct),
                (identity, wake, ct) => AssignWorkload(item, identity, wake, ct)))
            .Concat(_bootstraps.Select(item => new CoordinatedWorkload(item.Name, item.Scope,
                (identity, ct) => RunBootstrapAsync(item, identity, ct),
                (identity, _, ct) => AssignBootstrap(item, identity, ct)))).ToArray();
        var workloads = new ActiveWorkloadRegistry(declared);

        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var tenants = !declared.Any(static item => item.Scope == WorkloadScope.PerTenant)
            ? Task.Delay(Timeout.InfiniteTimeSpan, lifetime.Token)
            : RunTenantManager();
        var coordinator = CoordinateAsync();
        var hostPressure = MonitorHostPressureAsync(lifetime.Token);

        Task RunTenantManager()
        {
            var directory = tenantDirectory ?? throw new InvalidOperationException(
                $"Portia workers require '{nameof(ITenantDirectory)}'. Register its application or infrastructure implementation.");
            var runner = new MultiTenantRunner(directory, logger: tenantLogger, timeProvider: _clock);
            return Task.Run(() => runner.RunMembershipAsync(
                workloads.TenantStarted, workloads.TenantStopped, lifetime.Token), lifetime.Token);
        }

        async Task CoordinateAsync()
        {
            if (_partitionCoordinator is { } shards)
            {
                var dispatcher = new ShardDispatch(new PassGate(_passes.Maximum), _clock, shards.ReconciliationInterval);
                await shards.RunPartitionsAsync(workloads.Snapshot, (snapshot, ct) => dispatcher.RunAsync(snapshot,
                    (identity, wake, token) => workloads.TryResolve(identity, out var registration)
                        ? registration.Assign!(identity, wake, token)
                        : null,
                    ct), lifetime.Token).ConfigureAwait(false);
                return;
            }

            await _coordinator!.RunAsync(
                workloads.Snapshot,
                (identity, ct) => workloads.TryResolve(identity, out var registration)
                    ? registration.Run(identity, ct)
                    : Task.CompletedTask, lifetime.Token).ConfigureAwait(false);
        }

        _ = await Task.WhenAny(tenants, coordinator, hostPressure).ConfigureAwait(false);
        Exception? cancellationFailure = null;

        try
        {
            await lifetime.CancelAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            cancellationFailure = exception;
            PortiaTelemetry.RecordRunnerFault(nameof(PortiaWorkloadService), RunnerFaultStage.Cleanup, exception,
                _logger);
        }

        // Cancelling application callbacks may fail. The hosted lifetime still includes every
        // participant's asynchronous cleanup, and the participant's original fault stays primary.

        var completion = Task.WhenAll(tenants, coordinator, hostPressure);
        Exception? failure = null;

        try
        {
            await completion.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested && completion.IsCanceled)
        {
        }
        catch (Exception exception)
        {
            failure = exception;

            foreach (var secondary in completion.Exception?.InnerExceptions ?? [])
            {
                if (!ReferenceEquals(exception, secondary))
                    ProcessorFailureException.RecordCleanup(exception, secondary);
            }
        }


        if (failure is not null)
        {
            if (cancellationFailure is not null)
                ProcessorFailureException.RecordCleanup(failure, cancellationFailure);

            ExceptionDispatchInfo.Capture(failure).Throw();
        }

        if (cancellationFailure is not null)
            ExceptionDispatchInfo.Capture(cancellationFailure).Throw();

        if (!stoppingToken.IsCancellationRequested)
        {
            throw new InvalidOperationException("The workload coordinator or tenant directory stopped unexpectedly.");
        }
    }

    async Task MonitorHostPressureAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            await Task.Delay(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);

            try
            {
                _passes.ObserveHostPressure(_hostPressureSampler.Sample());
            }
            catch (Exception exception) when (!FatalFailure.Contains(exception) &&
                (exception is not OperationCanceledException || !ct.IsCancellationRequested))
            {
                if (_logger is not null)
                    LogPressureSamplingFailure(_logger, exception);
            }
        }
    }

    async Task RunBootstrapAsync(BootstrapRegistration registration, WorkloadIdentity identity, CancellationToken ct)
    {
        var assignment = AssignBootstrap(registration, identity, ct);

        try
        {
            while (!ct.IsCancellationRequested)
            {
                var schedule = await assignment.Step(false, ct).ConfigureAwait(false);
                await Task.Delay(schedule.Delay, _clock, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            await assignment.End().ConfigureAwait(false);
        }
    }

    ShardDispatch.Assignment AssignBootstrap(BootstrapRegistration registration, WorkloadIdentity identity, CancellationToken ownership)
    {
        var observation = processorRuntime?.Start(identity, 1, _clock, bootstrap: true,
            stallThreshold: workerOptions?.StallThreshold, ownership: ownership);
        observation?.SetAdmission(_passes, Array.Empty<string>());
        var statusLifetime = statusRpc is null ? null : CancellationTokenSource.CreateLinkedTokenSource(ownership);
        var statusTask = statusLifetime is null
            ? default
            : ProcessorStatusEndpoint.RegisterAsync(statusRpc!, identity, BootstrapRetryDelay, _clock, _logger,
                statusLifetime.Token);

        var attempt = 0;
        return new ShardDispatch.Assignment(StepAsync, EndAsync);

        async ValueTask<ShardDispatch.Schedule> StepAsync(bool _, CancellationToken ct)
        {
            if (attempt < int.MaxValue)
                attempt++;

            observation?.Set("processing", "bootstrap", next: "run_bootstrap", failures: attempt - 1);
            var outcome = await RunBootstrapAttemptAsync(registration, identity, ct).ConfigureAwait(false);

            if (outcome is { Error: null, Exception: null, Prerequisite: null })
            {
                observation?.Set("completed", "bootstrap", next: "none");
                return new ShardDispatch.Schedule(Timeout.InfiniteTimeSpan);
            }

            if (!outcome.Retryable || ct.IsCancellationRequested)
            {
                var reason = outcome.Prerequisite?.Reason ?? outcome.Prerequisite?.State.ToString() ??
                             outcome.Error?.Kind.ToString() ?? outcome.Exception?.GetType().Name ?? "unknown";

                if (_logger is not null)
                {
                    LogBootstrapFailure(_logger, identity.Name, identity.Tenant?.Value, attempt,
                        reason, outcome.Exception);
                }

                observation?.Set("failed", outcome.Prerequisite is null ? "bootstrap" : "prerequisite",
                    reason, "intervene", failures: attempt);
                return new ShardDispatch.Schedule(Timeout.InfiniteTimeSpan);
            }

            var delay = BootstrapRetryDelay(attempt);
            var pending = outcome.Prerequisite?.State == BootstrapPrerequisiteState.Pending;
            observation?.Set(pending ? "pending" : "retry_wait",
                pending ? "prerequisite" : "bootstrap",
                outcome.Prerequisite?.Reason ?? outcome.Error?.Kind.ToString() ?? outcome.Exception?.GetType().Name,
                pending ? "check_prerequisites" : "retry_bootstrap", _clock.GetUtcNow() + delay, attempt);
            return new ShardDispatch.Schedule(delay);
        }

        async ValueTask EndAsync()
        {
            if (observation is not null)
                processorRuntime?.End(identity, observation);

            if (statusLifetime is not null)
            {
                using var lifetime = statusLifetime;

                try
                {
                    await statusLifetime.CancelAsync().ConfigureAwait(false);
                }
                finally
                {
                    await ProcessorStatusEndpoint.DisposeAsync(statusTask, _logger, statusLifetime.Token).ConfigureAwait(false);
                }
            }
        }
    }

    static TimeSpan BootstrapRetryDelay(int attempt) =>
        RetryBackoff.Delay(BootstrapRetry.InitialDelay, BootstrapRetry.MaxDelay, attempt);

    async ValueTask<BootstrapOutcome> RunBootstrapAttemptAsync(
        BootstrapRegistration registration,
        WorkloadIdentity identity,
        CancellationToken ct
    )
    {
        using var permit = await _passes.EnterAsync([], false, ct).ConfigureAwait(false);
        RequestError? error = null;
        Exception? failure = null;

        try
        {
            ct.ThrowIfCancellationRequested();
            await using var scope = scopes.CreateAsyncScope();
            var services = scope.ServiceProvider;
            services.GetRequiredService<WorkloadContext>().Initialize(identity, registration.Name);

            foreach (var prerequisiteType in registration.Prerequisites)
            {
                var prerequisite = (IBootstrapPrerequisite)services.GetRequiredService(prerequisiteType);
                BootstrapPrerequisiteResult readiness;

                try
                {
                    readiness = await prerequisite.CheckAsync(ct).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    failure = exception;
                    return new BootstrapOutcome(null, exception,
                        PortiaRetry.RetryReason(exception, _transientExceptionClassifiers) is not null);
                }

                if (readiness.State == BootstrapPrerequisiteState.Ready)
                    continue;

                return new BootstrapOutcome(null, null, readiness.State == BootstrapPrerequisiteState.Pending,
                    readiness);
            }

            var handler = registration.Resolve(services);
            ct.ThrowIfCancellationRequested();

            try
            {
                error = (await handler.HandleAsync(ct).ConfigureAwait(false)).Error;
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                failure = exception;
            }
        }
        catch (Exception scopeFailure) when (scopeFailure is not OperationCanceledException ||
            !ct.IsCancellationRequested || failure is not null)
        {
            // Scope failures cannot establish whether repeating the handler would be safe.
            return new BootstrapOutcome(error, failure is null ? scopeFailure : new AggregateException(failure, scopeFailure),
                Retryable: false);
        }

        return new BootstrapOutcome(error, failure,
            failure is null ? PortiaRetry.CanRetry(error) :
                PortiaRetry.RetryReason(failure, _transientExceptionClassifiers) is not null);
    }

    readonly record struct BootstrapOutcome(
        RequestError? Error,
        Exception? Exception,
        bool Retryable,
        BootstrapPrerequisiteResult? Prerequisite = null);

    async Task RunAsync(WorkloadRegistration registration, WorkloadIdentity identity, CancellationToken ct)
    {
        var execution = CreateWorkload(registration, identity, ct);
        Exception? failure = null;
        var woken = false;

        try
        {
            while (!ct.IsCancellationRequested)
            {
                var decision = await execution.Step(woken, ct).ConfigureAwait(false);
                woken = decision.Woken;

                if (decision.Next == WorkloadPassTransition.Action.Stop)
                    break;

                if (decision.Next == WorkloadPassTransition.Action.Continue)
                {
                    // Return synchronous catch-up to the coordinator before acquiring another pass.
                    if (decision.Yield)
                        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);

                    continue;
                }

                if (decision.Next is WorkloadPassTransition.Action.Delay or WorkloadPassTransition.Action.WaitForSchema)
                {
                    try
                    {
                        await Task.Delay(decision.Delay, _clock, ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        break;
                    }

                    continue;
                }

                var subscription = execution.Notifications?.Subscription;

                if (subscription is null)
                {
                    try
                    {
                        await Task.Delay(registration.PollInterval, _clock, ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        break;
                    }

                    continue;
                }

                // With a healthy subscription, passes run when woken; the backstop only recovers a lost
                // notification, so it is long and jittered between half and all of its interval to keep
                // a fleet's sweeps apart. It is scheduled on the same clock as the delays above.
                var backstopTicks = registration.BackstopInterval.Ticks;
                var delay = TimeSpan.FromTicks(backstopTicks / 2 + Random.Shared.NextInt64(backstopTicks / 2 + 1));
                // CancelAfter uses the system clock. Only custom clocks need a separate deadline.
                using var deadline = ReferenceEquals(_clock, TimeProvider.System) ? null : new CancellationTokenSource(delay, _clock);
                using var backstop = deadline is null ? CancellationTokenSource.CreateLinkedTokenSource(ct)
                    : CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);

                if (deadline is null)
                    backstop.CancelAfter(delay);

                try
                {
                    await subscription.WaitAsync(backstop.Token).ConfigureAwait(false);
                    woken = true;
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested && backstop.IsCancellationRequested)
                {
                    // Sweep durable state in case a reconnect or bounded buffer lost a notification.
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    PortiaTelemetry.RecordRunnerFault(nameof(PortiaWorkloadService), RunnerFaultStage.Notification, ex,
                        _logger);
                    await execution.Notifications!.ReleaseAsync().ConfigureAwait(false);

                    try
                    {
                        await Task.Delay(registration.PollInterval, _clock, ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        break;
                    }
                }
            }
        }
        catch (Exception exception)
        {
            failure = exception;
            throw;
        }
        finally
        {
            await execution.End(failure).ConfigureAwait(false);
        }
    }

    ShardDispatch.Assignment AssignWorkload(
        WorkloadRegistration registration,
        WorkloadIdentity identity,
        Action wake,
        CancellationToken ownership
    )
    {
        var execution = CreateWorkload(registration, identity, ownership);
        var continuation = false;
        Exception? failure = null;
        return new ShardDispatch.Assignment(StepAsync, () => execution.End(failure));

        async ValueTask<ShardDispatch.Schedule> StepAsync(bool woken, CancellationToken ct)
        {
            WorkloadPassTransition.Decision decision;

            try
            {
                decision = await execution.Step(woken || continuation, ct).ConfigureAwait(false);
            }
            catch (WorkloadFailureException exception) when (!FatalFailure.Contains(exception))
            {
                failure = exception;
                return new ShardDispatch.Schedule(Timeout.InfiniteTimeSpan);
            }

            continuation = decision.Woken;

            switch (decision.Next)
            {
                case WorkloadPassTransition.Action.Continue:
                    return new ShardDispatch.Schedule(TimeSpan.Zero);
                case WorkloadPassTransition.Action.Stop:
                    return new ShardDispatch.Schedule(Timeout.InfiniteTimeSpan);
                case WorkloadPassTransition.Action.Delay:
                case WorkloadPassTransition.Action.WaitForSchema:
                    return new ShardDispatch.Schedule(decision.Delay);
            }

            if (execution.Notifications?.Subscription is IWorkloadWakeSubscription passive)
            {
                if (passive.TryWatch(wake))
                {
                    var ticks = registration.BackstopInterval.Ticks;
                    var backstop = TimeSpan.FromTicks(ticks / 2 + Random.Shared.NextInt64(ticks / 2 + 1));
                    return new ShardDispatch.Schedule(backstop, WakeOnCommit: true);
                }

                await execution.Notifications.ReleaseAsync().ConfigureAwait(false);
            }

            return new ShardDispatch.Schedule(registration.PollInterval);
        }
    }

    sealed record OwnedWorkload(
        Func<bool, CancellationToken, ValueTask<WorkloadPassTransition.Decision>> Step,
        WorkloadNotifications? Notifications,
        Func<Exception?, ValueTask> End);

    OwnedWorkload CreateWorkload(WorkloadRegistration registration, WorkloadIdentity identity, CancellationToken ct)
    {
        var telemetryScope = identity.Tenant is null ? "global" : "tenant";
        var observation = processorRuntime?.Start(identity, registration.FailureAttemptLimit, _clock,
            stallThreshold: workerOptions?.StallThreshold, ownership: ct);
        PortiaTelemetry.RecordWorkload(registration.Name, telemetryScope, true, _logger);
        OperationalJournalWait? journalWait = null;
        DateTimeOffset? handoffSince = null;
        var handoffReported = false;
        var notifications = notifier is null ? null : new WorkloadNotifications(notifier, registration, _clock, _logger, ct);
        var statusLifetime = statusRpc is null ? null : CancellationTokenSource.CreateLinkedTokenSource(ct);
        ValueTask<IAsyncDisposable> statusTask = default;
        var pass = new WorkloadPass(scopes, _passes, registration, identity, operationalStore, notifications,
            observation, _logger, operationalOptions is null ? null : state =>
                !ReferenceEquals(state, OperationalSession.Retain(state, operationalOptions, _clock.GetUtcNow())));

        var transition = new WorkloadPassTransition(pass, registration, identity, _clock, observation, _logger,
            operationalStore is null ? null : () => new OperationalSession(operationalStore, operationalOptions!,
                topology!, _clock, ObserveJournalWait, failureRedactor),
            (attempt, token) => RunAcquisitionAttemptAsync(attempt, observation, token));

        pass.ConfigureObservation();

        var ready = false;
        OperationalJournalConfigurationException? blocked = null;

        if (statusLifetime is not null)
        {
            statusTask = ProcessorStatusEndpoint.RegisterAsync(statusRpc!, identity, registration.GetFailureDelay, _clock, _logger,
                statusLifetime.Token);
        }

        return new OwnedWorkload(StepAsync, notifications, EndAsync);

        async ValueTask<WorkloadPassTransition.Decision> StepAsync(bool woken, CancellationToken token)
        {
            WorkloadPassTransition.Decision decision;

            try
            {
                decision = await transition.StepAsync(woken, token).ConfigureAwait(false);
            }
            catch (OperationalJournalConfigurationException configuration)
            {
                blocked = configuration;
                observation?.Set("blocked", "journal", OperationalJournalSizeException.Reason,
                    "check_fitz_frame_configuration");

                if (_logger is not null)
                    LogJournalConfigurationFailure(_logger, registration.Name, configuration);

                return new WorkloadPassTransition.Decision(WorkloadPassTransition.Action.Delay, Timeout.InfiniteTimeSpan);
            }

            if (decision.Next == WorkloadPassTransition.Action.WaitForEvents)
            {
                if (!ready && (notifications is null || notifications.Subscription is not null))
                {
                    ready = true;
                    PortiaTelemetry.RecordWorkloadReady(registration.Name, telemetryScope, true);
                }

                observation?.Set("idle", next: "wait_for_source");
            }

            return decision;
        }

        async ValueTask EndAsync(Exception? failure)
        {
            failure = blocked ?? failure;

            try
            {
                transition.EndOwnership();

                if (statusLifetime is not null)
                {
                    try
                    {
                        await statusLifetime.CancelAsync().ConfigureAwait(false);
                    }
                    catch (Exception exception)
                    {
                        if (failure is not null)
                            ProcessorFailureException.RecordCleanup(failure, exception);

                        PortiaTelemetry.RecordRunnerFault(nameof(IProcessorStatusRpcRegistrar),
                            RunnerFaultStage.Cleanup,
                            exception, _logger);
                    }

                    await ProcessorStatusEndpoint.DisposeAsync(statusTask, _logger, statusLifetime.Token).ConfigureAwait(false);
                }
            }
            catch (Exception exception) when (failure is not null)
            {
                ProcessorFailureException.RecordCleanup(failure, exception);
                PortiaTelemetry.RecordRunnerFault(nameof(IProcessorStatusRpcRegistrar), RunnerFaultStage.Cleanup,
                    exception, _logger);
            }
            finally
            {
                try
                {
                    if (notifications is not null)
                        await notifications.StopAsync(failure).ConfigureAwait(false);
                }
                finally
                {
                    if (observation is not null)
                        processorRuntime!.End(identity, observation);

                    if (ready)
                        PortiaTelemetry.RecordWorkloadReady(registration.Name, telemetryScope, false);

                    statusLifetime?.Dispose();
                    PortiaTelemetry.RecordWorkload(registration.Name, telemetryScope, false, _logger);
                }
            }
        }

        void ObserveJournalWait(OperationalJournalWait? wait)
        {
            var handoffTimeout = (((object?)_partitionCoordinator ?? _coordinator) as IWorkloadHandoffOptions)?.PartitionStopTimeout ??
                                 TimeSpan.FromSeconds(30);
            var now = _clock.GetUtcNow();

            if (wait is { IsHandoff: true })
            {
                handoffSince ??= now;
            }
            else
            {
                handoffSince = null;
                handoffReported = false;
            }

            observation?.SetJournalWait(handoffSince is { } since ? wait! with { Since = since } : wait, handoffTimeout, now);

            if (_logger is not null)
            {
                if (wait is not null && journalWait is null)
                {
                    LogJournalWait(_logger, registration.Name, telemetryScope, wait.Transition, wait.Reason,
                        wait.NextRetryAt, null);
                }
                else if (wait is null && journalWait is { } previous)
                {
                    LogJournalWaitEnded(_logger, registration.Name, telemetryScope, previous.Transition,
                        _clock.GetUtcNow() - previous.Since, previous.Failures, null);
                }

                if (handoffSince is { } started && now - started >= handoffTimeout && !handoffReported)
                {
                    handoffReported = true;
                    LogHandoffOverdue(_logger, registration.Name, telemetryScope, wait!.Failures, handoffTimeout, null);
                }
            }


            journalWait = wait;
        }
    }

    async ValueTask<bool> RunAcquisitionAttemptAsync(
        Func<ValueTask<bool>> attempt,
        ProcessorRuntimeStatus? observation,
        CancellationToken ct
    )
    {
        observation?.Set("waiting_for_admission", "journal_acquisition", next: "wait_for_capacity");
        using var permit = await _passes.EnterAsync([WorkerAdmission.Operations], false, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        observation?.SetPermit(true);
        observation?.Set("loading", "journal_acquisition", next: "acquire_journal");

        try
        {
            var acquired = await attempt().ConfigureAwait(false);

            if (acquired)
                permit.Succeed();

            return acquired;
        }
        catch (Exception failure)
        {
            permit.Fail(failure);
            throw;
        }
        finally
        {
            observation?.SetPermit(false);
        }
    }
}
