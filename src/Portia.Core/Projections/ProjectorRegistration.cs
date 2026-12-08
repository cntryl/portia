using Microsoft.Extensions.DependencyInjection;

namespace Cntryl.Portia;

/// <summary>
///     Describes how one registered projector resolves and runs a pass. Built by
///     <c>PortiaBuilder.AddProjector</c>.
/// </summary>
sealed class ProjectorRegistration(
    Type projectorType,
    Type writePort,
    CheckpointIdentity identity,
    Func<IServiceProvider, Projector> resolve,
    Func<bool> acceptsPort) : IWorkloadDescriptor
{
    internal IReadOnlyList<string>? Subscriptions { get; init; }

    bool IWorkloadDescriptor.Matches(IWorkloadDescriptor other) =>
        other is ProjectorRegistration descriptor && identity == descriptor.Identity && writePort == descriptor.WritePort;

    CheckpointIdentity Identity => identity;
    Type WritePort => writePort;

    internal Type ProjectorType => projectorType;

    Type IWorkloadDescriptor.ComponentType => ProjectorType;
    CheckpointIdentity IWorkloadDescriptor.ProjectionIdentity => identity;

    internal void ValidateComposition(IServiceCollection services)
    {
        var ports = services.Where(service => service.ServiceType == writePort && !service.IsKeyedService).ToArray();

        if (ports is not [{ Lifetime: ServiceLifetime.Scoped }])
            throw BindingError($"register exactly one unkeyed scoped service for the write port. Found {ports.Length} unkeyed registrations.");

        if (ports[0].ImplementationType is { } adapter && !typeof(IProjectionStore).IsAssignableFrom(adapter))
            throw BindingError($"the adapter '{adapter}' must implement {nameof(IProjectionStore)}.");

        if (services.Count(service => service.ServiceType == projectorType && !service.IsKeyedService) != 1)
            throw BindingError("remove the separate projector registration because AddProjector registers the component.");

        if (!acceptsPort())
            throw BindingError("take the write port as an unkeyed parameter in each public constructor, or mark the constructor that takes it with ActivatorUtilitiesConstructor.");
    }

    internal InvalidOperationException BindingError(string detail, Exception? innerException = null) =>
        new($"Projector '{identity.ComponentName}' ({projectorType.Name}) expects write port '{writePort.Name}': {detail}", innerException);

    string IWorkloadDescriptor.Kind => ProcessorKinds.Projector;

    void IWorkloadDescriptor.Register(IServiceCollection services) => _ = services.AddSingleton(this);

    void IWorkloadDescriptor.Bind(IServiceProvider services, WorkloadIdentity identity, string? componentName)
        => resolve(services).BindWorkload(identity, componentName);

    EventStreamPattern IWorkloadDescriptor.Pattern(IServiceProvider services) => resolve(services).Pattern;

    void IWorkloadDescriptor.Validate(IServiceProvider services, string componentName, ProjectionRunOptions processing)
        => ValidateStore(resolve(services));

    ValueTask<ProjectionCheckpoint> IWorkloadDescriptor.LoadCheckpoint(
        IServiceProvider services,
        ProjectionRunOptions options,
        CancellationToken ct
    )
    {
        var component = resolve(services);
        ValidateStore(component, requireWritable: false);
        return ProcessorCheckpoints.LoadAsync(component.Store, component.Identity, ct);
    }

    void ValidateStore(Projector component, bool requireWritable = true)
    {
        try
        {
            component.ValidateStore(requireWritable);
        }
        catch (InvalidOperationException error)
        {
            throw BindingError(error.Message, error);
        }
    }

    async ValueTask<ProjectionPassResult> IWorkloadDescriptor.RunPass(
        IServiceProvider services,
        ProjectionRunOptions options,
        ProjectionCheckpoint? checkpoint,
        CancellationToken ct
    )
    {
        options.Validate();
        var projector = resolve(services);
        WorkloadBinding.Apply(services, projector.BindWorkload);
        ValidateStore(projector);
        checkpoint ??= await ProcessorCheckpoints.LoadAsync(projector.Store, projector.Identity, ct).ConfigureAwait(false);
        return await services.GetRequiredService<ProjectorRunner>().RunPassAsync(
                services.GetService<OperationalExecution>()?.Session, projector, checkpoint.Value, options, ct)
            .ConfigureAwait(false);
    }

    internal Projector Resolve(IServiceProvider services) => resolve(services);
}
