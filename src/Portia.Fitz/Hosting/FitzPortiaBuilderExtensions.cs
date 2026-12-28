using System.Globalization;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Cntryl.Portia;

/// <summary>Connects shared Portia application setup to Fitz.</summary>
public static class FitzPortiaBuilderExtensions
{
    static readonly ConditionalWeakTable<PortiaBuilder, FitzSetup> Setups = [];

    // Private, because the composition root is public and a caller may lock it for its own purposes.
    static readonly Lock SetupGate = new();

    /// <summary>Adds Fitz persistence, clients, coordination, and workers for every selected request transport.</summary>
    /// <param name="application">The application composition root to connect to Fitz.</param>
    /// <param name="configuration">The <c>Fitz</c> configuration section.</param>
    /// <returns>The same composition root, for chaining.</returns>
    public static PortiaBuilder AddFitz(this PortiaBuilder application, IConfiguration configuration) =>
        application.AddFitz(configuration, static _ => { });

    /// <summary>Configures an owned client and optional named fleet.</summary>
    /// <param name="application">The application composition root to connect to Fitz.</param>
    /// <param name="configuration">
    ///     The <c>Fitz</c> configuration section, supplying <c>Endpoint</c> and
    ///     optionally <c>Token</c> and <c>ApplicationName</c>. A named fleet can specify
    ///     <c>ShardCount</c> and <c>ReconciliationInterval</c>.
    /// </param>
    /// <param name="configure">Selects which workers run and how the fleet is composed.</param>
    /// <returns>The same composition root, for chaining.</returns>
    /// <exception cref="ArgumentException">A configured value is missing or out of range.</exception>
    public static PortiaBuilder AddFitz(
        this PortiaBuilder application,
        IConfiguration configuration,
        Action<PortiaFitzBuilder> configure
    )
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var endpoint = configuration["Endpoint"];

        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) || uri.Scheme is not ("ws" or "wss"))
        {
            throw new ArgumentException("Fitz:Endpoint must be an absolute ws:// or wss:// URI.",
                nameof(configuration));
        }

        var token = configuration["Token"];
        var fleet = ReadFleet(configuration);
        var settings = new ClientConfig(uri) { TokenProvider = token is null ? null : _ => ValueTask.FromResult(token) };
        return Register(application, builder =>
        {
            if (fleet is not null)
                _ = builder.UseFleet(fleet);

            configure(builder);
        }, (provider, fitz) => Owned(settings, provider, fitz), (uri, token));
    }

    static FleetRunOptions? ReadFleet(IConfiguration configuration)
    {
        var name = configuration["ApplicationName"];
        var shardCount = FleetRunOptions.DefaultShardCount;
        var interval = FleetRunOptions.DefaultReconciliationInterval;

        if (name is not null && !FleetRunOptions.IsSegment(name))
            throw new ArgumentException("Fitz:ApplicationName must be an exact route segment.", nameof(configuration));

        if (configuration["ShardCount"] is { } count &&
            (name is null || !int.TryParse(count, NumberStyles.None, CultureInfo.InvariantCulture, out shardCount)
                || shardCount is < 1 or > FleetRunOptions.MaximumShardCount))
        {
            throw new ArgumentException(
                $"Fitz:ShardCount requires Fitz:ApplicationName and an integer from 1 to {FleetRunOptions.MaximumShardCount}.",
                nameof(configuration));
        }

        if (configuration["ReconciliationInterval"] is { } duration &&
            (name is null || !TimeSpan.TryParseExact(duration, "c", CultureInfo.InvariantCulture, out interval)
                || interval <= TimeSpan.Zero || interval > FleetRunOptions.MaximumTimerInterval))
        {
            throw new ArgumentException(
                "Fitz:ReconciliationInterval requires Fitz:ApplicationName and a positive timer interval in TimeSpan constant format.",
                nameof(configuration));
        }

        return name is null ? null : new FleetRunOptions
        {
            MembershipSelector = $"lease://{name}/portia-members/*",
            ShardCount = shardCount,
            ReconciliationInterval = interval
        };
    }

    /// <summary>Configures an owned client, including an optional rotating backend token provider.</summary>
    /// <param name="application">The application composition root to connect to Fitz.</param>
    /// <param name="configuration">The Fitz client settings.</param>
    /// <returns>The same composition root, for chaining.</returns>
    public static PortiaBuilder AddFitz(
        this PortiaBuilder application,
        ClientConfig configuration
    ) =>
        application.AddFitz(configuration, static _ => { });

    /// <summary>Configures an owned client with optional worker selection or fleet membership.</summary>
    /// <param name="application">The application composition root to connect to Fitz.</param>
    /// <param name="configuration">The Fitz client settings.</param>
    /// <param name="configure">Selects which workers run and how the fleet is composed.</param>
    /// <returns>The same composition root, for chaining.</returns>
    public static PortiaBuilder AddFitz(
        this PortiaBuilder application,
        ClientConfig configuration,
        Action<PortiaFitzBuilder> configure
    )
    {
        ArgumentNullException.ThrowIfNull(configuration);
        return Register(application, configure, (provider, fitz) => Owned(configuration, provider, fitz), configuration);
    }

    /// <summary>Uses an already connected client and hosts every selected request transport.</summary>
    /// <param name="application">The application composition root to connect to Fitz.</param>
    /// <param name="client">The caller-owned client; Portia does not dispose it.</param>
    /// <returns>The same composition root, for chaining.</returns>
    public static PortiaBuilder AddFitz(this PortiaBuilder application, FitzClient client) =>
        application.AddFitz(client, static _ => { });

    /// <summary>Uses an already connected client with optional worker selection or fleet membership.</summary>
    /// <param name="application">The application composition root to connect to Fitz.</param>
    /// <param name="client">The caller-owned client; Portia does not dispose it.</param>
    /// <param name="configure">Selects which workers run and how the fleet is composed.</param>
    /// <returns>The same composition root, for chaining.</returns>
    public static PortiaBuilder AddFitz(
        this PortiaBuilder application,
        FitzClient client,
        Action<PortiaFitzBuilder> configure
    )
    {
        ArgumentNullException.ThrowIfNull(client);
        return Register(application, configure, (_, fitz) => new FitzApplicationConnection(client, false,
            fitz.CoordinationClient, requiresCoordination: fitz.RequiresCoordination), client);
    }

    static PortiaBuilder Register(
        PortiaBuilder application,
        Action<PortiaFitzBuilder> configure,
        Func<IServiceProvider, PortiaFitzBuilder, FitzApplicationConnection> connection,
        object identity
    )
    {
        ArgumentNullException.ThrowIfNull(application);
        ArgumentNullException.ThrowIfNull(configure);
        var services = application.Services;
        lock (SetupGate)
        {
            if (Setups.TryGetValue(application, out var existing))
            {
                if (!Equals(existing.Identity, identity))
                {
                    throw new InvalidOperationException(
                        "This application has conflicting Fitz connections. Configure one shared connection.");
                }

                configure(existing.Builder);
                return application;
            }

            var builder = new PortiaFitzBuilder(application);
            services.TryAddEnumerable(ServiceDescriptor.Singleton<ITransientExceptionClassifier,
                FitzTransientExceptionClassifier>());
            _ = services.AddSingleton(new CapacityClassifier(static (error, dependencies) => error switch
            {
                StreamException { DomainCode: FitzErrorCodes.StreamBusy } => WorkerAdmission.Events,
                KvException { DomainCode: FitzErrorCodes.KvBusy } =>
                    dependencies.Contains(WorkerAdmission.Operations) ? WorkerAdmission.Operations : WorkerAdmission.Projections,
                _ => null
            }));
            _ = services.AddSingleton(new CapacityClassifier(static (error, _) => error switch
            {
                NoticeException { DomainCode: FitzErrorCodes.NoticeBusy } => "fitz.notice",
                QueueException { DomainCode: FitzErrorCodes.QueueFull } => FitzRequestQueuePublisher.Dependency,
                ScheduleException { DomainCode: FitzErrorCodes.ScheduleBusy } => "fitz.schedule",
                _ => null
            }, DuringHandling: true));
            _ = services.AddSingleton(provider => connection(provider, builder));

            if (identity is FitzClient borrowed)
                services.TryAddSingleton<IFitzClientAccessor>(new BorrowedFitzClientAccessor(borrowed));
            else
                services.TryAddSingleton<IFitzClientAccessor>(static provider => provider.GetRequiredService<FitzApplicationConnection>());

            application.RequireProviderDependency<FitzStartupDependency>("fitz", new StartupDependencySetup(
                ConnectAsync: static (provider, ct) => provider.GetRequiredService<FitzApplicationConnection>().ConnectAsync(ct)));
            Setups.Add(application, new FitzSetup(identity, builder));
            builder.RegisterCoordinator();
            _ = builder.AddEventStore().AddRequestClients();
            configure(builder);
            return application;
        }
    }

    // An owned connection opens a second client from the same settings: for fleet coordination where the
    // process needs it, otherwise for event appends. An application that connects Fitz itself gets neither.
    static FitzApplicationConnection Owned(ClientConfig settings, IServiceProvider provider, PortiaFitzBuilder fitz)
    {
        var clock = provider.GetService<TimeProvider>() ?? TimeProvider.System;
        var required = fitz.RequiresCoordination;
        var connects = provider.GetRequiredService<PortiaDependencyStartup>().Requires("fitz");
        var ownsCoordination = fitz.CoordinationClient is null && connects;
        return new FitzApplicationConnection(new FitzClient(settings, clock), true,
            ownsCoordination ? new FitzClient(settings, clock) : fitz.CoordinationClient, ownsCoordination, required,
            connects && !required
                ? new FitzAppendConnection(() => new FitzClient(settings, clock), clock,
                    provider.GetService<ILogger<FitzAppendConnection>>())
                : null);
    }

    sealed record FitzSetup(object Identity, PortiaFitzBuilder Builder);

    sealed class BorrowedFitzClientAccessor(FitzClient client) : IFitzClientAccessor
    {
        public IFitzClient Client { get; } = client;
    }
}
