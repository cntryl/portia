using System.Collections.Frozen;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Cntryl.Portia;

/// <summary>Declares shared Fitz capabilities and worker-only listeners.</summary>
public sealed class PortiaFitzBuilder
{
    static readonly RequestTransportId[] AllBuiltInTransports =
        [RequestTransportId.Callable, RequestTransportId.Queue, RequestTransportId.Notice, RequestTransportId.Schedule];

    readonly PortiaBuilder _application;
    readonly HashSet<string> _capabilities = [with(StringComparer.Ordinal)];
    readonly HashSet<RequestTransportId> _requiredWorkerTransports = [];
    readonly HashSet<Type> _queueRequests = [];
    readonly HashSet<Type> _rpcRequests = [];
    readonly HashSet<RequestTransportId> _workerTransports = [.. AllBuiltInTransports];
    readonly Lazy<IReadOnlyList<FitzWorkerDefinition>> _workers;
    string? _checkpointRoute;
    KvDurability _checkpointDurability;
    string? _tenantSnapshotRoute;
    KvDurability _tenantSnapshotDurability;
    bool _workerSelectionExplicit;
    bool _operations;
    string? _processorStatusNamespace;
    ServiceDescriptor? _coordinatorRegistration;

    /// <summary>
    /// Enables durable diagnosis and worker-owned recovery with synchronous completion receipts.
    /// Operations owns the reactor checkpoint registration for this host.
    /// </summary>
    public PortiaFitzBuilder UseOperations(string checkpointBaseRoute, Action<OperationalOptions>? configure = null)
    {
        var route = FitzKvCheckpoints.Route(checkpointBaseRoute, nameof(checkpointBaseRoute));

        if (_checkpointRoute is not null || _operations
                                         || _application.Services.Any(s =>
                                             s.ServiceType == typeof(IProjectionCheckpointStore)
                                             || s.ServiceType == typeof(IOperationalStore)))
        {
            throw new InvalidOperationException(
                "Operations conflicts with an existing checkpoint or operational registration.");
        }

        var options = new OperationalOptions();
        configure?.Invoke(options);
        options.Validate();
        var notificationScopes = options.BlockNotificationScopes.Distinct().ToArray();
        options.BlockNotificationScopes = Array.AsReadOnly(notificationScopes);
        _operations = true;
        _checkpointRoute = route;
        _checkpointDurability = KvDurability.Sync;
        var services = _application.Services;
        _ = services.AddSingleton(options);
        _ = services.AddSingleton(provider =>
        {
            var client = provider.GetRequiredService<IFitzClientAccessor>().Client;
            return new FitzOperationalStore(client.Kv, route, notificationScopes, provider.GetService<TimeProvider>(),
                client is FitzClient fitz ? fitz.Config.MaxFrameSize : FitzLimits.MaxFrameSize);
        });
        _ = services.AddSingleton<IOperationalStore>(p => p.GetRequiredService<FitzOperationalStore>());
        _ = services.AddSingleton<IOperationalReactionCheckpointStore>(p =>
            p.GetRequiredService<FitzOperationalStore>());
        _ = services.AddSingleton<IProjectionCheckpointStore>(p => p.GetRequiredService<FitzOperationalStore>());
        services.TryAddSingleton<IApplicationTopology, GeneratedApplicationTopology>();
        services.TryAddSingleton<IPortiaOperations>(provider => PortiaOperations.Create(
            provider.GetService<IConfiguration>(), provider.GetRequiredService<IOperationalStore>(),
            provider.GetRequiredService<OperationalOptions>(), provider.GetRequiredService<IApplicationTopology>(),
            provider.GetService<IOperationalAuthorizer>(), provider.GetService<TimeProvider>()));
        services.TryAddScoped<OperationalExecution>();

        if (notificationScopes.Length > 0)
        {
            _ = _application.ConfigureWorker("Portia.Fitz.BlockNotifications", workers =>
                workers.AddHostedService(CreateBlockDispatcher));

            FitzBlockNotificationDispatcher CreateBlockDispatcher(IServiceProvider provider)
            {
                var observers = services.Where(static s =>
                    s.ServiceType == typeof(IOperationalBlockObserver) && !s.IsKeyedService).ToArray();

                if (observers is not [{ Lifetime: ServiceLifetime.Scoped }])
                {
                    throw new InvalidOperationException(
                        "Operational block notifications require exactly one scoped IOperationalBlockObserver.");
                }

                return new FitzBlockNotificationDispatcher(provider.GetRequiredService<FitzOperationalStore>(),
                    new FitzPartitionLeaseCompetitor(provider.GetRequiredService<IFitzClientAccessor>().Client.Lease),
                    provider.GetRequiredService<IServiceScopeFactory>(), notificationScopes,
                    provider.GetService<TimeProvider>() ?? TimeProvider.System,
                    provider.GetRequiredService<PortiaDependencyStartup>(),
                    provider.GetService<ILogger<FitzBlockNotificationDispatcher>>(),
                    provider.GetRequiredService<WorkerAdmission>());
            }
        }

        return this;
    }

    internal PortiaFitzBuilder(PortiaBuilder application)
    {
        _application = application;
        _workers = new Lazy<IReadOnlyList<FitzWorkerDefinition>>(() => [.. BuildWorkers()],
            LazyThreadSafetyMode.ExecutionAndPublication);
        _ = application.ConfigureWorker("Portia.Fitz", services =>
        {
            _ = services.AddSingleton(this);
            _ = services.AddSingleton<IHostedService, FitzApplicationWorkers>();
        });
    }

    internal IReadOnlyList<FitzWorkerDefinition> Workers => _workers.Value;
    internal string ScheduleQueueDependency { get; private set; } = FitzRequestQueuePublisher.Dependency;
    internal FleetRunOptions? Fleet { get; private set; }

    internal FitzClient? CoordinationClient { get; private set; }

    internal bool RequiresCoordination => Fleet is not null && _coordinatorRegistration is not null &&
        _application.Services.LastOrDefault(static registration => !registration.IsKeyedService &&
            registration.ServiceType == typeof(IWorkloadPartitionCoordinator)) == _coordinatorRegistration &&
        (_capabilities.Contains("processor-status-reader") ||
         (_application.Services.Any(static registration => registration.ImplementationType == typeof(PortiaWorkloadService)) &&
          _application.Services.Any(static registration =>
              registration.ServiceType == typeof(WorkloadRegistration) || registration.ServiceType == typeof(BootstrapRegistration))));

    internal void RegisterCoordinator()
    {
        if (_application.Services.Any(static registration => !registration.IsKeyedService &&
                registration.ServiceType == typeof(IWorkloadCoordinator)))
        {
            return;
        }

        _coordinatorRegistration = ServiceDescriptor.Singleton<IWorkloadPartitionCoordinator>(provider => new FitzWorkloadCoordinator(
            provider.GetRequiredService<FitzApplicationConnection>(), this, provider.GetService<ILogger<FleetPartitionRunner>>(),
            provider.GetService<TimeProvider>()));
        _application.Services.TryAdd(_coordinatorRegistration);
    }

    internal string ProcessorStatusNamespace => _processorStatusNamespace ?? Fleet?.MembershipSelector
        ?? "lease://portia/portia-members/*";

    /// <summary>Registers event persistence, its reader/writer aliases, and JSON event serialization.</summary>
    internal PortiaFitzBuilder AddEventStore()
    {
        if (!_capabilities.Add("events"))
            return this;

        var services = _application.Services;
        services.TryAddSingleton<IEventStore>(provider =>
        {
            var client = provider.GetRequiredService<FitzApplicationConnection>().Client;
            var store = new FitzEventStore(client.Stream, provider.GetRequiredService<IDomainEventSerializer>(),
                provider.GetService<ILogger<FitzEventStore>>(),
                provider.GetService<TimeProvider>() ?? TimeProvider.System);
            // A reconnect wakes every subscription, since commits made while disconnected raise none.
            _ = store.WatchConnection(() => client.State);
            return store;
        });
        services.TryAddSingleton<IDomainEventReader>(provider => provider.GetRequiredService<IEventStore>());
        services.TryAddSingleton<IDomainEventWriter>(provider => provider.GetRequiredService<IEventStore>());
        // Push wake-ups come from the event store when it can notify. An application that registers its
        // own IEventStore without registering an IDomainEventNotifier resolves none here, and its workers
        // poll on their configured interval instead.
        services.TryAddSingleton(provider =>
            (provider.GetRequiredService<IEventStore>() as IDomainEventNotifier)!);
        return this;
    }

    /// <summary>Registers outbound RPC, queue, notice, and scheduling clients without starting listeners.</summary>
    internal PortiaFitzBuilder AddRequestClients()
    {
        if (!_capabilities.Add("clients"))
            return this;

        _ = _application.AddProcessorStatus();
        var services = _application.Services;
        AddSerializers(services);

        services.TryAddSingleton<IRemoteRequestSender>(provider => new FitzRemoteRequestSender(
            provider.GetRequiredService<FitzApplicationConnection>().Client.Rpc,
            provider.GetRequiredService<IRequestSerializer>(),
            provider.GetRequiredService<IRequestOutcomeDeserializer>(),
            provider.GetRequiredService<RequestTransportCatalog>()));
        services.TryAddSingleton<IProcessorStatusClient>(provider => new FitzProcessorStatusClient(
            provider.GetRequiredService<IRemoteRequestSender>(), () => ProcessorStatusNamespace,
            provider.GetService<TimeProvider>(), () => Fleet?.ShardCount ?? FleetRunOptions.DefaultShardCount));
        services.TryAddSingleton<IProcessorStatusRpcRegistrar>(provider => new FitzProcessorStatusRpcRegistrar(
            provider.GetRequiredService<FitzApplicationConnection>(),
            provider.GetRequiredService<IServiceScopeFactory>(),
            provider.GetRequiredService<RequestTransportCatalog>(), () => ProcessorStatusNamespace,
            provider.GetService<ILogger<FitzProcessorStatusRpcRegistrar>>(), provider.GetService<TimeProvider>(),
            () => Fleet?.ShardCount ?? FleetRunOptions.DefaultShardCount));
        services.TryAddSingleton<IRequestQueuePublisher>(provider => new FitzRequestQueuePublisher(
            provider.GetRequiredService<FitzApplicationConnection>().Client.Queue,
            provider.GetRequiredService<IRequestSerializer>(),
            provider.GetRequiredService<RequestTransportCatalog>()));
        services.TryAddSingleton<INoticeRequestSender>(provider => new FitzNoticeRequestSender(
            provider.GetRequiredService<FitzApplicationConnection>().Client.Notice,
            provider.GetRequiredService<IRequestSerializer>(),
            provider.GetRequiredService<RequestTransportCatalog>()));
        services.TryAddSingleton<IRequestScheduler>(provider => new FitzRequestScheduler(
            provider.GetRequiredService<IFitzClientAccessor>().Client.Schedule,
            provider.GetRequiredService<IRequestSerializer>(),
            provider.GetRequiredService<RequestTransportCatalog>()));
        return this;
    }

    /// <summary>Activates selected request workers. Queue and RPC routes require explicit selection.</summary>
    /// <returns>This builder, for chaining.</returns>
    public PortiaFitzBuilder AddRequestWorkers() => EnableWorkers(AllBuiltInTransports, false);

    /// <summary>Exposes a callable request through its declared Fitz RPC route.</summary>
    /// <typeparam name="TRequest">The request contract to serve over RPC.</typeparam>
    /// <returns>This builder, for chaining.</returns>
    public PortiaFitzBuilder AddRpcRoute<TRequest>() where TRequest : IRequestBase
    {
        _ = _rpcRequests.Add(typeof(TRequest));
        return EnableWorkers([RequestTransportId.Callable], false);
    }

    /// <summary>Exposes a no-result request through its declared Fitz queue route.</summary>
    /// <typeparam name="TRequest">The request contract to accept from the queue.</typeparam>
    /// <returns>This builder, for chaining.</returns>
    public PortiaFitzBuilder AddQueueRoute<TRequest>() where TRequest : IRequest
    {
        _ = _queueRequests.Add(typeof(TRequest));
        return EnableWorkers([RequestTransportId.Queue], false);
    }

    /// <summary>Activates notice listeners for all selected handlers accepting notifiable requests.</summary>
    /// <returns>This builder, for chaining.</returns>
    public PortiaFitzBuilder AddNoticeWorkers() => EnableWorkers([RequestTransportId.Notice], true);

    /// <summary>Activates schedule listeners for all selected handlers accepting schedulable requests.</summary>
    /// <returns>This builder, for chaining.</returns>
    public PortiaFitzBuilder AddScheduledWorkers() => EnableWorkers([RequestTransportId.Schedule], true);

    /// <summary>Sets the worker admission dependency used by schedule handoffs to a different queue provider.</summary>
    /// <param name="dependency">The stable dependency name shared with workloads using that provider. Defaults to fitz.queue.</param>
    /// <returns>This builder, for chaining.</returns>
    public PortiaFitzBuilder UseScheduleQueueDependency(string dependency)
    {
        ScheduleQueueDependency = IdentityText.Require(dependency, nameof(dependency));
        return this;
    }

    /// <summary>
    ///     Uses a separate caller-owned client for fleet coordination: membership, shard leases and owner probes.
    ///     A busy shared client can delay lease renewals until ownership is lost; an owned connection
    ///     (<c>AddFitz</c>) opens its own coordination client, and a borrowed one coordinates on the shared
    ///     client unless this supplies another. Portia neither connects nor disposes it.
    /// </summary>
    /// <param name="client">A connected client for the same broker.</param>
    /// <returns>This builder, for chaining.</returns>
    public PortiaFitzBuilder UseCoordinationClient(FitzClient client)
    {
        ArgumentNullException.ThrowIfNull(client);
        CoordinationClient = client;
        return this;
    }

    /// <summary>Disables inbound request listeners while retaining Fitz persistence and outbound clients.</summary>
    /// <returns>This builder, for chaining.</returns>
    public PortiaFitzBuilder DisableRequestWorkers()
    {
        _workerTransports.Clear();
        _requiredWorkerTransports.Clear();
        _rpcRequests.Clear();
        _queueRequests.Clear();
        _workerSelectionExplicit = true;
        return this;
    }

    /// <summary>Configures membership for the application's explicitly leased component workloads.</summary>
    /// <param name="options">The membership selector and its lease and timing settings.</param>
    /// <returns>This builder, for chaining.</returns>
    /// <exception cref="InvalidOperationException">The application already configured a different fleet.</exception>
    public PortiaFitzBuilder UseFleet(FleetRunOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate([]);

        if (Fleet is not null && Fleet != options)
            throw new InvalidOperationException("This application has conflicting Fitz fleet configurations.");

        Fleet = options;
        return this;
    }

    /// <summary>Selects an application namespace for processor status RPC when no named fleet is configured.</summary>
    /// <param name="applicationName">A stable application name shared by callers and workers.</param>
    /// <returns>This builder, for chaining.</returns>
    /// <exception cref="ArgumentException">The application name is not an exact route segment.</exception>
    /// <exception cref="InvalidOperationException">A different status namespace was already selected.</exception>
    public PortiaFitzBuilder UseProcessorStatusRpc(string applicationName)
    {
        if (!FleetRunOptions.IsSegment(applicationName))
        {
            throw new ArgumentException("A processor status application name must be an exact route segment.",
                nameof(applicationName));
        }

        var value = $"lease://{applicationName}/portia-members/*";

        if (_processorStatusNamespace is not null && _processorStatusNamespace != value)
            throw new InvalidOperationException("This application has conflicting processor status namespaces.");

        _processorStatusNamespace = value;
        return this;
    }

    /// <summary>Serves authorized read-only processor status without starting application workloads.</summary>
    /// <remarks>Enable this on a separately hosted operator service with the application's shared workload
    /// registrations and native stores. The status client uses it when the owner endpoint is unavailable.</remarks>
    /// <returns>This builder, for chaining.</returns>
    public PortiaFitzBuilder AddProcessorStatusReader()
    {
        if (!_capabilities.Add("processor-status-reader"))
            return this;

        var services = _application.Services;
        services.TryAddSingleton<IProcessorOwnerProbe>(provider => new FitzProcessorOwnerProbe(
            provider.GetRequiredService<FitzApplicationConnection>().Coordination.Lease,
            provider.GetService<IWorkloadPartitionCoordinator>() is FitzWorkloadCoordinator ? Fleet : null,
            provider.GetService<TimeProvider>() ?? TimeProvider.System));
        _ = services.AddSingleton<IHostedService>(provider => new FitzProcessorStatusReader(
            provider.GetRequiredService<FitzApplicationConnection>(), provider.GetRequiredService<IServiceScopeFactory>(),
            provider.GetRequiredService<RequestTransportCatalog>(), () => ProcessorStatusNamespace,
            provider.GetService<ILogger<FitzProcessorStatusReader>>(),
            provider.GetService<TimeProvider>() ?? TimeProvider.System,
            provider.GetRequiredService<PortiaDependencyStartup>()));
        return this;
    }

    /// <summary>
    ///     Persists reactor progress in Fitz KV instead of requiring a second persistence technology.
    ///     This route is a base, not the literal resource every reactor transacts against:
    ///     <see cref="FitzKvCheckpointStore" /> derives one resource per reactor per tenant from it,
    ///     because this one store instance serves every reactor workload the app runs. Projector
    ///     progress is not registered here — a projector commits its checkpoint inside its own
    ///     repository's transaction, which is what <see cref="FitzKvProjectionStore" /> exists to
    ///     share, and that store derives its own per-workload resources the same way.
    ///     Progress commits default to <see cref="KvDurability.Buffered" />.
    /// </summary>
    /// <param name="route">The <c>kv://{realm}/{area}/{resource}</c> base route checkpoints are written under.</param>
    /// <returns>This builder, for chaining.</returns>
    /// <exception cref="ArgumentException">The route is not an exact three-segment Fitz KV route.</exception>
    /// <exception cref="InvalidOperationException">The application already selected a different route.</exception>
    public PortiaFitzBuilder UseKvCheckpoints(string route) => UseKvCheckpoints(route, KvDurability.Buffered);

    /// <summary>Selects reactor checkpoint storage with an explicit KV persistence choice.</summary>
    /// <param name="route">The checkpoint base route.</param>
    /// <param name="durability">The persistence requested when committing progress.</param>
    /// <returns>This builder, for chaining.</returns>
    /// <exception cref="ArgumentException">The route is not an exact three-segment Fitz KV route.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The durability is undefined.</exception>
    /// <exception cref="InvalidOperationException">The application selected conflicting checkpoint settings.</exception>
    public PortiaFitzBuilder UseKvCheckpoints(string route, KvDurability durability)
    {
        if (_operations)
            throw new InvalidOperationException("Independent checkpoint registrations cannot coexist with operations.");

        var validated = FitzKvCheckpoints.Route(route, nameof(route));
        _ = FitzKvCheckpoints.RequireDurability(durability);

        if (_checkpointRoute is not null)
        {
            if (!string.Equals(_checkpointRoute, validated, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"This application has conflicting Fitz KV checkpoint routes ('{_checkpointRoute}' and "
                    + $"'{validated}'). Reactor progress must resolve to one route, or a restart reads its "
                    + "checkpoints from a route that never received them and every reaction replays from zero.");
            }

            if (_checkpointDurability != durability)
            {
                throw new InvalidOperationException(
                    $"This application has conflicting Fitz KV checkpoint durability settings ('{_checkpointDurability}' and '{durability}').");
            }

            return this;
        }


        _checkpointRoute = validated;
        _checkpointDurability = durability;
        _application.Services.TryAddSingleton<IProjectionCheckpointStore>(provider =>
            new FitzKvCheckpointStore(provider.GetRequiredService<IFitzClientAccessor>().Client.Kv, validated, durability));
        return this;
    }

    /// <summary>
    ///     Persists the event-sourced tenant directory's roster and cursor in Fitz KV under
    ///     <paramref name="route" /> with buffered commits, so a restarted worker resumes tenant discovery
    ///     from the snapshot instead of replaying the whole lifecycle history.
    /// </summary>
    /// <param name="route">The exact three-segment <c>kv://</c> base route for the snapshot.</param>
    /// <returns>This builder, for chaining.</returns>
    public PortiaFitzBuilder UseKvTenantSnapshots(string route) => UseKvTenantSnapshots(route, KvDurability.Buffered);

    /// <summary>
    ///     Persists the event-sourced tenant directory's roster and cursor in Fitz KV under
    ///     <paramref name="route" /> with the given commit durability.
    /// </summary>
    /// <param name="route">The exact three-segment <c>kv://</c> base route for the snapshot.</param>
    /// <param name="durability">How snapshot commits are persisted.</param>
    /// <returns>This builder, for chaining.</returns>
    /// <exception cref="InvalidOperationException">A different route or durability was already selected.</exception>
    public PortiaFitzBuilder UseKvTenantSnapshots(string route, KvDurability durability)
    {
        var validated = FitzKvCheckpoints.Route(route, nameof(route));
        _ = FitzKvCheckpoints.RequireDurability(durability);

        if (_tenantSnapshotRoute is not null)
        {
            if (!string.Equals(_tenantSnapshotRoute, validated, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"This application has conflicting Fitz KV tenant snapshot routes ('{_tenantSnapshotRoute}' and '{validated}').");
            }

            if (_tenantSnapshotDurability != durability)
            {
                throw new InvalidOperationException(
                    $"This application has conflicting Fitz KV tenant snapshot durability settings ('{_tenantSnapshotDurability}' and '{durability}').");
            }

            return this;
        }


        _tenantSnapshotRoute = validated;
        _tenantSnapshotDurability = durability;
        _application.Services.TryAddSingleton<ITenantDirectorySnapshotStore>(provider =>
        {
            var client = provider.GetRequiredService<IFitzClientAccessor>().Client;
            var frameSize = client is FitzClient fitz ? fitz.Config.MaxFrameSize : FitzLimits.MaxFrameSize;
            return new FitzKvTenantDirectorySnapshotStore(client.Kv, validated, durability, frameSize);
        });
        return this;
    }

    PortiaFitzBuilder EnableWorkers(IEnumerable<RequestTransportId> transports, bool requireMatch)
    {
        if (_workerSelectionExplicit)
        {
            _workerTransports.UnionWith(transports);
        }
        else
        {
            _workerTransports.Clear();
            _workerTransports.UnionWith(transports);
            _workerSelectionExplicit = true;
        }

        if (requireMatch)
            _requiredWorkerTransports.UnionWith(transports);

        AddSerializers(_application.Services);
        return this;
    }

    IEnumerable<RequestTransportRegistration> SelectedRequests(RequestTransportId transport)
        => _application.SelectedRequests(transport)
            .Where(static descriptor => descriptor.RequestType != typeof(GetProcessorStatus));

    List<FitzWorkerDefinition> BuildWorkers()
    {
        ValidateRequiredWorkers();
        var workers = new List<FitzWorkerDefinition>();
        var keys = new HashSet<string>(StringComparer.Ordinal);

        // Each transport supplies the definition it wants built, so a new worker kind is a new
        // record and a line here rather than another arm in a switch over stringly-typed kinds.
        AddRpc();
        AddQueues();
        AddTransport(RequestTransportId.Notice, FitzNoticeWorkerDefinition.For);
        AddTransport(RequestTransportId.Schedule, FitzScheduleWorkerDefinition.For);
        return workers;

        void AddRpc()
        {
            if (!_workerTransports.Contains(RequestTransportId.Callable) || _rpcRequests.Count == 0)
                return;

            var contracts = SelectedRequests(RequestTransportId.Callable).ToDictionary(item => item.RequestType);

            foreach (var request in _rpcRequests)
            {
                if (!contracts.TryGetValue(request, out var contract) || contract.RegisterRpc is null)
                {
                    throw new InvalidOperationException(
                        $"AddRpcRoute selected '{request.FullName}' without a matching handler and generated RPC contract.");
                }
            }

            AddWorker(new FitzRpcWorkerDefinition(Array.AsReadOnly(_rpcRequests.ToArray())));
        }

        void AddQueues()
        {
            if (!_workerTransports.Contains(RequestTransportId.Queue) || _queueRequests.Count == 0)
                return;

            var contracts = SelectedRequests(RequestTransportId.Queue).ToDictionary(item => item.RequestType);
            var routes = new HashSet<string>(StringComparer.Ordinal);
            var exposure = new Dictionary<Type, RequestRouteAttribute>();

            foreach (var request in _queueRequests)
            {
                if (!contracts.TryGetValue(request, out var contract))
                {
                    throw new InvalidOperationException(
                        $"AddQueueRoute selected '{request.FullName}' without a matching handler and queue contract.");
                }

                exposure.Add(request, contract.Route);
                _ = routes.Add(FitzRoutedWorkerDefinition.Format(FitzQueueWorkerDefinition.QueueScheme, contract.Route, false));
            }

            var exposedContracts = exposure.ToFrozenDictionary();

            foreach (var route in routes)
                AddWorker(new FitzQueueWorkerDefinition(route, exposedContracts));
        }

        void AddTransport(RequestTransportId transport, Func<RequestRouteAttribute, FitzWorkerDefinition> create)
        {
            if (!_workerTransports.Contains(transport))
                return;

            foreach (var registration in SelectedRequests(transport))
                AddWorker(create(registration.Route));
        }

        void AddWorker(FitzWorkerDefinition worker)
        {
            if (keys.Add(worker.Key))
                workers.Add(worker);
        }
    }

    void ValidateRequiredWorkers()
    {
        Require(RequestTransportId.Notice, "AddNoticeWorkers()", "notifiable");
        Require(RequestTransportId.Schedule, "AddScheduledWorkers()", "schedulable");

        void Require(RequestTransportId transport, string selector, string capability)
        {
            if (_requiredWorkerTransports.Contains(transport) && !SelectedRequests(transport).Any())
            {
                throw new InvalidOperationException(
                    $"{selector} selected no {capability} request handlers. Select a matching handler or remove the worker selector.");
            }
        }
    }

    static void AddSerializers(IServiceCollection services)
    {
        services.TryAddSingleton(provider =>
            new RequestTransportCatalog(provider.GetServices<RequestTransportRegistration>()));
        services.TryAddSingleton(provider => new JsonRequestSerializer(
            provider.GetServices<RequestTransportRegistration>(),
            provider.GetRequiredKeyedService<JsonSerializerOptions>(PortiaServiceKeys.Json)));
        services.TryAddSingleton<IRequestSerializer>(provider => provider.GetRequiredService<JsonRequestSerializer>());
        services.TryAddSingleton<IRequestDeserializer>(provider =>
            provider.GetRequiredService<JsonRequestSerializer>());
        services.TryAddSingleton<IRequestOutcomeSerializer>(provider =>
            provider.GetRequiredService<JsonRequestSerializer>());
        services.TryAddSingleton<IRequestOutcomeDeserializer>(provider =>
            provider.GetRequiredService<JsonRequestSerializer>());
    }
}
