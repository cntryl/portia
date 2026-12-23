using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Cntryl.Portia.Consumer;

/// <summary>A drain reports what happened to the work it stopped.</summary>
[Trait("Category", "BrokerIntegration")]
public sealed class WorkerDrainBrokerTests
{
    /// <summary>A deployment must not start a replacement beside work that never stopped.</summary>
    [Fact]
    public async Task ShouldReportStopTimeoutGivenDrainWithWorkThatIgnoresCancellation()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var client = await ConsumerBroker.ConnectAsync();
        var store = new InMemoryEventStore();
        var id = Uuid.CreateVersion4();
        await store.AppendAsync(new EventStreamAddress("application-fleet", "events", id.ToString()), 0,
            [DomainEventSeed.Attach(new Deposited(1), id, 1)], ct);
        var state = new StuckState();
        var builder = Host.CreateApplicationBuilder();
        _ = builder.Services.AddSingleton<IDomainEventReader>(store);
        _ = builder.Services.AddSingleton<IProjectionCheckpointStore, InMemoryProjectionCheckpointStore>();
        _ = builder.Services.AddSingleton(state);
        _ = builder.Services.AddPortia()
            .AddReactor<StuckReactor>("StuckReactor", EventStreamPattern.ForPattern("application-fleet", "events"),
                o => o.PollInterval = TimeSpan.FromMilliseconds(10))
            .AddFitz(client, fitz => _ = fitz.UseFleet(new FleetRunOptions
            {
                MembershipSelector = $"lease://drain-{id}/members/*",
                WorkerId = "a",
                ShardCount = 1,
                PartitionStopTimeout = TimeSpan.FromSeconds(2),
                ReconciliationInterval = TimeSpan.FromMilliseconds(50)
            }))
            .AddWorkers();
        using var host = builder.Build();
        await host.StartAsync(ct);
        await state.Started.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);

        // Act
        var error = await Record.ExceptionAsync(() =>
            host.Services.GetRequiredService<PortiaWorkerDrain>().DrainAsync(ct).WaitAsync(TimeSpan.FromSeconds(20), ct));
        var stillRunning = !state.Finished;
        state.Release.SetResult();
        _ = await Record.ExceptionAsync(() => host.StopAsync(ct));

        // Assert
        Assert.True(stillRunning);
        _ = Assert.IsType<FleetPartitionTerminationTimeoutException>(error);
    }
}
