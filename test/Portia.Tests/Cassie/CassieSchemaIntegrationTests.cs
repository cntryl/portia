using System.Collections.Concurrent;
using System.Diagnostics;
using Cntryl.Cassie.Connection;
using Cntryl.Cassie.Diagnostics;
using Microsoft.Extensions.Hosting;

namespace Cntryl.Portia;

/// <summary>Exercises the application schema plan against Cassie.</summary>
public sealed partial class CassieProjectionIntegrationTests
{
    /// <summary>Independent host providers share a preinitialized schema without running application DDL again.</summary>
    [Fact]
    public async Task ShouldInitializeOnceGivenProvidersSharingCoordinator()
    {
        // Arrange
        await using var database = await Database.OpenAsync();
        await using var coordinator = new CassieSchemaInitializationCoordinator();
        var calls = 0;
        Func<IServiceProvider, CancellationToken, ValueTask> initialize = (_, _) =>
        {
            Interlocked.Increment(ref calls);
            return ValueTask.CompletedTask;
        };
        var firstServices = new ServiceCollection();
        var secondServices = new ServiceCollection();
        _ = firstServices.AddSingleton(coordinator).AddPortia()
            .AddCassie(database.Source.ConnectionString, database.Checkpoints).AddCassieSchema("accounts", "v1", initialize);
        _ = secondServices.AddSingleton(coordinator).AddPortia()
            .AddCassie(database.Source.ConnectionString, database.Checkpoints).AddCassieSchema("accounts", "v1", initialize);
        await using var first = firstServices.BuildServiceProvider();
        await using var second = secondServices.BuildServiceProvider();

        // Act
        await Task.WhenAll(first.InitializeCassieSchemasAsync(TestContext.Current.CancellationToken).AsTask(),
            second.InitializeCassieSchemasAsync(TestContext.Current.CancellationToken).AsTask());

        // Assert
        Assert.Equal(1, calls);
    }

    /// <summary>A second provider does not run checkpoint schema probes after shared initialization.</summary>
    [Fact]
    public async Task ShouldSkipMetadataWritesGivenSharedInitialization()
    {
        // Arrange
        await using var database = await Database.OpenAsync();
        await using var coordinator = new CassieSchemaInitializationCoordinator();
        Func<IServiceProvider, CancellationToken, ValueTask> initialize = static (_, _) => ValueTask.CompletedTask;
        var firstServices = new ServiceCollection();
        var secondServices = new ServiceCollection();
        _ = firstServices.AddSingleton(coordinator).AddPortia()
            .AddCassie(database.Source.ConnectionString, database.Checkpoints).AddCassieSchema("accounts", "v1", initialize);
        _ = secondServices.AddSingleton(coordinator).AddPortia()
            .AddCassie(database.Source.ConnectionString, database.Checkpoints).AddCassieSchema("accounts", "v1", initialize);
        await using var first = firstServices.BuildServiceProvider();
        await using var second = secondServices.BuildServiceProvider();
        await first.InitializeCassieSchemasAsync(TestContext.Current.CancellationToken);
        await second.InitializeCassieSchemasAsync(TestContext.Current.CancellationToken);
        var operations = new ConcurrentBag<string>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == CassieDiagnostics.Name,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = activity =>
            {
                if (activity.GetTagItem("db.operation.name") is string operation)
                    operations.Add(operation);
            }
        };
        ActivitySource.AddActivityListener(listener);

        // Act
        await second.GetRequiredService<CassieProjectionDatabase>().InitializeAsync(TestContext.Current.CancellationToken);

        // Assert
        Assert.Empty(operations);
    }

    /// <summary>A coordinator cannot silently reuse initialization for a different checkpoint table.</summary>
    [Fact]
    public async Task ShouldRejectDifferentDatabaseGivenSharedCoordinator()
    {
        // Arrange
        await using var database = await Database.OpenAsync();
        await using var coordinator = new CassieSchemaInitializationCoordinator();
        Func<IServiceProvider, CancellationToken, ValueTask> initialize = static (_, _) => ValueTask.CompletedTask;
        var firstServices = new ServiceCollection();
        var secondServices = new ServiceCollection();
        _ = firstServices.AddSingleton(coordinator).AddPortia()
            .AddCassie(database.Source.ConnectionString, database.Checkpoints).AddCassieSchema("accounts", "v1", initialize);
        _ = secondServices.AddSingleton(coordinator).AddPortia()
            .AddCassie(database.Source.ConnectionString, "other_checkpoints").AddCassieSchema("accounts", "v1", initialize);
        await using var first = firstServices.BuildServiceProvider();
        await using var second = secondServices.BuildServiceProvider();
        await first.InitializeCassieSchemasAsync(TestContext.Current.CancellationToken);

        // Act
        var failure = await Record.ExceptionAsync(() => second.InitializeCassieSchemasAsync(TestContext.Current.CancellationToken).AsTask());

        // Assert
        var error = Assert.IsType<InvalidOperationException>(failure);
        Assert.Contains("coordinator", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Different schema callbacks cannot silently reuse a prior coordinator result.</summary>
    [Fact]
    public async Task ShouldRejectDifferentSchemaPlanGivenSharedCoordinator()
    {
        // Arrange
        await using var database = await Database.OpenAsync();
        await using var coordinator = new CassieSchemaInitializationCoordinator();
        var unexpectedCalls = 0;
        Func<IServiceProvider, CancellationToken, ValueTask> firstInitializer = static (_, _) => ValueTask.CompletedTask;
        Func<IServiceProvider, CancellationToken, ValueTask> secondInitializer = (_, _) =>
        {
            unexpectedCalls++;
            return ValueTask.CompletedTask;
        };
        var firstServices = new ServiceCollection();
        var secondServices = new ServiceCollection();
        _ = firstServices.AddSingleton(coordinator).AddPortia()
            .AddCassie(database.Source.ConnectionString, database.Checkpoints).AddCassieSchema("accounts", "v1", firstInitializer);
        _ = secondServices.AddSingleton(coordinator).AddPortia()
            .AddCassie(database.Source.ConnectionString, database.Checkpoints).AddCassieSchema("accounts", "v1", secondInitializer);
        await using var first = firstServices.BuildServiceProvider();
        await using var second = secondServices.BuildServiceProvider();
        await first.InitializeCassieSchemasAsync(TestContext.Current.CancellationToken);

        // Act
        var failure = await Record.ExceptionAsync(() => second.InitializeCassieSchemasAsync(TestContext.Current.CancellationToken).AsTask());

        // Assert
        var error = Assert.IsType<InvalidOperationException>(failure);
        Assert.Contains("schema plan", error.Message, StringComparison.Ordinal);
        Assert.Equal(0, unexpectedCalls);
    }

    /// <summary>A failed initialization does not bind the coordinator to the plan that failed.</summary>
    [Fact]
    public async Task ShouldInitializeOtherPlanGivenEarlierFailedInitialization()
    {
        // Arrange
        await using var database = await Database.OpenAsync();
        await using var coordinator = new CassieSchemaInitializationCoordinator();
        var calls = 0;
        Func<IServiceProvider, CancellationToken, ValueTask> failing = static (_, _) =>
            ValueTask.FromException(new InvalidOperationException("schema callback failed"));
        Func<IServiceProvider, CancellationToken, ValueTask> succeeding = (_, _) =>
        {
            Interlocked.Increment(ref calls);
            return ValueTask.CompletedTask;
        };
        var failedServices = new ServiceCollection();
        var services = new ServiceCollection();
        _ = failedServices.AddSingleton(coordinator).AddPortia()
            .AddCassie(database.Source.ConnectionString, database.Checkpoints).AddCassieSchema("accounts", "v1", failing);
        _ = services.AddSingleton(coordinator).AddPortia()
            .AddCassie(database.Source.ConnectionString, database.Checkpoints).AddCassieSchema("accounts", "v2", succeeding);
        await using var failed = failedServices.BuildServiceProvider();
        await using var provider = services.BuildServiceProvider();
        _ = await Record.ExceptionAsync(() => failed.InitializeCassieSchemasAsync(TestContext.Current.CancellationToken).AsTask());

        // Act
        var failure = await Record.ExceptionAsync(() => provider.InitializeCassieSchemasAsync(TestContext.Current.CancellationToken).AsTask());

        // Assert
        Assert.Null(failure);
        Assert.Equal(1, calls);
    }

    /// <summary>A changed schema contract is not skipped just because the callback is identical.</summary>
    [Fact]
    public async Task ShouldRejectDifferentSchemaContractGivenSharedCoordinator()
    {
        // Arrange
        await using var database = await Database.OpenAsync();
        await using var coordinator = new CassieSchemaInitializationCoordinator();
        Func<IServiceProvider, CancellationToken, ValueTask> initialize = static (_, _) => ValueTask.CompletedTask;
        var firstServices = new ServiceCollection();
        var secondServices = new ServiceCollection();
        _ = firstServices.AddSingleton(coordinator).AddPortia()
            .AddCassie(database.Source.ConnectionString, database.Checkpoints).AddCassieSchema("accounts", "v1", initialize);
        _ = secondServices.AddSingleton(coordinator).AddPortia()
            .AddCassie(database.Source.ConnectionString, database.Checkpoints).AddCassieSchema("accounts", "v2", initialize);
        await using var first = firstServices.BuildServiceProvider();
        await using var second = secondServices.BuildServiceProvider();
        await first.InitializeCassieSchemasAsync(TestContext.Current.CancellationToken);

        // Act
        var failure = await Record.ExceptionAsync(() => second.InitializeCassieSchemasAsync(TestContext.Current.CancellationToken).AsTask());

        // Assert
        var error = Assert.IsType<InvalidOperationException>(failure);
        Assert.Contains("schema plan", error.Message, StringComparison.Ordinal);
    }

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
            .AddCassieSchema("accounts", "v1", async (_, _) =>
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
            .AddCassieSchema("accounts", "v1", async (_, ct) =>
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
            .AddCassieSchema("accounts", "v1", async (_, ct) =>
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
            .AddCassieSchema("accounts", "v1", (_, _) =>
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
            .AddCassieSchema("accounts", "v1", (_, _) =>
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
            .AddCassieSchema("accounts", "v1", async (scope, ct) =>
            {
                await using var connection = await scope.GetRequiredService<CassieDataSource>().OpenConnectionAsync(ct);
                await using var command = connection.CreateCommand();
                command.CommandText = "SELECT 1";
                _ = await command.ExecuteScalarAsync(ct);
                order.Add("accounts");
            }, "shared")
            .AddCassieSchema("shared", "v1", (_, _) =>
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
