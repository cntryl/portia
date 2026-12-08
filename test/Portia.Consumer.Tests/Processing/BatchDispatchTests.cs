namespace Cntryl.Portia.Consumer;

public sealed class BatchDispatchTests
{
    [Fact]
    public async Task ShouldPreserveOrderAndCausalContextsGivenGeneratedBatchesWithDerivedHandlers()
    {
        // Arrange
        const string source = """
                              using System;
                              using System.Collections.Generic;
                              using System.Linq;
                              using System.Threading;
                              using System.Threading.Tasks;
                              using Cntryl.Portia;
                              using Cntryl.Portia.Testing;
                              using Microsoft.Extensions.DependencyInjection;
                              public record Root(int Amount) : DomainEvent;
                              public sealed record Child(int Amount) : Root(Amount);
                              public sealed class Repository : IProjectionStore, IProjectionCheckpointStore, IConditionalProjectionCheckpointStore
                              {
                                  private readonly InMemoryProjectionCheckpointStore checkpoints = new();
                                  public List<string> Calls = new();
                                  public List<IReactorContext> Reactions = new();
                                  public List<IProjectorContext<Root>> Projections = new();
                                  public DomainEvent[] Events = Array.Empty<DomainEvent>();
                                  public CancellationToken Token;
                                  public ValueTask<ProjectionCheckpoint> LoadCheckpointAsync(CheckpointIdentity id, CancellationToken ct = default) => ValueTask.FromResult(ProjectionCheckpoint.Start);
                                  public ValueTask<ProjectionCheckpoint> LoadAsync(CheckpointIdentity id, CancellationToken ct = default) => checkpoints.LoadAsync(id, ct);
                                  public ValueTask SaveAsync(CheckpointIdentity id, ProjectionCheckpoint checkpoint, CancellationToken ct = default) => checkpoints.SaveAsync(id, checkpoint, ct);
                                  public ValueTask SaveAsync(CheckpointIdentity id, ProjectionCheckpoint expected, ProjectionCheckpoint checkpoint, CancellationToken ct = default) => ((IConditionalProjectionCheckpointStore)checkpoints).SaveAsync(id, expected, checkpoint, ct);
                                  public ValueTask<IProjectionBatch> BeginAsync(ProjectionBatchContext context, CancellationToken ct = default) => ValueTask.FromResult<IProjectionBatch>(new Batch());
                                  public sealed class Batch : IProjectionBatch
                                  {
                                      public ValueTask CommitAsync(ProjectionCheckpoint checkpoint, CancellationToken ct = default) => ValueTask.CompletedTask;
                                      public ValueTask DisposeAsync() => ValueTask.CompletedTask;
                                  }
                              }
                              public sealed class Projector(Repository repository)
                                  : IBatchProjectorHandler<Root>, IBatchProjectorHandler<Child>
                              {
                                  public ValueTask<Result> HandleAsync(IReadOnlyList<IProjectorContext<Root>> contexts, CancellationToken ct)
                                  {
                                      if (contexts.Any(c => !c.IsRebuild) || ct != repository.Token
                                          || contexts.Any(c => !ReferenceEquals(c.Trigger, c.Source.Event)
                                              || !ReferenceEquals(repository.Events[(int)c.Source.ResourceOffset], c.Trigger)
                                              || c.Source.Stream.Realm != "batch"
                                              || c.Source.NextCursor == EventCursor.Start))
                                          throw new Exception("Lost projector event, context, or cancellation token");
                                      repository.Projections.AddRange(contexts);
                                      repository.Calls.Add("root:" + string.Join(",", contexts.Select(c => c.Trigger.Amount)));
                                      return ValueTask.FromResult(Result.Success);
                                  }
                                  public ValueTask<Result> HandleAsync(IReadOnlyList<IProjectorContext<Child>> contexts, CancellationToken ct)
                                  {
                                      if (ct != repository.Token || contexts.Any(c => !ReferenceEquals(c.Trigger, c.Source.Event)
                                              || !ReferenceEquals(repository.Events[(int)c.Source.ResourceOffset], c.Trigger)
                                              || c.Source.Stream.Realm != "batch"
                                              || c.Source.NextCursor == EventCursor.Start))
                                          throw new Exception("Lost projector event or cancellation token");
                                      repository.Projections.AddRange(contexts);
                                      repository.Calls.Add("child:" + string.Join(",", contexts.Select(c => c.Trigger.Amount)));
                                      return ValueTask.FromResult(Result.Success);
                                  }
                              }
                              public sealed class Reaction(Repository repository)
                                  : IBatchReactorHandler<Root>, IReactorHandler<Child>
                              {
                                  public ValueTask<Result> HandleAsync(IReadOnlyList<IReactorContext<Root>> contexts, CancellationToken ct)
                                  {
                                      if (ct != repository.Token || contexts.Any(c => !ReferenceEquals(c.Trigger, c.Source.Event)))
                                          throw new Exception("Lost reactor source or cancellation token");
                                      repository.Reactions.AddRange(contexts);
                                      repository.Calls.Add("root:" + string.Join(",", contexts.Select(c => c.Trigger.Amount)));
                                      return ValueTask.FromResult(Result.Success);
                                  }
                                  public ValueTask<Result> HandleAsync(IReactorContext<Child> context, CancellationToken ct)
                                  {
                                      if (ct != repository.Token || !ReferenceEquals(context.Trigger, context.Source.Event))
                                          throw new Exception("Lost reactor source or cancellation token");
                                      repository.Reactions.Add(context);
                                      repository.Calls.Add("child:" + context.Trigger.Amount);
                                      return ValueTask.FromResult(Result.Success);
                                  }
                              }
                              public static class Scenario
                              {
                                  public static async Task<bool> Run()
                                  {
                                      var store = new InMemoryEventStore();
                                      var id = Uuid.CreateVersion4();
                                      DomainEvent[] events = [new Root(1), new Root(2), new Child(3), new Root(4)];
                                      for (var i = 0; i < events.Length; i++) DomainEventSeed.Attach(events[i], id, (ulong)i + 1);
                                      await store.AppendAsync(new EventStreamAddress("batch", "events", id.ToString()), 0, events);
                                      using var cancellation = new CancellationTokenSource();
                                      var repository = new Repository { Events = events, Token = cancellation.Token };
                                      var services = new ServiceCollection();
                                      services.AddSingleton(repository);
                                      services.AddPortia()
                                          .AddProjectionStore<IProjectionStore, Repository>("Projector")
                                          .AddProjector<Projector>("Projector", EventStreamPattern.ForPattern("batch"))
                                          .AddReactor<Reaction>("Reaction", EventStreamPattern.ForPattern("batch"))
                                          .AddFitz(new Cntryl.Fitz.ClientConfig(new Uri("ws://127.0.0.1:1/ws")), fitz => fitz.UseOperations("kv://test/state/progress"));
                                      services.AddSingleton<IProjectionCheckpointStore>(repository);
                                      using var provider = services.BuildServiceProvider();
                                      using var scope = provider.CreateScope();
                                      var topology = provider.GetRequiredService<IApplicationTopology>().Describe().Processors;
                                      if (!topology.Single(p => p.Component == "Projector").Subscriptions.SequenceEqual(new[] { "Child [batch]", "Root [batch]" })
                                          || !topology.Single(p => p.Component == "Reaction").Subscriptions.SequenceEqual(new[] { "Child [single]", "Root [batch]" })) return false;
                                      var projector = provider.GetRequiredService<ProjectorRegistration>().Resolve(scope.ServiceProvider);
                                      await new ProjectorRunner(store).RunAsync(projector, ProjectionCheckpoint.Start, new ProjectionRunOptions { RebuildId = "new" }, cancellation.Token);
                                      var reactor = provider.GetRequiredService<ReactorRegistration>().Resolve(scope.ServiceProvider);
                                      await new ReactorRunner(store).RunAsync(reactor, ProjectionCheckpoint.Start, ct: cancellation.Token);
                                      return string.Join("|", repository.Calls) == "root:1,2|child:3|root:4|root:1,2|child:3|root:4"
                                          && repository.Projections.Count == 4
                                          && repository.Projections.Distinct().Count() == 4
                                          && repository.Projections.All(c => ReferenceEquals(c.Batch, repository.Projections[0].Batch))
                                          && repository.Projections.All(c => ReferenceEquals(c.Identity, c.Batch.Identity))
                                          && repository.Reactions.Select(c => c.CauseId).SequenceEqual(events.Select(e => e.Metadata.EventId))
                                          && repository.Reactions.Select(c => c.CreateEffectId("receipt")).Distinct().Count() == 4
                                          && repository.Reactions.Select(c => c.ExecutionId).Distinct().Count() == 4
                                          && repository.Reactions.All(c => RequestActor.IsSystem(c.Actor));
                                  }
                              }
                              """;

        var assembly = GeneratorCompilation.Compile(source, new ProjectorReactorEventDispatcherGenerator());

        // Act
        var passed = await assembly.GetType("Scenario")!.GetMethod("Run")!.CreateDelegate<Func<Task<bool>>>()();

        // Assert
        Assert.True(passed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ShouldRequireExplicitBatchBaseGivenBatchHandler(bool reactor)
    {
        // Arrange
        var source = reactor
            ? "public partial class Bad(IProjectionCheckpointStore store) : Reactor(store, EventStreamPattern.ForPattern(\"test\")), IBatchReactorHandler<Ev> { public ValueTask<Result> HandleAsync(IReadOnlyList<IReactorContext<Ev>> contexts, CancellationToken ct) => ValueTask.FromResult(Result.Success); }"
            : "public partial class Bad(IProjectionStore store) : Projector(store, EventStreamPattern.ForPattern(\"test\")), IBatchProjectorHandler<Ev> { public ValueTask<Result> HandleAsync(IReadOnlyList<IProjectorContext<Ev>> contexts, CancellationToken ct) => ValueTask.FromResult(Result.Success); }";

        // Act
        var diagnostics = GeneratorCompilation.Diagnostics(
            "using System.Collections.Generic; using System.Threading; using System.Threading.Tasks; using Cntryl.Portia; public sealed record Ev : DomainEvent; " +
            source,
            new ProjectorReactorEventDispatcherGenerator());

        // Assert
        Assert.Contains(diagnostics, diagnostic => diagnostic.Id == "PORTIA017");
    }
}
