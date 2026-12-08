namespace Acme.Accounts.Adapters.Cassie.Tests;

/// <summary>Verifies Accounts composition at the Cassie adapter boundary.</summary>
public sealed class CassieAccountCompositionTests
{
    static readonly TenantId Tenant = new("tenant-a");

    /// <summary>A Cassie reader refuses a mismatched realm before reaching the configured database.</summary>
    [Fact]
    public async Task ShouldRejectTenantGivenDifferentCassieRealm()
    {
        // Arrange
        var services = new ServiceCollection();
        _ = services.AddSingleton<IDomainEventReader>(new InMemoryEventStore());
        _ = services.AddPortia().AddAccountsCassieStorage("Host=127.0.0.1;Port=1;Database=accounts", Tenant,
            projectBalances: false);
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var accounts = scope.ServiceProvider.GetRequiredService<IAccountReadRepository>();
        var ct = TestContext.Current.CancellationToken;

        // Act
        var error = await Record.ExceptionAsync(async () =>
            await accounts.ReadWithFreshnessAsync(new TenantId("tenant-b"), Uuid.CreateVersion4(), ct));

        // Assert
        Assert.Equal("tenant", Assert.IsType<ArgumentException>(error).ParamName);
    }
}
