using Microsoft.Extensions.DependencyInjection;

namespace Cntryl.Portia;

/// <summary>
///     What a hosted workload needs to know about one registered component, so hosting never asks
///     which kind of component it is. A descriptor answers for its own kind; adding a kind means
///     adding a descriptor, not another branch.
/// </summary>
interface IWorkloadDescriptor
{
    Type ComponentType { get; }

    /// <summary>Checks registration-specific settings for an already selected component type.</summary>
    bool Matches(IWorkloadDescriptor other) => Kind == other.Kind;

    /// <summary>Gets whether this kind of component can run a separate rebuild generation.</summary>
    bool SupportsRebuild { get; }

    /// <summary>Gets the component's <see cref="ProcessorKinds" /> value, as operators and the journal name it.</summary>
    string Kind { get; }

    void Bind(IServiceProvider services, WorkloadIdentity identity, string? componentName);
    EventStreamPattern Pattern(IServiceProvider services);

    /// <summary>
    ///     Checks at host startup, without binding anything, that the component resolved in
    ///     <paramref name="services" /> can run under <paramref name="componentName" />.
    /// </summary>
    /// <param name="services">A validation scope.</param>
    /// <param name="componentName">The name the component is registered under.</param>
    /// <param name="processing">The configured projection or reaction processing settings.</param>
    void Validate(IServiceProvider services, string componentName, ProjectionRunOptions processing);

    ValueTask<ProjectionCheckpoint> LoadCheckpoint(
        IServiceProvider services,
        ProjectionRunOptions options,
        CancellationToken ct
    );

    /// <summary>Runs one pass from <paramref name="checkpoint" />, or from a freshly loaded one when null.</summary>
    /// <remarks>Hosting supplies the checkpoint it already loaded under the operational journal.</remarks>
    ValueTask<ProjectionPassResult> RunPass(
        IServiceProvider services,
        ProjectionRunOptions options,
        ProjectionCheckpoint? checkpoint,
        CancellationToken ct
    );

    /// <summary>Registers this descriptor under its own concrete type for the container.</summary>
    /// <param name="services">The application's service collection.</param>
    void Register(IServiceCollection services);
}
