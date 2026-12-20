using System.Runtime.ExceptionServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Cntryl.Portia;

sealed class FitzApplicationWorkers(
    FitzApplicationConnection connection,
    PortiaFitzBuilder configuration,
    IServiceScopeFactory scopes,
    IServiceProviderIsService available,
    IEnumerable<WorkloadRegistration> workloads,
    RequestTransportCatalog catalog,
    IRequestDeserializer serializer,
    TimeProvider? timeProvider = null,
    ILogger<FitzApplicationWorkers>? logger = null,
    ILogger<FitzRequestQueueConsumer>? queueLogger = null,
    ILogger<FitzNoticeRequestConsumer>? noticeLogger = null,
    ILogger<FitzScheduledRequestConsumer>? scheduleLogger = null,
    ILogger<QueueRunner>? runnerLogger = null,
    ILogger<RequestNotificationRunner>? notificationLogger = null,
    PortiaDependencyStartup? startup = null,
    IEnumerable<BootstrapRegistration>? bootstraps = null,
    WorkerAdmission? admission = null,
    ScheduleRuntimeStatusRegistry? scheduleStatus = null,
    IEnumerable<IRequestScheduleDeclaration>? schedules = null)
    : BackgroundService, IHostedLifecycleService, IAsyncDisposable
{
    readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    readonly ILogger<FitzApplicationWorkers>? _logger = logger;
    readonly IReadOnlyList<FitzWorkerDefinition> _workers = configuration.Workers;
    readonly WorkloadRegistration[] _workloads = [.. workloads];
    IAsyncDisposable? _rpc;
    int _stopRequested;

    public async ValueTask DisposeAsync()
    {
        await StopAsync(CancellationToken.None).ConfigureAwait(false);
        Dispose();
        GC.SuppressFinalize(this);
    }

    public Task StartingAsync(CancellationToken cancellationToken)
    {
        if (_workloads.Length != 0 || bootstraps?.Any() == true)
        {
            using var scope = scopes.CreateScope();
            var coordinator = scope.ServiceProvider.GetService<IWorkloadCoordinator>();

            if (coordinator is FitzWorkloadCoordinator && configuration.Fleet is null)
            {
                throw new InvalidOperationException(
                    "Fitz:ApplicationName or an explicit UseFleet(...) is required when Fitz coordinates workloads.");
            }
        }

        var queues = _workers.OfType<FitzQueueWorkerDefinition>().ToArray();

        if (queues.Length > 0)
        {
            using var scope = scopes.CreateScope();
            var options = scope.ServiceProvider.GetService<IOptions<QueueRunnerOptions>>()?.Value
                          ?? new QueueRunnerOptions();
            options.Validate();

            if (options.TerminalAttempt is > 0)
            {
                throw new InvalidOperationException(
                    "Fitz queue workers do not support QueueRunnerOptions.TerminalAttempt because Fitz does not expose durable attempt counts.");
            }

            var requests = scope.ServiceProvider.GetRequiredService<RequestRegistry>();

            foreach (var (request, route) in queues[0].ExposedContracts)
            {
                if (requests.ActorPolicy(request) is null)
                {
                    var pattern = FitzRoutedWorkerDefinition.Format(FitzQueueWorkerDefinition.QueueScheme, route, false);
                    throw new InvalidOperationException($"Fitz queue route '{pattern}' requires a composed actor policy for '{request.FullName}'.");
                }
            }
        }

        if (_workers.OfType<FitzRpcWorkerDefinition>().SingleOrDefault() is { } rpc)
        {
            using var scope = scopes.CreateScope();
            var requests = scope.ServiceProvider.GetRequiredService<RequestRegistry>();

            foreach (var request in rpc.RequestTypes)
            {
                if (requests.ActorPolicy(request) is null)
                {
                    var route = FitzRoutedWorkerDefinition.Format("rpc", catalog.Get(request).Route, true);
                    throw new InvalidOperationException($"Fitz RPC route '{route}' requires a composed actor policy for '{request.FullName}'.");
                }
            }
        }

        var required = _workers.SelectMany(worker => worker.Requirements).ToHashSet();

        if (_workers.OfType<FitzScheduleWorkerDefinition>().Any())
        {
            _ = required.Add(typeof(IScheduledRequestActorValidator));

            if (schedules?.Any(declaration => declaration.EnqueueOnFiring) == true)
                _ = required.Add(typeof(IScheduledRequestQueueHandoff));

            // Register before the fleet samples peers, including for dynamically created schedules.
            if (available.IsService(typeof(IScheduledRequestQueueHandoff)))
                admission?.Register([configuration.ScheduleQueueDependency]);
        }

        foreach (var registration in _workloads)
        {
            _ = required.Add(typeof(IEventStore));

            if (registration.Scope == WorkloadScope.PerTenant)
            {
                _ = required.Add(typeof(ITenantDirectory));
            }
        }

        var missing = required.Where(type => !available.IsService(type))
            .OrderBy(type => type.FullName, StringComparer.Ordinal).ToArray();
        return missing.Length == 0
            ? Task.CompletedTask
            : throw new InvalidOperationException(
                $"Portia worker setup requires: {string.Join(", ", missing.Select(type => type.FullName))}. Register them in the shared application setup.");
    }

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        // Also validate for callers that start the hosted service directly.
        await StartingAsync(cancellationToken).ConfigureAwait(false);

        if (startup is null)
            await StartWorkersAsync(cancellationToken).ConfigureAwait(false);
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        // Published before anything is released, so a start still in flight either sees it or
        // has already stored what this stop releases.
        Volatile.Write(ref _stopRequested, 1);

        try
        {
            await base.StopAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await ReleaseRpcAsync().ConfigureAwait(false);
        }
    }

    public async Task StartedAsync(CancellationToken cancellationToken)
    {
        if (startup is null)
            return;

        await startup.RunOrJoinAsync(cancellationToken).ConfigureAwait(false);

        if (startup.IsAcceptingWork)
            await StartWorkersAsync(cancellationToken).ConfigureAwait(false);
    }

    public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    async Task StartWorkersAsync(CancellationToken cancellationToken)
    {
        // A stop that arrived while a deferred start waited must not be followed by workers.
        if (Volatile.Read(ref _stopRequested) != 0)
            return;

        try
        {
            if (_workers.OfType<FitzRpcWorkerDefinition>().SingleOrDefault() is { } rpc)
            {
                _rpc = await new FitzRpcRequestServer(connection.Client.Rpc, scopes, catalog)
                    .RegisterRequestsAsync(rpc.RequestTypes, cancellationToken).ConfigureAwait(false);
            }

            if (Volatile.Read(ref _stopRequested) != 0)
            {
                // The stop may have run before the registrations were stored, so it released nothing.
                await ReleaseRpcAsync().ConfigureAwait(false);
                return;
            }

            await base.StartAsync(cancellationToken).ConfigureAwait(false);

            if (Volatile.Read(ref _stopRequested) != 0)
            {
                // The stop may have run before the executing task existed, so it stopped nothing.
                await base.StopAsync(CancellationToken.None).ConfigureAwait(false);
                await ReleaseRpcAsync().ConfigureAwait(false);
            }
        }
        catch
        {
            await ReleaseRpcAsync().ConfigureAwait(false);
            throw;
        }
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Each definition builds its own runner, so a worker kind added later is hosted here
        // without an arm to add — and cannot silently fall into another kind's branch.
        var host = new FitzWorkerHost(connection.Client, scopes, serializer, catalog, _clock,
            admission, scheduleStatus, configuration.ScheduleQueueDependency, queueLogger, noticeLogger, scheduleLogger,
            runnerLogger, notificationLogger);
        var listeners = new List<Func<CancellationToken, Task>>();

        foreach (var worker in _workers)
        {
            if (worker.CreateRunner(host) is { } run)
            {
                listeners.Add(token => RetryAsync(worker.GetType().Name, run, TimeSpan.FromSeconds(1), _clock,
                    _logger, token));
            }
        }


        return SuperviseAsync(listeners, stoppingToken);
    }

    internal static async Task SuperviseAsync(
        IEnumerable<Func<CancellationToken, Task>> listeners,
        CancellationToken stoppingToken
    )
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var tasks = new List<Task>();
        List<Exception> faults = [];

        try
        {
            foreach (var listener in listeners)
            {
                if (lifetime.IsCancellationRequested)
                    break;

                tasks.Add(listener(lifetime.Token));
            }

            if (tasks.Count > 0)
                _ = await Task.WhenAny(tasks).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            faults.Add(error);
        }

        // A terminal listener failure must reach the host even while sibling listeners are healthy.
        // Cancel and observe all siblings before propagating it, including failures during cleanup.

        try
        {
            await lifetime.CancelAsync().ConfigureAwait(false);
        }
        catch (Exception error)
        {
            faults.Add(error);
        }

        var completion = Task.WhenAll(tasks);

        try
        {
            await completion.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
        }
        catch (Exception error)
        {
            if (completion.Exception is { } failures)
                faults.AddRange(failures.InnerExceptions);
            else
                faults.Add(error);
        }


        if (faults.Count == 1)
            ExceptionDispatchInfo.Capture(faults[0]).Throw();

        if (faults.Count > 1)
            throw new AggregateException(faults);
    }

    internal static async Task RetryAsync(
        string runnerName,
        Func<CancellationToken, Task> run,
        TimeSpan interval,
        TimeProvider clock,
        ILogger? logger,
        CancellationToken ct
    )
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await run(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (ex is TerminalHandlerFailureException or QueueConfigurationException ||
                                       FatalFailure.Contains(ex))
            {
                throw;
            }
            catch (Exception ex)
            {
                PortiaTelemetry.RecordRunnerFault(runnerName, RunnerFaultStage.Execution, ex, logger);
            }

            PortiaTelemetry.RecordWorkerRestart(runnerName, "execution");

            try
            {
                await Task.Delay(interval, clock, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
        }
    }

    async ValueTask ReleaseRpcAsync()
    {
        var rpc = Interlocked.Exchange(ref _rpc, null);

        if (rpc is not null)
        {
            await rpc.DisposeAsync().ConfigureAwait(false);
        }
    }
}
