using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Security.Claims;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Cntryl.Portia.Testing;

/// <summary>Composes a Portia application and its test dependencies once per test.</summary>
public sealed class ApplicationFixture : IAsyncDisposable
{
    readonly ServiceProvider _provider;
    readonly AsyncServiceScope _scope;
    readonly IAsyncDisposable[] _resources;
    readonly Lock _gate = new();
    Task? _disposal;

    /// <summary>Registers the feature and supplies default in-memory event and reactor checkpoint stores.</summary>
    /// <param name="configure">Registers application features and test dependencies before building the provider.</param>
    public ApplicationFixture(Action<PortiaBuilder> configure) : this(configure, [])
    {
    }

    internal ApplicationFixture(Action<PortiaBuilder> configure, params IAsyncDisposable[] resources)
    {
        ArgumentNullException.ThrowIfNull(configure);

        var services = new ServiceCollection();
        var builder = services.AddPortia();
        configure(builder);
        builder.ValidateProjectorComposition();
        services.TryAddSingleton<IEventStore, InMemoryEventStore>();
        services.TryAddSingleton<IDomainEventReader>(static provider => provider.GetRequiredService<IEventStore>());
        services.TryAddSingleton<IDomainEventWriter>(static provider => provider.GetRequiredService<IEventStore>());
        services.TryAddSingleton<IProjectionCheckpointStore, InMemoryProjectionCheckpointStore>();
        services.TryAddSingleton<InMemoryRequestTransports>();
        services.TryAddSingleton<IRequestQueuePublisher>(static provider => provider.GetRequiredService<InMemoryRequestTransports>());
        services.TryAddSingleton<INoticeRequestSender>(static provider => provider.GetRequiredService<InMemoryRequestTransports>());
        services.TryAddSingleton<IRemoteRequestSender>(static provider => provider.GetRequiredService<InMemoryRequestTransports>());
        services.TryAddSingleton<IRequestScheduler>(static provider => provider.GetRequiredService<InMemoryRequestTransports>());
        _provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
        _scope = _provider.CreateAsyncScope();
        _resources = resources;
    }

    /// <summary>Gets the test's scoped services for direct access to application repositories.</summary>
    public IServiceProvider Services => _scope.ServiceProvider;

    /// <summary>Dispatches a request using the application's registered bus in a fresh scope.</summary>
    /// <param name="request">The request to dispatch.</param>
    /// <param name="actor">The actor making the request.</param>
    /// <param name="ct">Cancels dispatch.</param>
    /// <returns>The application's result.</returns>
    [SuppressMessage("ApiDesign", "RS0026", Justification = "The request type selects the overload, as on IRequestBus.")]
    public async ValueTask<Result> SendAsync(IUnaryRequest request, ClaimsPrincipal actor, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(actor);

        await using var scope = _provider.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IRequestBus>().SendAsync(request, actor, ct).ConfigureAwait(false);
    }

    /// <summary>Dispatches a result-bearing request using the application's registered bus in a fresh scope.</summary>
    /// <param name="request">The request to dispatch.</param>
    /// <param name="actor">The actor making the request.</param>
    /// <param name="ct">Cancels dispatch.</param>
    /// <typeparam name="TOut">The value produced by the request.</typeparam>
    /// <returns>The application's result.</returns>
    [SuppressMessage("ApiDesign", "RS0026", Justification = "The request type selects the overload, as on IRequestBus.")]
    public async ValueTask<Result<TOut>> SendAsync<TOut>(IRequest<TOut> request, ClaimsPrincipal actor, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(actor);

        await using var scope = _provider.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IRequestBus>().SendAsync(request, actor, ct).ConfigureAwait(false);
    }

    /// <summary>Streams a request through the registered bus, with a fresh scope for each enumeration.</summary>
    /// <param name="request">The request to stream.</param>
    /// <param name="actor">The actor making the request.</param>
    /// <param name="ct">Cancels enumeration.</param>
    /// <typeparam name="TOut">The streamed item type.</typeparam>
    /// <returns>The items produced by the application's handler.</returns>
    public async IAsyncEnumerable<TOut> StreamAsync<TOut>(
        IStreamRequest<TOut> request,
        ClaimsPrincipal actor,
        [EnumeratorCancellation] CancellationToken ct = default
    )
    {
        ArgumentNullException.ThrowIfNull(actor);

        await using var scope = _provider.CreateAsyncScope();
        var bus = scope.ServiceProvider.GetRequiredService<IRequestBus>();

        await foreach (var item in bus.StreamAsync(request, actor, ct).WithCancellation(ct).ConfigureAwait(false))
            yield return item;
    }

    /// <summary>Drains registered processors over the fixture's configured event source using their real checkpoints.</summary>
    /// <param name="tenants">Tenant workloads to run alongside global workloads. May be empty for global-only processors.</param>
    /// <param name="ct">Cancels processing.</param>
    /// <returns>A task that completes when all selected processors are idle.</returns>
    public async ValueTask RunUntilIdleAsync(IReadOnlyCollection<TenantId> tenants, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(tenants);
        _ = await _provider.RunUntilIdleAsync(tenants, ct: ct).ConfigureAwait(false);
    }

    /// <summary>Drains one registered projector or reactor from its saved checkpoint.</summary>
    /// <typeparam name="TProcessor">The registered processor type.</typeparam>
    /// <param name="tenant">The selected tenant for a tenant-scoped processor. Omit for a global processor.</param>
    /// <param name="ct">Cancels processing.</param>
    /// <returns>The processor's committed checkpoint when it becomes idle.</returns>
    public ValueTask<ProjectionCheckpoint> RunProcessorUntilIdleAsync<TProcessor>(TenantId? tenant = null, CancellationToken ct = default)
        where TProcessor : class =>
        TestProcessorRunner.RunProcessorUntilIdleAsync<TProcessor>(_provider, tenant, ct);

    /// <summary>Disposes the application scopes and any providers owned by the fixture.</summary>
    public ValueTask DisposeAsync()
    {
        lock (_gate)
            return new ValueTask(_disposal ??= DisposeCoreAsync());
    }

    async Task DisposeCoreAsync()
    {
        await Task.Yield();
        List<Exception> failures = [];
        await TestCleanup.DisposeAsync(_scope, failures).ConfigureAwait(false);
        await TestCleanup.DisposeAsync(_provider, failures).ConfigureAwait(false);

        foreach (var resource in _resources)
            await TestCleanup.DisposeAsync(resource, failures).ConfigureAwait(false);

        TestCleanup.ThrowIfFailed(failures);
    }
}
