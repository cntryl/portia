namespace Cntryl.Portia.Testing;

/// <summary>Settings supplied when starting a real application entry point.</summary>
public sealed class PortiaHostOptions
{
    /// <summary>Gets application configuration passed as command-line arguments.</summary>
    public IReadOnlyDictionary<string, string>? Settings { get; init; }

    /// <summary>Gets the application content root, when the test needs a specific directory.</summary>
    public string? ContentRoot { get; init; }

    /// <summary>Gets service overrides applied after the application's own registrations.</summary>
    public Action<Microsoft.Extensions.DependencyInjection.IServiceCollection>? ConfigureServices { get; init; }
}
