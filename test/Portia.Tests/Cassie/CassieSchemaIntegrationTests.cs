using System.Collections.Concurrent;
using System.Diagnostics;
using Cntryl.Cassie.Connection;
using Cntryl.Cassie.Diagnostics;
using Microsoft.Extensions.Hosting;

namespace Cntryl.Portia;

/// <summary>Exercises the application schema plan against Cassie.</summary>
public sealed partial class CassieProjectionIntegrationTests
{
    /// <summary>Provider disposal waits until an active schema callback has stopped using its scope.</summary>
    [Fact]
    public async Task ShouldWaitForCallbackGivenProviderDisposal()
    {
        // Arrange
        await using var database = await Database.OpenAsync();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var proceed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var services = new ServiceCollection();
        _ = services.AddPortia().AddCassie(database.Source.ConnectionString, database.Checkpoints)
            .AddCassieSchema("accounts", async (_, _) =>
            {
                entered.TrySetResult();
                await proceed.Task;
            });
        var provider = services.BuildServiceProvider();
        var initialization = provider.InitializeCassieSchemasAsync(TestContext.Current.CancellationToken).AsTask();
        await entered.Task.WaitAsync(TestContext.Current.CancellationToken);
        var waiting = provider.InitializeCassieSchemasAsync(TestContext.Current.CancellationToken).AsTask();

        // Act
        var disposal = provider.DisposeAsync().AsTask();
        var disposedWhileActive = disposal.IsCompleted;
        Exception? waitingFailure;

        try
        {
            waitingFailure = await Record.ExceptionAsync(() => waiting);
        }
        finally
        {
            proceed.TrySetResult();
            await initialization;
            await disposal;
        }

        // Assert
        Assert.False(disposedWhileActive);
        Assert.IsType<ObjectDisposedException>(waitingFailure);
    }

    /// <summary>Canceling one waiter does not cancel initialization owned by another caller.</summary>
    [Fact]
    public async Task ShouldPreserveInitializerGivenCanceledWaiter()
    {
        // Arrange
        await using var database = await Database.OpenAsync();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var proceed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var services = new ServiceCollection();
        _ = services.AddPortia().AddCassie(database.Source.ConnectionString, database.Checkpoints)
            .AddCassieSchema("accounts", async (_, ct) =>
            {
                Interlocked.Increment(ref calls);
                entered.TrySetResult();
                await proceed.Task.WaitAsync(ct);
            });
        await using var provider = services.BuildServiceProvider();
        var first = provider.InitializeCassieSchemasAsync(TestContext.Current.CancellationToken).AsTask();
        await entered.Task.WaitAsync(TestContext.Current.CancellationToken);
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();

        // Act
        var failure = await Record.ExceptionAsync(() => provider.InitializeCassieSchemasAsync(canceled.Token).AsTask());

        // Assert
        Assert.IsAssignableFrom<OperationCanceledException>(failure);
        proceed.TrySetResult();
        await first;
        await provider.InitializeCassieSchemasAsync(TestContext.Current.CancellationToken);
        Assert.Equal(1, calls);
    }

    /// <summary>Concurrent initialization requests run application schema callbacks only once.</summary>
    [Fact]
    public async Task ShouldInitializeOnceGivenConcurrentRequests()
    {
        // Arrange
        await using var database = await Database.OpenAsync();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var proceed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var services = new ServiceCollection();
        _ = services.AddPortia().AddCassie(database.Source.ConnectionString, database.Checkpoints)
            .AddCassieSchema("accounts", async (_, ct) =>
            {
                Interlocked.Increment(ref calls);
                entered.TrySetResult();
                await proceed.Task.WaitAsync(ct);
            });
        await using var provider = services.BuildServiceProvider();
        var first = provider.InitializeCassieSchemasAsync(TestContext.Current.CancellationToken).AsTask();
        await entered.Task.WaitAsync(TestContext.Current.CancellationToken);
        var second = provider.InitializeCassieSchemasAsync(TestContext.Current.CancellationToken).AsTask();

        // Act
        proceed.TrySetResult();
        await Task.WhenAll(first, second);

        // Assert
        Assert.Equal(1, calls);
    }

    /// <summary>A failed initialization can be retried rather than marking the schema ready.</summary>
    [Fact]
    public async Task ShouldRetrySchemaGivenInitializationFailure()
    {
        // Arrange
        await using var database = await Database.OpenAsync();
        var calls = 0;
        var expected = new InvalidOperationException("schema setup failed");
        var services = new ServiceCollection();
        _ = services.AddPortia().AddCassie(database.Source.ConnectionString, database.Checkpoints)
            .AddCassieSchema("accounts", (_, _) =>
            {
                calls++;
                return calls == 1 ? ValueTask.FromException(expected) : ValueTask.CompletedTask;
            });
        await using var provider = services.BuildServiceProvider();

        // Act
        var firstFailure = await Record.ExceptionAsync(() => provider.InitializeCassieSchemasAsync(TestContext.Current.CancellationToken).AsTask());
        await provider.InitializeCassieSchemasAsync(TestContext.Current.CancellationToken);

        // Assert
        Assert.Same(expected, firstFailure);
        Assert.Equal(2, calls);
    }

    /// <summary>Hosted startup invokes the application schema registrations.</summary>
    [Fact]
    public async Task ShouldInitializeRegisteredSchemaGivenHostedStartup()
    {
        // Arrange
        await using var database = await Database.OpenAsync();
        var calls = 0;
        var services = new ServiceCollection();
        _ = services.AddPortia().AddCassie(database.Source.ConnectionString, database.Checkpoints)
            .AddCassieSchema("accounts", (_, _) =>
            {
                calls++;
                return ValueTask.CompletedTask;
            });
        await using var provider = services.BuildServiceProvider();
        var startup = provider.GetServices<IHostedService>().OfType<IHostedLifecycleService>().Single();

        // Act
        await startup.StartingAsync(TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(1, calls);
    }

    /// <summary>Application schema callbacks use the real provider in dependency order.</summary>
    [Fact]
    public async Task ShouldInitializeRegisteredSchemasGivenRealCassie()
    {
        // Arrange
        await using var database = await Database.OpenAsync();
        var order = new List<string>();
        var services = new ServiceCollection();
        _ = services.AddPortia()
            .AddCassie(database.Source.ConnectionString, database.Checkpoints)
            .AddCassieSchema("accounts", async (scope, ct) =>
            {
                await using var connection = await scope.GetRequiredService<CassieDataSource>().OpenConnectionAsync(ct);
                await using var command = connection.CreateCommand();
                command.CommandText = "SELECT 1";
                _ = await command.ExecuteScalarAsync(ct);
                order.Add("accounts");
            }, "shared")
            .AddCassieSchema("shared", (_, _) =>
            {
                order.Add("shared");
                return ValueTask.CompletedTask;
            });
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });

        // Act
        await provider.InitializeCassieSchemasAsync(TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(["shared", "accounts"], order);
    }
}
