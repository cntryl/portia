using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Cntryl.Portia.Consumer;

public sealed class TypedReactorHostingTests
{
    [Theory]
    [InlineData(false, "7dcde2ad-244f-544e-9ac8-b3cbf22ece3b")]
    [InlineData(true, "cceff9cf-09f2-5f96-9b33-0397e401a7ec")]
    public async Task ShouldRetryWithCausationAndCheckpointGivenPlainHostedReactor(bool perTenant, string expectedEffectId)
    {
        // Arrange
        const string name = "accounts.record-deposit";
        var tenant = new TenantId("plain-reactor-tenant");
        var realm = perTenant ? tenant.Value : ConsumerStreams.Realm;
        var source = perTenant ? EventStreamPattern.ForTenant("plain") : EventStreamPattern.ForPattern(realm, "plain");
        var checkpoints = new InMemoryProjectionCheckpointStore();
        var attempts = new RetryingDepositReactor.Attempts();
        var services = ConsumerHost.CreateServices();
        _ = services.AddSingleton<IProjectionCheckpointStore>(checkpoints);
        _ = services.AddSingleton(attempts);
        _ = services.AddSingleton<ITenantDirectory>(new FixedTenantDirectory(tenant));
        _ = services.AddPortia().AddReactor<RetryingDepositReactor>(name, source,
            options => options.PollInterval = TimeSpan.FromMilliseconds(10)).AddWorkers().UseSingleProcessWorkloads();
        await using var provider = ConsumerHost.Build(services);
        var store = provider.GetRequiredService<IEventStore>();
        var aggregateId = Uuid.CreateVersion4();
        var trigger = DomainEventSeed.Attach(new Deposited(7), aggregateId, 1,
            eventId: Uuid.Parse("11111111-1111-4111-8111-111111111111", CultureInfo.InvariantCulture));
        var stream = new EventStreamAddress(realm, "plain", aggregateId.ToString());
        await store.AppendAsync(stream, 0, [trigger], TestContext.Current.CancellationToken);
        var identity = new CheckpointIdentity(name, EventStreamPattern.ForPattern(realm, "plain"));
        var worker = Assert.Single(provider.GetServices<IHostedService>().OfType<BackgroundService>());
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        // Act
        await worker.StartAsync(timeout.Token);
        var first = await attempts.Observed.Reader.ReadAsync(timeout.Token);
        var retry = await attempts.Observed.Reader.ReadAsync(timeout.Token);
        var beforeCommit = await checkpoints.LoadAsync(identity, timeout.Token);
        attempts.Complete.TrySetResult();
        ProjectionCheckpoint committed;
        do
        {
            await Task.Delay(10, timeout.Token);
            committed = await checkpoints.LoadAsync(identity, timeout.Token);
        } while (committed == ProjectionCheckpoint.Start);
        await worker.StopAsync(timeout.Token);

        // Assert
        Assert.Equal(ProjectionCheckpoint.Start, beforeCommit);
        Assert.Equal(new ProjectionCheckpoint(retry.Context.Source.NextCursor), committed);
        Assert.Equal(trigger.Metadata.EventId, first.Context.CauseId);
        Assert.Equal(first.Context.CauseId, retry.Context.CauseId);
        Assert.Equal(first.Context.CorrelationId, retry.Context.CorrelationId);
        Assert.Equal(stream, retry.Context.Source.Stream);
        Assert.Equal(7, retry.Context.Trigger.Amount);
        Assert.True(RequestActor.IsSystem(retry.Context.Actor));
        Assert.NotEqual(first.Context.ExecutionId, retry.Context.ExecutionId);
        Assert.NotEqual(first.ScopeId, retry.ScopeId);
        var key = Uuid.Parse(expectedEffectId, CultureInfo.InvariantCulture);
        Assert.Equal(key, first.Context.CreateEffectId("receipt"));
        Assert.Equal(key, retry.Context.CreateEffectId("receipt"));
    }

    [Fact]
    public void ShouldRejectAChangedSourceGivenTheSamePlainReactorRegistration()
    {
        // Arrange
        var services = new ServiceCollection();
        var portia = services.AddPortia();
        _ = portia.AddReactor<RetryingDepositReactor>("record", EventStreamPattern.ForTenant("accounts"));
        _ = portia.AddReactor<RetryingDepositReactor>("record", EventStreamPattern.ForTenant("accounts"));
        _ = portia.AddFitz(new Cntryl.Fitz.ClientConfig(new Uri("ws://127.0.0.1:1/ws")),
            fitz => fitz.UseOperations("kv://test/state/progress"));
        using var provider = services.BuildServiceProvider();

        // Act
        var failure = Record.Exception(() => portia.AddReactor<RetryingDepositReactor>("record",
            EventStreamPattern.ForTenant("other")));
        var topology = provider.GetRequiredService<IApplicationTopology>().Describe();

        // Assert
        Assert.Contains("record", Assert.IsType<InvalidOperationException>(failure).Message, StringComparison.Ordinal);
        var processor = Assert.Single(topology.Processors);
        Assert.Equal("record", processor.Name);
        Assert.Equal(typeof(RetryingDepositReactor).FullName, processor.Component);
        Assert.Contains(typeof(Deposited).FullName!, Assert.Single(processor.Subscriptions), StringComparison.Ordinal);
    }
}
