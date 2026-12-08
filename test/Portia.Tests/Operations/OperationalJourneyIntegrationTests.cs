using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using AccountProjector = Cntryl.Portia.CassieAccountFixtures.AccountProjector;
using AccountRepository = Cntryl.Portia.CassieAccountFixtures.AccountRepository;
using Database = Cntryl.Portia.CassieAccountFixtures.Database;

namespace Cntryl.Portia;

/// <summary>Qualifies the operator journey through real Fitz effects, worker ownership, and Cassie projection.</summary>
[Collection(FitzBrokerCollectionDefinition.Name)]
[Trait("Category", "CassieIntegration")]
public sealed partial class OperationalJourneyIntegrationTests(FitzBrokerFixture broker)
{
    /// <summary>A blocked reactor survives worker restart, recovers exactly once, and its committed effects project.</summary>
    [Fact]
    public async Task ShouldDiagnoseApproveRetryAndVerifyGivenRealProcessing()
    {
        // Arrange
        await using var client = await broker.CreateClientAsync();
        var events = new FitzEventStore(client.Stream, TestJson.DomainSerializer(new DomainEventTypeCatalog()
            .Register<ValueChanged>(1, "test.value.changed")));
        var realm = "operations-" + Uuid.CreateVersion4();
        var control = new JourneyControl(EventStreamPattern.ForPattern(realm, "source"));
        var target = new OperationalTarget("journey", control.Pattern.ToString(), OperationalScope.Global);
        var route = $"kv://{realm}/portia/checkpoints";
        var aggregate = Uuid.CreateVersion4();
        DomainEvent[] source = [new ValueChanged(100), new ValueChanged(200)];

        for (var i = 0; i < source.Length; i++)
        {
            source[i].AttachMetadata(new DomainEventMetadata(Uuid.CreateVersion4(), aggregate, (ulong)i + 1,
                DateTimeOffset.UtcNow));
        }

        await events.AppendAsync(new EventStreamAddress(realm, "source", aggregate.ToString()), 0, source, TestContext.Current.CancellationToken);

        // Act
        Guid previousOwner;

        // Assert
        await using (var provider = Services(client, events, control, route).BuildServiceProvider())
        {
            var worker = provider.GetServices<IHostedService>().OfType<PortiaWorkloadService>().Single();
            await provider.GetRequiredService<PortiaDependencyStartup>().RunOrJoinAsync(TestContext.Current.CancellationToken);
            await worker.StartAsync(TestContext.Current.CancellationToken);

            try
            {
                var journal = provider.GetRequiredService<IOperationalStore>();
                await WaitAsync(async () => (await journal.ReadAsync(target))?.Block is not null);
                await control.IndependentProgress.Task.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
                Assert.False(worker.ExecuteTask!.IsCompleted);
                var issue = Assert.Single(await provider.GetRequiredService<IPortiaOperations>()
                    .ListIssuesAsync(TestOperationalAuthorizer.AdministratorActor(), OperationalScope.Global, TestContext.Current.CancellationToken));
                previousOwner = issue.OwnerSession;
                Assert.Null(control.LastException);
                Assert.Equal(2, Assert.Single(issue.Attempts).Sources.Count);
                Assert.Equal(2, control.Invocations);
                Assert.Single(await ReadEffectsAsync(events, realm));
            }
            finally
            {
                await worker.StopAsync(TestContext.Current.CancellationToken);
                worker.Dispose();
            }
        }

        await using (var provider = Services(client, events, control, route).BuildServiceProvider())
        {
            var worker = provider.GetServices<IHostedService>().OfType<PortiaWorkloadService>().Single();
            await provider.GetRequiredService<PortiaDependencyStartup>().RunOrJoinAsync(TestContext.Current.CancellationToken);
            await worker.StartAsync(TestContext.Current.CancellationToken);

            try
            {
                var operations = provider.GetRequiredService<IPortiaOperations>();
                await WaitAsync(async () =>
                    await operations.InspectProcessorAsync(TestOperationalAuthorizer.AdministratorActor(), target)
                        is { Block: not null } state && state.OwnerSession != previousOwner);
                Assert.Equal(2, control.Invocations);
                var agent = TestOperationalAuthorizer.AdministratorActor();
                var plan = await operations.PreviewRepairAsync(agent, target, TestContext.Current.CancellationToken);
                _ = await operations.ApproveRepairAsync(TestOperationalAuthorizer.AdministratorActor(true), target,
                    plan.Id, TestContext.Current.CancellationToken);
                control.Fail = false;
                _ = await operations.ExecuteRepairAsync(agent, target, plan.Id, TestContext.Current.CancellationToken);
                await WaitAsync(async () =>
                    (await operations.VerifyRepairAsync(agent, target, plan.Id)).Status == "committed");
                var verification = await operations.VerifyRepairAsync(agent, target, plan.Id, TestContext.Current.CancellationToken);
                var checkpoint = await provider.GetRequiredService<IProjectionCheckpointStore>()
                    .LoadAsync(target.Identity, TestContext.Current.CancellationToken);
                Assert.Equal(checkpoint.Cursor.Value, verification.Checkpoint);
                Assert.NotEqual(ProjectionCheckpoint.Start, checkpoint);
                Assert.Equal(4, control.Invocations);
                Assert.Equal(2, (await ReadEffectsAsync(events, realm)).Count);
                Assert.Null((await operations.InspectProcessorAsync(agent, target, TestContext.Current.CancellationToken))!.Block);
            }
            finally
            {
                await worker.StopAsync(TestContext.Current.CancellationToken);
                worker.Dispose();
            }
        }

        await using var database = await Database.OpenAsync();
        var identity = new CheckpointIdentity("AccountProjector", EventStreamPattern.ForPattern(realm, "accounts"));
        await using var accounts = new AccountRepository(database);
        _ = await new ProjectorRunner(events).RunAsync(ProjectorDispatch<AccountProjector>.Create(
                new AccountProjector(accounts), accounts, identity.ComponentName, identity.Pattern),
            await accounts.LoadCheckpointAsync(identity, TestContext.Current.CancellationToken), ct: TestContext.Current.CancellationToken);
        var committedEffects = await ReadEffectsAsync(events, realm);

        foreach (var effect in committedEffects)
        {
            var model = await accounts.GetAsync(identity, effect.Event.Metadata.AggregateId.ToString(), TestContext.Current.CancellationToken);
            Assert.Equal(((ValueChanged)effect.Event).Value, model!.BalanceCents);
        }
    }

    static ServiceCollection Services(FitzClient client, IEventStore events, JourneyControl control, string route)
    {
        var services = new ServiceCollection();
        services.AddSingleton(events);
        services.AddSingleton(control);
        services.AddSingleton<IOperationalAuthorizer, TestOperationalAuthorizer>();
        services.AddSingleton<IConfiguration>(TestOperationalAuthorizer.Configuration());
        services.AddPortia().AddFitz(client, fitz => fitz.DisableRequestWorkers()
                .UseFleet(new FleetRunOptions
                { MembershipSelector = $"lease://{control.Pattern.Realm}/portia-members/*" }).UseOperations(route))
            .AddReactor<JourneyReactor>("journey", control.Pattern,
                options => options.PollInterval = TimeSpan.FromMilliseconds(10))
            .AddReactor<IndependentReactor>("independent", control.Pattern,
                options => options.PollInterval = TimeSpan.FromMilliseconds(10))
            .AddWorkers();
        return services;
    }

    static async Task<List<DomainEventRecord>> ReadEffectsAsync(FitzEventStore events, string realm)
    {
        var results = new List<DomainEventRecord>();

        await foreach (var record in events.ReadAsync(EventStreamPattern.ForPattern(realm, "accounts"),
                           EventCursor.Start, default))
        {
            results.Add(record);
        }

        return results;
    }

    static async Task WaitAsync(Func<Task<bool>> ready)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        while (!await ready())
            await Task.Delay(10, timeout.Token);
    }

    internal sealed class JourneyControl(EventStreamPattern pattern)
    {
        internal EventStreamPattern Pattern { get; } = pattern;
        internal volatile bool Fail = true;
        internal int Invocations;
        internal Exception? LastException;

        internal TaskCompletionSource IndependentProgress { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    // A batch reactor: one durable attempt covers every event in the committed batch.
    internal sealed class JourneyReactor(IEventStore events, JourneyControl control) : IBatchReactorHandler<ValueChanged>
    {
        public async ValueTask<Result> HandleAsync(IReadOnlyList<IReactorContext<ValueChanged>> contexts, CancellationToken ct)
        {
            foreach (var context in contexts)
            {
                var result = await ReactAsync(context, ct);

                if (!result.IsSuccess)
                    return result;
            }

            return Result.Success;
        }

        async ValueTask<Result> ReactAsync(IReactorContext<ValueChanged> context, CancellationToken ct)
        {
            Interlocked.Increment(ref control.Invocations);

            if (context.Trigger.Value == 200 && control.Fail)
                return Result.Failure(RequestError.Validation("injected participant outage"));

            try
            {
                var effect = context.CreateEffectId("account");
                var stream = new EventStreamAddress(context.Source.Stream.Realm, "accounts", effect.ToString());

                await foreach (var existing in events.ReadAsync(stream, 0, ct))
                {
                    Assert.Equal(context.Trigger.Value, Assert.IsType<ValueChanged>(existing.Event).Value);
                    return Result.Success;
                }


                var change = new ValueChanged(context.Trigger.Value);
                change.AttachMetadata(new DomainEventMetadata(effect, effect, 1, context.StartedAt,
                        context.CorrelationId, context.CauseId)
                { ExecutionId = context.ExecutionId, Actor = ActorAttribution.FromPrincipal(context.Actor) });
                await events.AppendAsync(stream, 0, [change], ct);
                return Result.Success;
            }
            catch (Exception ex)
            {
                control.LastException = ex;
                throw;
            }
        }
    }

    internal sealed class IndependentReactor(JourneyControl control) : IReactorHandler<ValueChanged>
    {
        public ValueTask<Result> HandleAsync(IReactorContext<ValueChanged> context, CancellationToken ct)
        {
            if (context.Trigger.Value == 200)
                control.IndependentProgress.TrySetResult();

            return ValueTask.FromResult(Result.Success);
        }
    }
}
