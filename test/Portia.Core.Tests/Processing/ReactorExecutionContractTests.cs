using Microsoft.Extensions.DependencyInjection;

namespace Cntryl.Portia;

public sealed class ReactorExecutionContractTests
{
    [Fact]
    public async Task ShouldSaveAsSystemWithTriggeringEventCauseGivenGeneratedReaction()
    {
        // Arrange
        var store = new InMemoryEventStore();
        var id = Uuid.CreateVersion4();
        var correlation = Uuid.CreateVersion4();
        var trigger = new Deposited(10);
        trigger.AttachMetadata(new DomainEventMetadata(Uuid.CreateVersion4(), id, 1, DateTimeOffset.UtcNow, correlation)
        {
            Actor = new ActorAttribution("alice", "users"),
            ExecutionId = Uuid.CreateVersion4()
        });
        await store.AppendAsync(new EventStreamAddress("reaction", "inputs", id.ToString()), 0, [trigger],
            TestContext.Current.CancellationToken);
        var services = new ServiceCollection();
        _ = services.AddSingleton<IEventStore>(store);
        _ = services.AddPortia();
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var account = new Account(Uuid.CreateVersion4());
        var reactor = TestProcessors.Reactor(
            new Reaction(scope.ServiceProvider.GetRequiredService<IAggregateWriter>(), account),
            new InMemoryProjectionCheckpointStore(),
            EventStreamPattern.ForPattern("reaction", "inputs", id.ToString()), "reaction");

        // Act
        _ = await new ReactorRunner(store).RunAsync(reactor, ProjectionCheckpoint.Start,
            ct: TestContext.Current.CancellationToken);

        // Assert
        var outputs = new List<DomainEventRecord>();

        await foreach (var output in store.ReadAsync(account.Stream, 0, TestContext.Current.CancellationToken))
            outputs.Add(output);

        Assert.NotEmpty(outputs);
        Assert.All(outputs, output =>
        {
            Assert.Equal(trigger.Metadata.EventId, output.Event.Metadata.CausationId);
            Assert.Equal(correlation, output.Event.Metadata.CorrelationId);
            Assert.Equal("portia:system", output.Event.Metadata.Actor?.Subject);
        });
    }

    internal sealed class Reaction(IAggregateWriter repository, Account account) : IReactorHandler<Deposited>
    {
        public async ValueTask<Result> HandleAsync(IReactorContext<Deposited> context, CancellationToken ct)
        {
            if (!RequestActor.IsSystem(context.Actor) || context.Source.Stream.Area != "inputs")
                throw new InvalidOperationException("Reaction context lost system authority or source");

            account.Deposit(context.Trigger.Amount);
            await repository.SaveAsync(account, context, ct);
            return Result.Success;
        }
    }
}
