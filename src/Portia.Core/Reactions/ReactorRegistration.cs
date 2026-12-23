using Microsoft.Extensions.DependencyInjection;

namespace Cntryl.Portia;

/// <summary>Describes how one registered reactor binds, subscribes, loads progress, and runs a pass.</summary>
sealed class ReactorRegistration : IWorkloadDescriptor
{
    readonly Func<IServiceProvider, Reactor> _resolve;
    readonly EventStreamPattern _source;
    readonly Action<IServiceCollection> _registerAdapter;

    ReactorRegistration(
        Type reactorType,
        Func<IServiceProvider, Reactor> resolve,
        EventStreamPattern source,
        Action<IServiceCollection> registerAdapter
    )
    {
        ReactorType = reactorType;
        _resolve = resolve;
        _source = source;
        _registerAdapter = registerAdapter;
    }

    internal Type ReactorType { get; }

    EventStreamPattern IWorkloadDescriptor.DeclaredPattern => _source;

    Type IWorkloadDescriptor.ComponentType => ReactorType;


    bool IWorkloadDescriptor.Matches(IWorkloadDescriptor other) =>
        other is ReactorRegistration registration && _source == registration._source;

    string IWorkloadDescriptor.Kind => ProcessorKinds.Reactor;

    void IWorkloadDescriptor.Register(IServiceCollection services)
    {
        _ = services.AddSingleton(this);
        _registerAdapter(services);
    }

    void IWorkloadDescriptor.Bind(IServiceProvider services, WorkloadIdentity identity, string? componentName)
        => _resolve(services).BindWorkload(identity, componentName);

    EventStreamPattern IWorkloadDescriptor.Pattern(IServiceProvider services) => _resolve(services).Pattern;

    // A reactor's checkpoint store serves every reactor, so there is no per-component binding to check.
    void IWorkloadDescriptor.Validate(IServiceProvider services, string componentName, ProjectionRunOptions processing)
    {
        if (_resolve(services).Checkpoints is not IConditionalProjectionCheckpointStore)
        {
            throw new InvalidOperationException(
                $"Reactor '{componentName}' requires a checkpoint store implementing " +
                $"{nameof(IConditionalProjectionCheckpointStore)} for conditional compare-and-advance saves.");
        }
    }

    ValueTask<ProjectionCheckpoint> IWorkloadDescriptor.LoadCheckpoint(
        IServiceProvider services,
        ProjectionRunOptions options,
        CancellationToken ct
    )
    {
        var component = _resolve(services);
        return ProcessorCheckpoints.LoadAsync(component.Checkpoints,
            new CheckpointIdentity(component.Name, component.Pattern), ct);
    }

    async ValueTask<ProjectionPassResult> IWorkloadDescriptor.RunPass(
        IServiceProvider services,
        ProjectionRunOptions options,
        ProjectionCheckpoint? checkpoint,
        CancellationToken ct
    )
    {
        options.Validate();
        var reactor = _resolve(services);
        WorkloadBinding.Apply(services, reactor.BindWorkload);
        checkpoint ??= await ProcessorCheckpoints.LoadAsync(reactor.Checkpoints,
            new CheckpointIdentity(reactor.Name, reactor.Pattern), ct).ConfigureAwait(false);
        return await services.GetRequiredService<ReactorRunner>()
            .ExecutePassAsync(reactor, checkpoint.Value, options, ct: ct).ConfigureAwait(false);
    }

    /// <summary>Resolves the reactor in the supplied application scope.</summary>
    /// <param name="services">The scope the reactor is resolved from.</param>
    /// <returns>The reactor instance for that scope.</returns>
    internal Reactor Resolve(IServiceProvider services) => _resolve(services);

    internal static ReactorRegistration Create<TReactor>(string name, EventStreamPattern source)
        where TReactor : class, IReactor
    {
        ReactorDispatch<TReactor>.EnsureInstalled();
        return new ReactorRegistration(typeof(TReactor),
            static services => services.GetRequiredService<ScopedReactor<TReactor>>().Reactor, source,
            services => services.AddScoped(provider => new ScopedReactor<TReactor>(ReactorDispatch<TReactor>.Create(
                provider.GetRequiredService<TReactor>(), provider.GetRequiredService<IProjectionCheckpointStore>(), name, source))));
    }

    sealed record ScopedReactor<T>(Reactor Reactor);
}
