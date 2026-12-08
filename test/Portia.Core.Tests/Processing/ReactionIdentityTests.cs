using System.Security.Claims;

namespace Cntryl.Portia;

public sealed class ReactionIdentityTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldNotAuthorizeWithTriggerActorGivenConfigurableSystemIdentity(bool userPrincipal)
    {
        // Arrange
        var store = new InMemoryEventStore();
        var id = Uuid.CreateVersion4();
        var source = new Deposited(1);
        source.AttachMetadata(new DomainEventMetadata(Uuid.CreateVersion4(), id, 1, DateTimeOffset.UtcNow)
        {
            Actor = new ActorAttribution("alice", "users"),
            ExecutionId = Uuid.CreateVersion4()
        });
        await store.AppendAsync(new EventStreamAddress("identity", "source", id.ToString()), 0, [source], TestContext.Current.CancellationToken);
        var actor = userPrincipal
            ? new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "alice")], "user"))
            : RequestActor.CreateSystem("billing", "services");
        var handler = new RecordingReactor();
        var reactor = TestProcessors.Reactor(handler, new InMemoryProjectionCheckpointStore(),
            EventStreamPattern.ForPattern("identity", "source"), "billing");
        var clock = new Clock();

        // Act
        var runner = new ReactorRunner(store, new PrincipalProvider(actor), clock);

        // Assert
        if (userPrincipal)
        {
            _ = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await runner.RunAsync(reactor, ProjectionCheckpoint.Start, ct: TestContext.Current.CancellationToken));
            Assert.Null(handler.Context);
            return;
        }

        _ = await runner.RunAsync(reactor, ProjectionCheckpoint.Start, ct: TestContext.Current.CancellationToken);
        var context = Assert.IsAssignableFrom<IExecutionContext>(handler.Context);
        Assert.Equal("billing", context.Actor.FindFirst(ClaimTypes.NameIdentifier)!.Value);
        Assert.Equal(source.Metadata.EventId, context.CauseId);
        Assert.Equal(source.Metadata.EventId, context.CorrelationId);
        Assert.Equal(clock.GetUtcNow(), context.StartedAt);
        Assert.NotEqual(source.Metadata.ExecutionId, context.ExecutionId);
    }

    sealed class Clock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 9, 6, 12, 0, 0, TimeSpan.Zero);
    }

    sealed class PrincipalProvider(ClaimsPrincipal actor) : IReactorPrincipalProvider
    {
        public ClaimsPrincipal GetPrincipal(string reactorName) => actor;
    }

    internal sealed class RecordingReactor : IReactorHandler<Deposited>
    {
        public IExecutionContext? Context { get; private set; }

        public ValueTask<Result> HandleAsync(IReactorContext<Deposited> context, CancellationToken ct)
        {
            Context = context;
            return ValueTask.FromResult(Result.Success);
        }
    }
}
