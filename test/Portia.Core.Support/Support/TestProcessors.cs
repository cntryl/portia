namespace Cntryl.Portia;

/// <summary>Builds Portia's internal projector and reactor over typed application handlers, as hosting does.</summary>
static class TestProcessors
{
    public static Projector Projector<T>(T application, IProjectionStore store, EventStreamPattern source, string name, string? generation = null)
        where T : class, IProjector
        => ProjectorDispatch<T>.Create(application, store, new CheckpointIdentity(name, source, generation));

    public static Reactor Reactor<T>(
        T application,
        IProjectionCheckpointStore checkpoints,
        EventStreamPattern source,
        string name
    )
        where T : class, IReactor
        => ReactorDispatch<T>.Create(application, checkpoints, name, source);

    /// <summary>Builds the runnable processor over a <see cref="TestProjector" />, as hosting does for the registered projector.</summary>
    public static Projector CreateTestProjector(ITestProjectionRepository target, EventStreamPattern? source = null, string? generation = null) =>
        Projector(new TestProjector(target), target, source ?? TestProjector.Source,
            TestProjector.Name, generation);

    /// <summary>Reacts to one record as a system snapshot, the way the runner delivers a single-event batch.</summary>
    public static ValueTask<Result> ReactAsync(this Reactor reactor, DomainEventRecord record, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(reactor);
        var context = ReactionExecutionContext.FromSystemSnapshot(record, new RequestActorView(RequestActor.System), TimeProvider.System,
            reactor.EffectIdentity);
        return reactor.ReactAsync([context], ct);
    }
}
