namespace Cntryl.Portia;

/// <summary>Identifies a reactor independently of its checkpoint store.</summary>
public interface IReactor;

/// <summary>Connects generated event dispatch to an application reactor.</summary>
/// <typeparam name="T">The application reactor type.</typeparam>
public static class ReactorDispatch<T> where T : class, IReactor
{
    sealed record Dispatch(
        Func<T, IReadOnlyList<IReactorContext>, CancellationToken, ValueTask<Result>> Invoke,
        bool Batch,
        IReadOnlyList<string> Subscriptions,
        IReadOnlyList<Type> EventTypes);

    static Dispatch? Registered;

    static Dispatch Required => Volatile.Read(ref Registered) ?? throw new InvalidOperationException(
        $"Missing generated dispatch for {typeof(T)}. Implement a typed reactor handler and reference the Portia generator.");

    internal static IReadOnlyList<string> Subscriptions => Required.Subscriptions;

    /// <summary>Installs the dispatch emitted by the Portia generator.</summary>
    /// <param name="dispatch">Reacts to one ordered unit of events.</param>
    /// <param name="batch">
    ///     Whether the reactor accepts bounded batches. When false, progress is saved after each event.
    /// </param>
    /// <param name="subscriptions">The event types selected by the dispatch.</param>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1000", Justification = "The generated dispatch is stored per closed reactor type.")]
    public static void Register(
        Func<T, IReadOnlyList<IReactorContext>, CancellationToken, ValueTask<Result>> dispatch,
        bool batch,
        params string[] subscriptions
    )
    {
        ArgumentNullException.ThrowIfNull(dispatch);
        Install(new Dispatch(dispatch, batch, Array.AsReadOnly(subscriptions), []));
    }

    /// <summary>Installs generated reaction dispatch and its exact handler input types.</summary>
    /// <param name="dispatch">Applies one ordered unit of events to the reactor.</param>
    /// <param name="batch">Whether the reactor accepts bounded batches.</param>
    /// <param name="subscriptions">Generated handler types and their descriptions.</param>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1000", Justification = "The generated dispatch is stored per closed reactor type.")]
    public static void RegisterGenerated(
        Func<T, IReadOnlyList<IReactorContext>, CancellationToken, ValueTask<Result>> dispatch,
        bool batch,
        params (Type EventType, string Description)[] subscriptions
    )
    {
        ArgumentNullException.ThrowIfNull(dispatch);
        Install(new Dispatch(dispatch, batch,
            Array.AsReadOnly(subscriptions.Select(subscription => subscription.Description).ToArray()),
            Array.AsReadOnly(subscriptions.Select(subscription => subscription.EventType).ToArray())));
    }

    static void Install(Dispatch registration)
    {
        if (Interlocked.CompareExchange(ref Registered, registration, null) is not null)
            throw new InvalidOperationException($"Dispatch already registered for {typeof(T)}.");
    }

    internal static Reactor Create(T handler, IProjectionCheckpointStore store, string name, EventStreamPattern source)
    {
        var dispatch = Required;
        return new DispatchedReactor<T>(handler, dispatch.Invoke, dispatch.Batch, store, source, name) { EventTypes = dispatch.EventTypes };
    }
}

/// <summary>Runs one application reactor's generated dispatch as Portia's reactor.</summary>
sealed class DispatchedReactor<T> : Reactor where T : class, IReactor
{
    readonly T _target;
    readonly Func<T, IReadOnlyList<IReactorContext>, CancellationToken, ValueTask<Result>> _dispatch;

    internal DispatchedReactor(
        T target,
        Func<T, IReadOnlyList<IReactorContext>, CancellationToken, ValueTask<Result>> dispatch,
        bool batch,
        IProjectionCheckpointStore checkpoints,
        EventStreamPattern pattern,
        string name
    )
        : base(checkpoints, pattern, name)
    {
        _target = target;
        _dispatch = dispatch;
        IsBatch = batch;
        ApplicationType = typeof(T);
    }

    internal override bool IsBatch { get; }

    internal override ValueTask<Result> ReactAsync(IReadOnlyList<IReactorContext> contexts, CancellationToken ct)
        => _dispatch(_target, contexts, ct);
}
