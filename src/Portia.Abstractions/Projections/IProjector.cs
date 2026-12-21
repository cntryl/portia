namespace Cntryl.Portia;

/// <summary>Identifies a projector independently of its persistence binding.</summary>
public interface IProjector;

/// <summary>Connects generated typed dispatch to an application projector.</summary>
/// <typeparam name="T">The application projector type.</typeparam>
public static class ProjectorDispatch<T> where T : class, IProjector
{
    sealed record Dispatch(
        Func<T, IReadOnlyList<DomainEventRecord>, IProjectorContext, CancellationToken, ValueTask<Result>> Invoke,
        IReadOnlyList<string> Subscriptions,
        IReadOnlyList<Type> EventTypes);

    static Dispatch? Registered;

    static Dispatch Required => Volatile.Read(ref Registered) ?? throw new InvalidOperationException(
        $"Missing generated dispatch for {typeof(T)}. Implement a typed projector handler and reference the Portia generator.");

    internal static IReadOnlyList<string> Subscriptions => Required.Subscriptions;

    /// <summary>Installs the dispatch emitted by the Portia generator.</summary>
    /// <param name="dispatch">Applies one ordered unit of events to the projector.</param>
    /// <param name="subscriptions">The event types selected by the dispatch.</param>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1000", Justification = "The generated dispatch is stored per closed projector type.")]
    public static void Register(
        Func<T, IReadOnlyList<DomainEventRecord>, IProjectorContext, CancellationToken, ValueTask<Result>> dispatch,
        params string[] subscriptions
    ) => Install(new Dispatch(dispatch, Array.AsReadOnly(subscriptions), []));

    /// <summary>Installs generated dispatch and its event selection.</summary>
    /// <param name="dispatch">Applies an ordered batch.</param>
    /// <param name="subscriptions">The event types selected by the dispatch.</param>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1000", Justification = "The generated dispatch is stored per closed projector type.")]
    public static void RegisterGenerated(
        Func<T, IReadOnlyList<DomainEventRecord>, IProjectorContext, CancellationToken, ValueTask<Result>> dispatch,
        params (Type EventType, string Description)[] subscriptions
    ) => Install(new Dispatch(dispatch,
        Array.AsReadOnly(subscriptions.Select(static item => item.Description).ToArray()),
        Array.AsReadOnly(subscriptions.Select(static item => item.EventType).ToArray())));

    static void Install(Dispatch registration)
    {
        ArgumentNullException.ThrowIfNull(registration.Invoke, "dispatch");

        if (Interlocked.CompareExchange(ref Registered, registration, null) is not null)
            throw new InvalidOperationException($"Dispatch already registered for {typeof(T)}.");
    }

    internal static Projector Create(T projector, IProjectionStore store, CheckpointIdentity identity)
    {
        var dispatch = Required;
        return new DispatchedProjector<T>(projector, dispatch.Invoke, store, identity) { EventTypes = dispatch.EventTypes };
    }
}

/// <summary>Runs one application projector's generated dispatch as Portia's projector.</summary>
sealed class DispatchedProjector<T> : Projector where T : class, IProjector
{
    readonly T _target;
    readonly Func<T, IReadOnlyList<DomainEventRecord>, IProjectorContext, CancellationToken, ValueTask<Result>> _dispatch;

    internal DispatchedProjector(
        T target,
        Func<T, IReadOnlyList<DomainEventRecord>, IProjectorContext, CancellationToken, ValueTask<Result>> dispatch,
        IProjectionStore store,
        CheckpointIdentity identity
    )
        : base(store, identity)
    {
        _target = target;
        _dispatch = dispatch;
        ApplicationType = typeof(T);
    }

    internal override ValueTask<Result> ProjectAsync(
        IReadOnlyList<DomainEventRecord> records,
        IProjectorContext context,
        CancellationToken ct
    )
        => _dispatch(_target, records, context, ct);
}
