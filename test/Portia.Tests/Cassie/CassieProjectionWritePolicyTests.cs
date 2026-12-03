using Cntryl.Cassie.Connection;

namespace Cntryl.Portia;

/// <summary>Checks the configured projection durability policy.</summary>
public sealed class CassieProjectionWritePolicyTests
{
    /// <summary>Password-provider registrations pass the selected policy to the provider.</summary>
    [Fact]
    public async Task ShouldConfigurePolicyGivenPasswordProvider()
    {
        // Arrange
        var services = new ServiceCollection();
        _ = services.AddPortia().AddCassie(new CassiePasswordProviderOptions
        {
            ConnectionString = "Host=127.0.0.1;Port=1;Database=postgres;Username=root",
            PasswordProvider = static (_, _) => ValueTask.FromResult("unused"),
            WritePolicy = CassieProjectionWritePolicy.Strict
        });
        await using var provider = services.BuildServiceProvider();

        // Act
        var database = provider.GetRequiredService<CassieProjectionDatabase>();

        // Assert
        Assert.Equal(CassieProjectionWritePolicy.Strict, database.WritePolicy);
    }

    /// <summary>Unrecognized policy values are rejected before connecting.</summary>
    [Fact]
    public async Task ShouldRejectUnknownPolicyGivenDirectConstruction()
    {
        // Arrange
        await using var source = new CassieDataSource("Host=127.0.0.1;Port=1;Database=postgres;Username=root");

        // Act
        var failure = Record.Exception(() => new CassieProjectionDatabase(source, writePolicy: (CassieProjectionWritePolicy)999));

        // Assert
        var error = Assert.IsType<ArgumentOutOfRangeException>(failure);
        Assert.Equal("writePolicy", error.ParamName);
    }

    /// <summary>Direct construction preserves Cassie's configured default.</summary>
    [Fact]
    public async Task ShouldUseCassieDefaultGivenNoExplicitPolicy()
    {
        // Arrange
        await using var source = new CassieDataSource("Host=127.0.0.1;Port=1;Database=postgres;Username=root");

        // Act
        using var database = new CassieProjectionDatabase(source);

        // Assert
        Assert.Equal(CassieProjectionWritePolicy.CassieDefault, database.WritePolicy);
    }

    /// <summary>Dependency injection passes the selected policy to the provider.</summary>
    [Theory]
    [InlineData(CassieProjectionWritePolicy.Strict)]
    [InlineData(CassieProjectionWritePolicy.Replayable)]
    public async Task ShouldConfigurePolicyGivenDependencyInjection(CassieProjectionWritePolicy policy)
    {
        // Arrange
        var services = new ServiceCollection();
        _ = services.AddPortia().AddCassie("Host=127.0.0.1;Port=1;Database=postgres;Username=root", writePolicy: policy);
        await using var provider = services.BuildServiceProvider();

        // Act
        var database = provider.GetRequiredService<CassieProjectionDatabase>();

        // Assert
        Assert.Equal(policy, database.WritePolicy);
    }
}
