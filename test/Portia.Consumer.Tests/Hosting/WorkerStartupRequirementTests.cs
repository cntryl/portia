using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace Cntryl.Portia.Consumer;

/// <summary>
///     Verifies that a worker host refuses to start when the infrastructure its declared components read
///     through is missing. Without this, a projector or reactor starts, polls a store that is not there,
///     and the deployment looks healthy while making no progress at all — a silent failure that is only
///     noticed when someone asks why a projection is stale.
/// </summary>
public sealed class WorkerStartupRequirementTests
{
    [Fact]
    public async Task ShouldFailBeforeServingGivenWorkersWithoutEventReader()
    {
        // Arrange
        var builder = Host.CreateApplicationBuilder();

        foreach (var descriptor in ConsumerHost.CreateServices())
            builder.Services.Add(descriptor);

        _ = builder.Services.RemoveAll<IDomainEventReader>();
        _ = builder.Services.AddPortia().AddTestProjector<FirstProjector>("first-projector", FirstProjector.Source)
            .AddWorkers().UseSingleProcessWorkloads();

        // Act
        using var host = builder.Build();

        // Assert
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => host.StartAsync(TestContext.Current.CancellationToken));

        Assert.Contains(nameof(IDomainEventReader), error.Message, StringComparison.Ordinal);
        Assert.Contains("Register its application or infrastructure implementation", error.Message,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task ShouldRequireTenantDirectoryGivenPerTenantWorkers()
    {
        // Arrange
        var builder = Host.CreateApplicationBuilder();

        foreach (var descriptor in ConsumerHost.CreateServices())
            builder.Services.Add(descriptor);

        _ = builder.Services.AddPortia().AddTestProjector<FirstProjector>("first-projector", FirstProjector.TenantSource)
            .AddWorkers().UseSingleProcessWorkloads();

        // Act
        using var host = builder.Build();

        // Assert
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => host.StartAsync(TestContext.Current.CancellationToken));

        Assert.Contains(nameof(ITenantDirectory), error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ShouldNotRequireTenantDirectoryGivenGlobalWorkers()
    {
        // Arrange
        var builder = Host.CreateApplicationBuilder();

        foreach (var descriptor in ConsumerHost.CreateServices())
            builder.Services.Add(descriptor);

        _ = builder.Services.AddPortia()
            .AddTestProjector<FirstProjector>("first-projector", FirstProjector.Source,
                options => options.PollInterval = TimeSpan.FromDays(1))
            .AddWorkers().UseSingleProcessWorkloads();
        using var host = builder.Build();

        // Act
        var error = await Record.ExceptionAsync(async () =>
        {
            await host.StartAsync(TestContext.Current.CancellationToken);
            await host.StopAsync(TestContext.Current.CancellationToken);
        });

        // Assert
        Assert.Null(error);
    }

    [Fact]
    public async Task ShouldRequireNothingGivenHostWithNoComponents()
    {
        // Arrange
        var builder = Host.CreateApplicationBuilder();
        _ = builder.Services.AddPortia().AddWorkers().UseSingleProcessWorkloads();
        using var host = builder.Build();

        // Act
        var error = await Record.ExceptionAsync(async () =>
        {
            await host.StartAsync(TestContext.Current.CancellationToken);
            await host.StopAsync(TestContext.Current.CancellationToken);
        });

        // Assert
        Assert.Null(error);
    }
}
