namespace Cntryl.Portia;

/// <summary>
///     Portia's own unit of reaction work: bounded events handed to application effects, with progress
///     saved after each successful pass. Effects and progress are not atomic; reactions must tolerate
///     replay.
///     <para>
///         Applications never subclass this. They implement typed <see cref="IReactorHandler{TEvent}" /> or
///         <see cref="IBatchReactorHandler{TEvent}" /> handlers on an <see cref="IReactor" />, and the
///         generated dispatch is wrapped in a <c>DispatchedReactor</c> when the host registers it.
///     </para>
/// </summary>
abstract class Reactor
{
    WorkloadIdentity? _boundIdentity;

    /// <summary>Uses constructor-injected persistence for reaction progress.</summary>
    /// <param name="checkpoints">The store that persists this reactor's progress.</param>
    /// <param name="pattern">The event streams this reactor consumes.</param>
    /// <param name="name">The stable checkpoint name.</param>
    protected Reactor(IProjectionCheckpointStore checkpoints, EventStreamPattern pattern, string name)
    {
        Checkpoints = checkpoints ?? throw new ArgumentNullException(nameof(checkpoints));
        Pattern = pattern ?? throw new ArgumentNullException(nameof(pattern));
        Name = name;
        _ = IdentityText.Require(Name, nameof(Name));
    }

    /// <summary>
    ///     Gets the stable checkpoint name. Fixed for the life of this instance once the component
    ///     starts running: hosting replaces it with the name passed to <c>AddReactor</c>. It is never
    ///     reassigned afterwards; rebinding to a second workload throws rather than silently repointing
    ///     the checkpoint this component has already been writing.
    /// </summary>
    public string Name { get; private set; }

    /// <summary>
    ///     Gets the consumed event stream pattern, narrowed to the running workload's tenant when it
    ///     has one. Like <see cref="Name" />, fixed once the component starts running.
    /// </summary>
    public EventStreamPattern Pattern { get; private set; }

    internal IProjectionCheckpointStore Checkpoints { get; }

    /// <summary>
    ///     Whether the reactor explicitly accepts bounded batches, including with the operations journal.
    /// </summary>
    internal abstract bool IsBatch { get; }

    internal bool SupportsCheckpointBatching { get; init; }

    internal IReadOnlyList<Type> EventTypes { get; init; } = [];

    internal Type ComponentType => ApplicationType ?? GetType();
    internal Type? ApplicationType { get; set; }
    internal ReactionEffectIdentity EffectIdentity => new(Name, _boundIdentity);

    /// <summary>
    ///     Applies the running workload's tenant and, when the workload is hosted, its name.
    ///     <paramref name="componentName" /> is the required <c>name</c> argument of <c>AddReactor</c>,
    ///     and null when the reactor runs outside hosting.
    /// </summary>
    internal void BindWorkload(WorkloadIdentity identity, string? componentName)
    {
        if (!WorkloadComponentBinding.TryBind(ref _boundIdentity, identity, componentName, "Reactor", GetType()))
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

    /// <summary>Handles reactions in source order, preserving each event's causal context.</summary>
    /// <param name="contexts">One context per triggering event, in source order.</param>
    /// <param name="ct">A token that can cancel the operation.</param>
    /// <returns>A task that completes once every reaction has run.</returns>
    internal abstract ValueTask<Result> ReactAsync(IReadOnlyList<IReactorContext> contexts, CancellationToken ct);
}
