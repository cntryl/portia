using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Cntryl.Portia.Consumer;

public sealed partial class ComponentHostingTests
{
    /// <summary>
    ///     A notification is only a wake-up: the worker still re-reads durable state every poll
    ///     interval in case a signal was lost. That backstop must be measured by the application's
    ///     own clock, the same one every other delay in the loop already uses — otherwise a host that
    ///     controls time still waits out the interval in real seconds.
    /// </summary>
    [Fact]
    public async Task ShouldScheduleNotificationBackstopGivenInjectedClock()
    {
        // Arrange
        var backstop = TimeSpan.FromMinutes(10);
        var clock = new ManualClock();
        var changes = new Changes();
        var services = ConsumerHost.CreateServices();
        _ = services.AddSingleton<TimeProvider>(clock);
        _ = services.AddSingleton<IDomainEventNotifier>(changes);
        _ = services.AddPortia().AddTestProjector<FirstProjector>("first-projector", FirstProjector.Source,
            options => options.BackstopInterval = backstop).AddWorkers().UseSingleProcessWorkloads();
        await using var provider = ConsumerHost.Build(services);
        var effects = provider.GetRequiredService<ConsumerHost.Effects>();
        var id = Uuid.CreateVersion4();

        // Act
        await ConsumerHost.SeedAsync(provider, id);

        // Assert
        var worker = Assert.Single(provider.GetServices<IHostedService>().OfType<BackgroundService>());

        try
        {
            await worker.StartAsync(TestContext.Current.CancellationToken);
            await effects.WaitForAsync("first-projector");
            // A subscribed wait's backstop is jittered between half and all of its interval.
            Assert.InRange(await clock.WaitForDelayAsync(TestContext.Current.CancellationToken), backstop / 2, backstop);
            await ConsumerHost.SeedAsync(provider, id, 1);
            clock.Advance(backstop);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));

            while (effects.Items.Count < 2)
                await Task.Delay(10, timeout.Token);
        }
        finally
        {
            await worker.StopAsync(TestContext.Current.CancellationToken);
            (worker as IDisposable)?.Dispose();
        }


        Assert.Equal(2, effects.Items.Count);
    }
}
