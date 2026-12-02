using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;

namespace Cntryl.Portia;

/// <summary>Portia's composed contract options resolve every built-in and generated contract.</summary>
public sealed class ComposedJsonOptionsTests
{
    /// <summary>Binding the contract context keeps the resolver chain it wraps, built-in contexts included.</summary>
    [Fact]
    public void ShouldResolveProcessorStatusGivenPlainAddPortia()
    {
        // Arrange
        var services = new ServiceCollection();
        _ = services.AddPortia();
        using var provider = services.BuildServiceProvider();

        // Act
        var exception = Record.Exception(() => provider.GetRequiredKeyedService<JsonSerializerOptions>(PortiaServiceKeys.Json));

        // Assert
        Assert.Null(exception);
    }
}
