using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Cntryl.Portia.Consumer;

[Trait("Category", "BrokerIntegration")]
public sealed class ApplicationFleetTests
{
    [Fact]
    public async Task ShouldHandOffLeasedComponentWithoutConcurrentExecutionGivenWorkerReplicas()
    {
        // Arrange
        await using var firstClient = await ConsumerBroker.ConnectAsync();
        await using var secondClient = await ConsumerBroker.ConnectAsync();
        var store = new InMemoryEventStore();
        var id = Uuid.CreateVersion4();
        await store.AppendAsync(new EventStreamAddress("application-fleet", "events", id.ToString()), 0,
            [DomainEventSeed.Attach(new Deposited(1), id, 1)], TestContext.Current.CancellationToken);
        var probe = new Probe();
        var realm = "app-" + id;
        using var first = Build(firstClient, "a", realm, store, probe);
        using var second = Build(secondClient, "b", realm, store, probe);

        // Act
        await first.StartAsync(TestContext.Current.CancellationToken);

        // Assert
        try
        {
            await Until(() => probe.Owner == "a");
            await second.StartAsync(TestContext.Current.CancellationToken);

            try
            {
                await first.StopAsync(TestContext.Current.CancellationToken);
                await Until(() => probe.Owner == "b");
                Assert.Equal(1, probe.MaximumActive);
            }
            finally
            {
                await second.StopAsync(TestContext.Current.CancellationToken);
            }
        }
        finally
        {
            await first.StopAsync(TestContext.Current.CancellationToken);
        }

        Assert.Equal(0, probe.Active);
        Assert.Equal(probe.Created, probe.Disposed);
    }

    static IHost Build(FitzClient client, string worker, string realm, InMemoryEventStore store, Probe probe)
    {
        var builder = Host.CreateApplicationBuilder();
        _ = builder.Services.AddSingleton<IDomainEventReader>(store);
        _ = builder.Services.AddSingleton<IProjectionCheckpointStore, InMemoryProjectionCheckpointStore>();
        _ = builder.Services.AddScoped(provider => new ProbeReactor(worker, probe));
        _ = builder.Services.AddPortia()
            .AddReactor<ProbeReactor>("ProbeReactor", ProbeReactor.Source,
                o => o.PollInterval = TimeSpan.FromMilliseconds(10))
            .AddFitz(client, fitz => _ = fitz.UseFleet(new FleetRunOptions
            {
                MembershipSelector = $"lease://{realm}/members/*",
                WorkerId = worker,
                LeaseTtl = TimeSpan.FromSeconds(2),
                ReconciliationInterval = TimeSpan.FromMilliseconds(50)
            }))
            .AddWorkers();
        return builder.Build();
    }

    static async Task Until(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        while (!condition())
            await Task.Delay(10, timeout.Token);
    }
}
