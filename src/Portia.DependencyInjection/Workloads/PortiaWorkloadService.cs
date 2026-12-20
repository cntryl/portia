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
    PortiaWorkerDrain? drain = null) : BackgroundService, IHostedLifecycleService
{
    [LoggerMessage(EventId = 2001, Level = LogLevel.Error,
        Message = "Workload {Component} failed during {Stage} on attempt {Attempt}; decision {Decision}, retry delay {Delay}, failure kind {FailureKind}, exception type {ExceptionType}, provider code {ProviderCode}")]
    static partial void LogFailureDecision(ILogger logger, string component, string stage, int attempt,
        string decision, TimeSpan delay, string failureKind, string exceptionType, string? providerCode);

    [LoggerMessage(Level = LogLevel.Error,
        Message = "Workload {Component} stopped because the operational journal cannot fit its required control state. Check the Fitz client and broker frame limits")]
    static partial void LogJournalConfigurationFailure(ILogger logger, string component, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Worker host pressure sampling failed; admission remains at its current target")]
    static partial void LogPressureSamplingFailure(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Workload {Component} is waiting for a reader for event {EventName} schema version {Version}")]
    static partial void LogNewerSchemaWait(ILogger logger, string component, string eventName, int version);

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

        if (coordinators.Length != 1)
        {
            throw new InvalidOperationException(
                $"Portia workers require exactly one '{nameof(IWorkloadCoordinator)}' but found {coordinators.Length}. " +
                "Register a distributed coordinator such as AddFitz(...), " +
                $"or call {nameof(PortiaBuilder.UseSingleProcessWorkloads)}() when exactly one worker replica runs.");
        }


        _coordinator = coordinators[0];

        if (_logger is not null && _passes.PoolLimit is { } limit)
            LogPoolLimit(_logger, _passes.Maximum, limit, null);

        _passes.Register(_registrations.SelectMany(item => item.Dependencies));

        if (operationalStore is not null)
            _passes.Register([WorkerAdmission.Operations]);

        if (_coordinator is IAdmissionCoordinator fleet)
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
                (identity, ct) => RunAsync(item, identity, ct)))
            .Concat(_bootstraps.Select(item => new CoordinatedWorkload(item.Name, item.Scope,
                (identity, ct) => RunBootstrapAsync(item, identity, ct)))).ToArray();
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
        var observation = processorRuntime?.Start(identity, 1, _clock, bootstrap: true,
            stallThreshold: workerOptions?.StallThreshold, ownership: ct);
        observation?.SetAdmission(_passes, Array.Empty<string>());
        using var statusLifetime = statusRpc is null ? null : CancellationTokenSource.CreateLinkedTokenSource(ct);
        var statusTask = statusLifetime is null
            ? default
            : ProcessorStatusEndpoint.RegisterAsync(statusRpc!, identity, BootstrapRetryDelay, _clock, _logger,
                statusLifetime.Token);

        try
        {
            for (var attempt = 1; ; attempt = attempt == int.MaxValue ? attempt : attempt + 1)
            {
                observation?.Set("processing", "bootstrap", next: "run_bootstrap", failures: attempt - 1);
                var outcome = await RunBootstrapAttemptAsync(registration, identity, ct).ConfigureAwait(false);

                if (outcome is { Error: null, Exception: null, Prerequisite: null })
                {
                    observation?.Set("completed", "bootstrap", next: "none");
                    break;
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
                    break;
                }

                var delay = BootstrapRetryDelay(attempt);
                var pending = outcome.Prerequisite?.State == BootstrapPrerequisiteState.Pending;
                observation?.Set(pending ? "pending" : "retry_wait",
                    pending ? "prerequisite" : "bootstrap",
                    outcome.Prerequisite?.Reason ?? outcome.Error?.Kind.ToString() ?? outcome.Exception?.GetType().Name,
                    pending ? "check_prerequisites" : "retry_bootstrap", _clock.GetUtcNow() + delay, attempt);
                await Task.Delay(delay, _clock, ct).ConfigureAwait(false);
            }

            // Keep completed and failed assignments visible until ownership ends.
            await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
        }
        finally
        {
            if (observation is not null)
                processorRuntime?.End(identity, observation);

            if (statusLifetime is not null)
            {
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
        var telemetryScope = identity.Tenant is null ? "global" : "tenant";
        var observation = processorRuntime?.Start(identity, registration.FailureAttemptLimit, _clock,
            stallThreshold: workerOptions?.StallThreshold, ownership: ct);
        PortiaTelemetry.RecordWorkload(registration.Name, telemetryScope, true, _logger);
        var consecutiveFailures = 0;
        OperationalSession? operationalSession = null;
        OperationalJournalWait? journalWait = null;
        DateTimeOffset? handoffSince = null;
        var handoffReported = false;
        var notifications = notifier is null ? null : new WorkloadNotifications(notifier, registration, _clock, _logger, ct);
        using var statusLifetime = statusRpc is null ? null : CancellationTokenSource.CreateLinkedTokenSource(ct);
        ValueTask<IAsyncDisposable> statusTask = default;
        var pass = new WorkloadPass(scopes, _passes, registration, identity, operationalStore, notifications,
            observation, _logger, operationalOptions is null ? null : state =>
                !ReferenceEquals(state, OperationalSession.Retain(state, operationalOptions, _clock.GetUtcNow())));

        pass.ConfigureObservation();

        Exception? failure = null;
        var ready = false;
        (OperationalTarget Target, OperationalSession Session)? pendingJournal = null;
        // Whether the next pass was woken by events (or continues a full pass) rather than polling. The
        // initial poll can also be promoted while queued by its own notification.
        var woken = false;

        try
        {
            if (statusLifetime is not null)
            {
                statusTask = ProcessorStatusEndpoint.RegisterAsync(statusRpc!, identity, registration.GetFailureDelay, _clock, _logger,
                    statusLifetime.Token);
            }

            while (!ct.IsCancellationRequested)
            {
                WorkloadPass.Result result;
                var completedInline = false;

                if (pendingJournal is { } acquisition)
                {
                    try
                    {
                        var processing = registration.Processing;
                        await acquisition.Session.AcquireAsync(acquisition.Target, registration.Descriptor.Kind,
                            new OperationalProcessingSettings(processing.MaxBatchSize, processing.MaxEventsPerPass,
                                registration.FailureAttemptLimit, registration.PollInterval.Ticks,
                                registration.MaximumFailureDelay.Ticks),
                            null, ct, (attempt, token) => RunAcquisitionAttemptAsync(attempt, observation, token))
                            .ConfigureAwait(false);
                        operationalSession = acquisition.Session;
                        pendingJournal = null;
                        // The fresh pass retains the priority that brought the probe into the gate.
                        continue;
                    }
                    catch (Exception exception)
                    {
                        result = new WorkloadPass.Result(WorkloadPass.Disposition.Failed, Failure: exception);
                    }
                }
                else
                {
                    try
                    {
                        var execution = pass.RunAsync(operationalSession, woken, ct);
                        completedInline = execution.IsCompletedSuccessfully;
                        result = await execution.ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        break;
                    }

                    if (result.JournalTarget is { } target)
                    {
                        // Demand survives probe cleanup failures, and retries keep the same owner ID.
                        pendingJournal = (target, new OperationalSession(operationalStore!, operationalOptions!,
                            topology!, _clock, ObserveJournalWait, failureRedactor));
                    }

                    if (result.Next == WorkloadPass.Disposition.AcquireJournal)
                        continue;
                }

                var passFailure = result.Failure;

                if (passFailure is OperationCanceledException && ct.IsCancellationRequested)
                    break;

                if (passFailure is ProcessorFailureException
                    {
                        Stage: ProcessorFailureStage.Reading,
                        InnerException: NewerEventSchemaVersionException schema,
                        CleanupException: null
                    } && !FatalFailure.Contains(passFailure))
                {
                    observation?.Set("waiting_for_event_schema", nameof(ProcessorFailureStage.Reading), schema.Message,
                        "deploy_compatible_reader_and_drain", failures: consecutiveFailures);

                    if (_logger is not null)
                        LogNewerSchemaWait(_logger, registration.Name, schema.EventName, schema.Version);

                    try
                    {
                        await Task.Delay(Timeout.InfiniteTimeSpan, _clock, ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                    }

                    break;
                }

                if (passFailure is OperationalJournalConfigurationException configuration)
                    throw configuration;

                if (operationalSession is null)
                {
                    var size = passFailure as OperationalJournalSizeException
                               ?? (passFailure as ProcessorFailureException)?.InnerException as OperationalJournalSizeException;

                    if (size is not null)
                        throw new OperationalJournalConfigurationException("reading operational ownership state", size);
                }

                if (result.Next == WorkloadPass.Disposition.Deferred)
                {
                    if (operationalSession!.RetryAt is { } retryAt)
                    {
                        observation?.Set("retry_wait", next: "retry_processing", retryAt: retryAt,
                            failures: operationalSession.State.ConsecutiveFailures);
                    }
                    else
                    {
                        observation?.Set("blocked", next: "wait_for_repair");
                    }

                    woken = false;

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

                if (result.Next == WorkloadPass.Disposition.AdmissionDeferred)
                {
                    observation?.Set("deferred", "admission", "worker_queue_full", "retry_processing");

                    try
                    {
                        var ticks = TimeSpan.FromMilliseconds(100).Ticks;
                        var retry = TimeSpan.FromTicks(ticks / 2 + Random.Shared.NextInt64(ticks / 2 + 1));
                        await Task.Delay(retry, _clock, ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        break;
                    }

                    continue;
                }

                WorkloadFailureException? terminalFailure = null;

                if (passFailure is null)
                {
                    consecutiveFailures = 0;
                }
                else
                {
                    if (operationalSession is not null)
                    {
                        await operationalSession.RecordFailureAsync(passFailure,
                            result.ConfirmedCheckpoint, ct).ConfigureAwait(false);
                        consecutiveFailures = operationalSession.State.ConsecutiveFailures;
                    }
                    else
                    {
                        consecutiveFailures++;
                    }

                    PortiaTelemetry.RecordRunnerFault(nameof(PortiaWorkloadService), RunnerFaultStage.Workload);

                    if (IsTerminal(passFailure, consecutiveFailures, registration, operationalSession))
                    {
                        terminalFailure = new WorkloadFailureException(identity, consecutiveFailures, passFailure);
                    }


                    var reason = passFailure switch
                    {
                        ProcessorFailureException { InnerException: OperationalJournalSizeException }
                            or OperationalJournalSizeException => OperationalJournalSizeException.Reason,
                        ProcessorFailureException { CommitOutcomeUnknown: true } => "commit_outcome_unknown",
                        ProcessorFailureException { Error: { } error } => error.Kind.ToString(),
                        ProcessorFailureException { InnerException: { } inner } => inner.GetType().Name,
                        _ => passFailure.GetType().Name
                    };
                    var stage = passFailure is ProcessorFailureException processorFailure
                        ? processorFailure.Stage.ToString() : "Pass";

                    if (terminalFailure is null)
                    {
                        observation?.Set("retry_wait", stage, reason, "retry_processing",
                            _clock.GetUtcNow() + registration.GetFailureDelay(consecutiveFailures), consecutiveFailures);
                    }
                    else
                    {
                        observation?.Set("blocked", stage, reason,
                            operationalSession is null ? "inspect_and_restart_worker" : "preview_and_approve_repair",
                            failures: consecutiveFailures);
                    }

                    if (_logger is not null)
                    {
                        var detail = operationalSession?.LatestFailureDetail ?? OperationalFailureDetail.Capture(passFailure);
                        LogFailureDecision(_logger, registration.Name,
                            passFailure is ProcessorFailureException diagnostic ? diagnostic.Stage.ToString() : "Pass",
                            consecutiveFailures, terminalFailure is null ? "retry" : "stop",
                            terminalFailure is null
                                ? registration.GetFailureDelay(consecutiveFailures)
                                : TimeSpan.Zero,
                            passFailure is ProcessorFailureException { Error: { } error }
                                ? error.Kind.ToString()
                                : passFailure.GetType().Name,
                            detail.ExceptionType, detail.ProviderCode);
                    }
                }

                // Delays below re-enter as polls; a full pass and a notification re-enter as woken.
                woken = false;

                if (result.Next == WorkloadPass.Disposition.Continue)
                {
                    woken = !result.Yielded;

                    // A synchronous backlog can keep the coordinator's startup slot indefinitely.
                    // Yield outside the pass scope and permit, without capturing a caller's scheduler.
                    if (completedInline)
                        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);

                    continue;
                }

                if (terminalFailure is not null)
                {
                    if (operationalSession is null)
                        throw terminalFailure;

                    await Task.Delay(registration.PollInterval, _clock, ct).ConfigureAwait(false);
                    continue;
                }

                if (passFailure is not null)
                {
                    try
                    {
                        await Task.Delay(registration.GetFailureDelay(consecutiveFailures), _clock, ct)
                            .ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        break;
                    }

                    continue;
                }

                var subscription = notifications?.Subscription;

                if (!ready && (notifications is null || subscription is not null))
                {
                    ready = true;
                    PortiaTelemetry.RecordWorkloadReady(registration.Name, telemetryScope, true);
                }

                observation?.Set("idle", next: "wait_for_source");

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
                    await notifications!.ReleaseAsync().ConfigureAwait(false);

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
        catch (OperationalJournalConfigurationException configuration)
        {
            failure = configuration;
            observation?.Set("blocked", "journal", OperationalJournalSizeException.Reason,
                "check_fitz_frame_configuration");

            if (_logger is not null)
                LogJournalConfigurationFailure(_logger, registration.Name, configuration);

            // Keep the assignment as for terminal bootstrap failures. Reacquisition cannot make these frames fit.
            await Task.Delay(Timeout.InfiniteTimeSpan, _clock, ct).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            failure = exception;
            throw;
        }
        finally
        {
            try
            {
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

                    PortiaTelemetry.RecordWorkload(registration.Name, telemetryScope, false, _logger);
                }
            }
        }


        void ObserveJournalWait(OperationalJournalWait? wait)
        {
            var handoffTimeout = (_coordinator as IWorkloadHandoffOptions)?.PartitionStopTimeout ??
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

    // Retrying ends when the failure is permanent, when the attempt budget is spent, or when the journal has
    // blocked the processor on the attempt that just failed.
    static bool IsTerminal(
        Exception failure,
        int consecutiveFailures,
        WorkloadRegistration registration,
        OperationalSession? session
    ) =>
        FatalFailure.Contains(failure)
        || failure is ProcessorFailureException { IsTransient: false }
        || consecutiveFailures >= registration.FailureAttemptLimit
        || session is { State.Block: { } block } && session.State.Attempts[^1].Id == block.AttemptId;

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
