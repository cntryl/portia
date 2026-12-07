namespace Cntryl.Portia;

/// <summary>Identifies a reactor independently of its checkpoint store.</summary>
public interface IReactor;

/// <summary>Connects generated event dispatch to an application reactor.</summary>
/// <typeparam name="T">The application reactor type.</typeparam>
public static class ReactorDispatch<T> where T : class, IReactor
{
    sealed record Dispatch(Func<T, IProjectionCheckpointStore, string, EventStreamPattern, Reactor> Factory,
        IReadOnlyList<string> Subscriptions);

    static Dispatch? Registered;

    static Dispatch Required => Volatile.Read(ref Registered) ?? throw new InvalidOperationException(
        typeof(Reactor).IsAssignableFrom(typeof(T))
            ? $"{typeof(T)} derives from Reactor and declares its own source. Use the WorkloadScope registration overload."
            : $"Missing generated dispatch for {typeof(T)}. Implement a typed reactor handler and reference the Portia generator.");

    internal static IReadOnlyList<string> Subscriptions => Required.Subscriptions;

    /// <summary>Installs the factory emitted by the Portia generator.</summary>
    /// <param name="factory">Constructs the scoped dispatch adapter.</param>
    /// <param name="subscriptions">The event types selected by the adapter.</param>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1000", Justification = "The generated factory is stored per closed reactor type.")]
    public static void Register(Func<T, IProjectionCheckpointStore, string, EventStreamPattern, Reactor> factory, params string[] subscriptions)
    {
        ArgumentNullException.ThrowIfNull(factory);
        var dispatch = new Dispatch(factory, Array.AsReadOnly(subscriptions));

        if (Interlocked.CompareExchange(ref Registered, dispatch, null) is not null)
            throw new InvalidOperationException($"Dispatch already registered for {typeof(T)}.");
    }

    internal static Reactor Create(T handler, IProjectionCheckpointStore store, string name, EventStreamPattern source)
    {
        var reactor = Required.Factory(handler, store, name, source);
        reactor.ApplicationType = typeof(T);
        return reactor;
    }
}
