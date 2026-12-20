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

    protected Projector(IProjectionStore store, EventStreamPattern pattern, string name)
        : this(store, new CheckpointIdentity(name, pattern))
    {
    }

    protected Projector(IProjectionStore store, CheckpointIdentity identity)
    {
        Store = store ?? throw new ArgumentNullException(nameof(store));
        Identity = identity ?? throw new ArgumentNullException(nameof(identity));
    }

    public string Name => Identity.ComponentName;

    public EventStreamPattern Pattern => Identity.Pattern;

    internal CheckpointIdentity Identity { get; private set; }
    internal IProjectionStore Store { get; }
    internal Type? ApplicationType { get; set; }
    internal IReadOnlyList<Type> EventTypes { get; init; } = [];

    internal void ValidateStore(bool requireWritable = true)
    {
        if (Store is IProjectorBoundStore bound)
        {
            bound.EnsureServes(Identity);

            if (requireWritable)
                bound.EnsureWritable();
        }

        if (Store is IVersionedProjectionStore versioned)
            versioned.ValidateVersion(Identity.Version);
        else if (Identity.Version is not null)
            throw new InvalidOperationException($"Projector '{Name}' requires a store that supports version activation.");
    }

    internal void BindWorkload(WorkloadIdentity identity, string? componentName)
    {
        if (!WorkloadComponentBinding.TryBind(ref _boundIdentity, identity, componentName, "Projector", GetType()))
            return;

        if (componentName is not null && componentName != Name)
            throw new InvalidOperationException($"Projector '{Name}' cannot run under workload '{componentName}'.");

        if (identity.Tenant is { } tenant)
        {
            if (!Identity.Pattern.IsTenantTemplate)
                throw new InvalidOperationException("Only an unbound tenant stream template can be bound to a workload tenant.");

            Identity = Identity.BindTenant(tenant);
        }
    }

    /// <summary>Applies the current unit of work in source order.</summary>
    /// <param name="records">The events in this unit of work, in source order.</param>
    /// <param name="context">The projector context for the current batch.</param>
    /// <param name="ct">A token that can cancel the operation.</param>
    /// <returns>A task that completes once every event has been projected.</returns>
    internal abstract ValueTask<Result> ProjectAsync(
        IReadOnlyList<DomainEventRecord> records,
        ProjectionWriteBatch context,
        CancellationToken ct
    );
}
