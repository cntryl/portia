using Microsoft.Extensions.Hosting;

namespace Cntryl.Portia;

/// <summary>Exercises provider defaults, application replacement, and setup ownership.</summary>
public sealed class ProviderStartupRegistrationTests
{
    /// <summary>The replacement check wins in either order and an unconnected borrowed client stays caller-owned.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldUseApplicationCheckGivenFitzDefaultIsReplaced(bool overrideFirst)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var client = new FitzClient(new ClientConfig(new Uri("ws://127.0.0.1:1/ws")));
        var builder = Host.CreateApplicationBuilder();
        var check = new CheckCalls();
        builder.Services.AddSingleton(check);
        var portia = builder.Services.AddPortia();

        if (overrideFirst)
            _ = portia.RequireDependency<ReadyCheck>("fitz");

        _ = portia.UseFitzClient(client);

        if (!overrideFirst)
            _ = portia.RequireDependency<ReadyCheck>("fitz");

        var host = builder.Build();
        await using var owned = (IAsyncDisposable)host;

        // Act
        await host.StartAsync(ct).WaitAsync(TimeSpan.FromSeconds(5), ct);
        await owned.DisposeAsync();
        var stateAfterDisposal = client.State;

        // Assert
        Assert.Equal(1, check.Count);
        Assert.Equal(ConnectionState.Disconnected, stateAfterDisposal);
    }

    /// <summary>Opting out lets the host start without connecting or executing application schema code.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldSkipProviderSetupGivenRequirementsAreRemoved(bool removeFirst)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var builder = Host.CreateApplicationBuilder();
        var schemas = 0;
        var portia = builder.Services.AddPortia();

        if (removeFirst)
            _ = portia.RemoveRequiredDependency("fitz").RemoveRequiredDependency("cassie");

        _ = portia.AddFitz(new ClientConfig(new Uri("ws://127.0.0.1:1/ws")))
            .AddCassie("Host=127.0.0.1;Port=1;Database=postgres;Username=root;SSL Mode=Disable")
            .AddCassieSchema("application", (_, _) =>
            {
                schemas++;
                return ValueTask.CompletedTask;
            });

        if (!removeFirst)
            _ = portia.RemoveRequiredDependency("fitz").RemoveRequiredDependency("cassie");

        var host = builder.Build();
        await using var owned = (IAsyncDisposable)host;

        // Act
        await host.StartAsync(ct).WaitAsync(TimeSpan.FromSeconds(5), ct);
        var client = (FitzClient)host.Services.GetRequiredService<IFitzClientAccessor>().Client;

        // Assert
        Assert.Equal(ConnectionState.Disconnected, client.State);
        Assert.Equal(0, schemas);
    }

    sealed class CheckCalls
    {
        internal int Count;
    }

    sealed class ReadyCheck(CheckCalls calls) : IStartupDependency
    {
        public ValueTask<StartupDependencyStatus> CheckAsync(CancellationToken ct)
        {
            _ = Interlocked.Increment(ref calls.Count);
            return ValueTask.FromResult(StartupDependencyStatus.Ready);
        }
    }
}
