using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Cntryl.Portia;

// The hosted lifetime of one worker: check it at startup, run it, and report how it ended.
sealed class PortiaWorkloadService(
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
    IProcessorStatusRpcRegistrar? statusRpc = null,
    ProcessorRuntimeStatusRegistry? processorRuntime = null,
    PortiaWorkerOptions? workerOptions = null,
    IEnumerable<BootstrapRegistration>? bootstrapRegistrations = null,
    IEnumerable<CapacityClassifier>? classifiers = null,
    IWorkerHostPressureSampler? hostPressureSampler = null,
    WorkerAdmission? workerAdmission = null,
    IEnumerable<ITransientExceptionClassifier>? transientExceptionClassifiers = null,
    IEnumerable<IWorkloadPartitionCoordinator>? partitionCoordinators = null,
    PortiaWorkerDrain? drain = null) : BackgroundService, IHostedLifecycleService
{
    readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    readonly IWorkerHostPressureSampler _hostPressureSampler = hostPressureSampler ?? new RuntimeWorkerHostPressureSampler();
    readonly ILogger<PortiaWorkloadService>? _logger = logger;
    readonly WorkloadRegistration[] _registrations = [.. registrations];
    readonly BootstrapRegistration[] _bootstraps = [.. bootstrapRegistrations ?? []];
    readonly ITransientExceptionClassifier[] _transientExceptionClassifiers = [.. transientExceptionClassifiers ?? []];
    readonly Lock _startingGate = new();

    // Bounds concurrent passes and bootstrap attempts; waits hold no permit.
    readonly WorkerAdmission _passes = workerAdmission ?? WorkerAdmission.Create(workerOptions, hostPressureSampler,
        timeProvider ?? TimeProvider.System, classifiers);
    WorkerCoordination? _coordination;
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
            return;

        var check = new WorkerStartupCheck(scopes, available, _registrations, _bootstraps, _passes, _logger);
        _coordination = await check.RunAsync(workloadCoordinators, partitionCoordinators ?? [], cancellationToken).ConfigureAwait(false);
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

        // The host is sampled in real time, whatever clock the application schedules its work with.
        var hostPressure = new HostPressureMonitor(_passes, _hostPressureSampler, TimeProvider.System, _logger);
        hostPressure.SampleNow(stoppingToken);

        if (!HasWorkloads)
        {
            await hostPressure.RunAsync(stoppingToken).ConfigureAwait(false);
            return;
        }

        var runtime = new WorkerRuntime(scopes, _passes, _clock, _logger, statusRpc, processorRuntime, workerOptions?.StallThreshold);
        var workloadRunner = new WorkloadRunner(runtime, notifier);
        var bootstrapRunner = new BootstrapRunner(runtime, _transientExceptionClassifiers);
        CoordinatedWorkload[] declared = [.. _registrations.Select(workloadRunner.Declare), .. _bootstraps.Select(bootstrapRunner.Declare)];
        var workloads = new ActiveWorkloadRegistry(declared);
        var recent = RecentWork.Create(notifier, declared, _logger);

        await WorkerParticipants.RunAsync(_logger, stoppingToken,
            declared.Any(static item => item.Scope == WorkloadScope.PerTenant)
                ? ct => RunTenantsAsync(workloads, ct)
                : static ct => Task.Delay(Timeout.InfiniteTimeSpan, ct),
            ct => _coordination!.RunAsync(workloads, _passes.Turns, recent, _clock, ct),
            hostPressure.RunAsync).ConfigureAwait(false);
    }

    Task RunTenantsAsync(ActiveWorkloadRegistry workloads, CancellationToken ct)
    {
        var directory = tenantDirectory ?? throw new InvalidOperationException(
            $"Portia workers require '{nameof(ITenantDirectory)}'. Register its application or infrastructure implementation.");
        var runner = new MultiTenantRunner(directory, logger: tenantLogger, timeProvider: _clock);
        return Task.Run(() => runner.RunMembershipAsync(workloads.TenantStarted, workloads.TenantStopped, ct), ct);
    }
}
