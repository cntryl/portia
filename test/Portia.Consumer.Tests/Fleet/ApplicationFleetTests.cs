using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;

namespace Cntryl.Portia.Consumer;

[Trait("Category", "BrokerIntegration")]
public sealed class ApplicationFleetTests
{
    [Fact]
    public async Task ShouldReportLocalReadinessAndHandOffGivenWorkerReplicas()
    {
        // Arrange
        await using var firstClient = await ConsumerBroker.ConnectAsync();
        await using var secondClient = await ConsumerBroker.ConnectAsync();
        await using var observer = await ConsumerBroker.ConnectAsync();
        var store = new InMemoryEventStore();
        var id = Uuid.CreateVersion4();
        await store.AppendAsync(new EventStreamAddress("application-fleet", "events", id.ToString()), 0,
            [DomainEventSeed.Attach(new Deposited(1), id, 1)], TestContext.Current.CancellationToken);
        var probe = new Probe();
        var realm = "app-" + id;
        using var first = Build(firstClient, "a", realm, store, probe);
        using var second = Build(secondClient, "b", realm, store, probe);
        var ct = TestContext.Current.CancellationToken;
        var firstProbes = first.Services.GetRequiredService<PortiaProbes>();
        var secondProbes = second.Services.GetRequiredService<PortiaProbes>();

        // Act
        var starting = await firstProbes.CheckAsync(PortiaProbeKind.Readiness, ct);
        HealthReport awaitingPlacement;
        string? ownerBeforeGrant;
        HealthReport joining;
        HealthReport draining;
        HealthReport surviving;

        try
        {
            await using (var heldShard = await observer.Lease.AcquireAsync($"lease://{realm}/members-shards/0",
                             TimeSpan.FromSeconds(30), ct: ct))
            {
                await first.StartAsync(ct);
                awaitingPlacement = await firstProbes.CheckAsync(PortiaProbeKind.Readiness, ct);
                ownerBeforeGrant = probe.Owner;
            }

            await Until(() => probe.Owner == "a");
            await second.StartAsync(ct);

            try
            {
                joining = await secondProbes.CheckAsync(PortiaProbeKind.Readiness, ct);
                first.Services.GetRequiredService<IHostApplicationLifetime>().StopApplication();
                draining = await firstProbes.CheckAsync(PortiaProbeKind.Readiness, ct);
                await first.StopAsync(ct);
                await Until(() => probe.Owner == "b");
                surviving = await secondProbes.CheckAsync(PortiaProbeKind.Readiness, ct);
            }
            finally
            {
                await second.StopAsync(ct);
            }
        }
        finally
        {
            await first.StopAsync(ct);
        }

        // Assert
        Assert.Equal(HealthStatus.Unhealthy, starting.Status);
        Assert.Equal(HealthStatus.Healthy, awaitingPlacement.Status);
        Assert.Null(ownerBeforeGrant);
        Assert.Equal(HealthStatus.Healthy, joining.Status);
        Assert.Equal(HealthStatus.Unhealthy, draining.Status);
        Assert.Equal(HealthStatus.Healthy, surviving.Status);
        Assert.Equal(1, probe.MaximumActive);
        Assert.Equal(0, probe.Active);
        Assert.Equal(probe.Created, probe.Disposed);
    }

    static IHost Build(FitzClient client, string worker, string realm, InMemoryEventStore store, Probe probe)
    {
        var builder = Host.CreateApplicationBuilder();
        _ = builder.Services.AddPortiaProbes();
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
                ShardCount = 1,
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
