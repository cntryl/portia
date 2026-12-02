using Cntryl.Cassie.Connection;
using Microsoft.Extensions.Hosting;

namespace Cntryl.Portia;

/// <summary>Exercises the application schema plan against Cassie.</summary>
public sealed partial class CassieProjectionIntegrationTests
{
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
