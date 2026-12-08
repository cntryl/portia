namespace Cntryl.Portia;

/// <summary>
///     Portia's own unit of projection work: a bounded batch of events applied to one
///     <see cref="IProjectionStore" /> with the data and the checkpoint committed atomically.
///     <para>
///         Applications never subclass this. They implement typed <see cref="IProjectorHandler{TEvent}" /> or
///         <see cref="IBatchProjectorHandler{TEvent}" /> handlers on an <see cref="IProjector" />, and the
///         generated dispatch is wrapped in a <c>DispatchedProjector</c> when the host registers it.
///     </para>
/// </summary>
abstract class Projector
{
    WorkloadIdentity? _boundIdentity;

    /// <summary>Uses the same repository for application writes and projection progress.</summary>
    /// <param name="store">The repository that holds both the projected data and its checkpoint.</param>
    /// <param name="pattern">The event streams this projector consumes.</param>
    /// <param name="name">The stable checkpoint name.</param>
    protected Projector(IProjectionStore store, EventStreamPattern pattern, string name)
    {
        Store = store ?? throw new ArgumentNullException(nameof(store));
        Pattern = pattern ?? throw new ArgumentNullException(nameof(pattern));
        Name = name;
        _ = IdentityText.Require(Name, nameof(Name));
    }

    /// <summary>
    ///     Gets the stable checkpoint name. Fixed for the life of this instance once the component
    ///     starts running: hosting replaces it with the name passed to <c>AddProjector</c>. It is never
    ///     reassigned afterwards; rebinding to a second workload throws rather than silently repointing
    ///     the checkpoint this component has already been writing.
    /// </summary>
    public string Name { get; private set; }

    /// <summary>
    ///     Gets the consumed event stream pattern, narrowed to the running workload's tenant when it
    ///     has one. Like <see cref="Name" />, fixed once the component starts running.
    /// </summary>
    public EventStreamPattern Pattern { get; private set; }

    internal IProjectionStore Store { get; }
    internal Type? ApplicationType { get; set; }

    /// <summary>
    ///     Applies the running workload's tenant and, when the workload is hosted, its name.
    ///     <paramref name="componentName" /> is the required <c>name</c> argument of <c>AddProjector</c>,
    ///     and null when the projector runs outside hosting.
    /// </summary>
    internal void BindWorkload(WorkloadIdentity identity, string? componentName)
    {
        if (!WorkloadComponentBinding.TryBind(ref _boundIdentity, identity, componentName, "Projector", GetType()))
            return;

        if (componentName is not null)
        {
            Name = componentName;
        }

        if (identity.Tenant is { } tenant)
        {
            Pattern = Pattern.BindTenant(tenant);
        }
    }

    /// <summary>Applies the current unit of work in source order.</summary>
    /// <param name="records">The events in this unit of work, in source order.</param>
    /// <param name="context">The projector context for the current batch.</param>
    /// <param name="ct">A token that can cancel the operation.</param>
    /// <returns>A task that completes once every event has been projected.</returns>
    internal abstract ValueTask<Result> ProjectAsync(
        IReadOnlyList<DomainEventRecord> records,
        IProjectorContext context,
        CancellationToken ct
    );
}
