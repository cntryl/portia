namespace Cntryl.Portia.Testing;

/// <summary>Selects how a hosted test provisions Cassie.</summary>
public enum PortiaTestCassie
{
    /// <summary>Do not provision Cassie.</summary>
    None,
    /// <summary>Create an isolated database on the assembly's shared Cassie server.</summary>
    Database,
    /// <summary>Start a dedicated in-memory Cassie server whose data is cleared on restart.</summary>
    DedicatedMemory,
    /// <summary>Start a dedicated Cassie server that retains data across controlled restarts.</summary>
    DedicatedPersistent
}

/// <summary>Selects providers for one isolated hosted test.</summary>
public sealed class PortiaTestOptions
{
    /// <summary>Gets whether to start a dedicated Fitz broker. Defaults to true.</summary>
    public bool UseFitz { get; init; } = true;

    /// <summary>Gets the Cassie provisioning mode. Defaults to no Cassie.</summary>
    public PortiaTestCassie Cassie { get; init; }
}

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

/// <summary>Connection information shared by the hosts in an isolated test.</summary>
public sealed class ManagedTestEndpoints
{
    internal ManagedTestEndpoints(string? cassieConnectionString, Uri? fitzEndpoint)
    {
        CassieConnectionString = cassieConnectionString;
        FitzEndpoint = fitzEndpoint;
    }

    /// <summary>Gets the Cassie connection string if Cassie was selected.</summary>
    public string? CassieConnectionString { get; }

    /// <summary>Gets the Fitz WebSocket endpoint if Fitz was selected.</summary>
    public Uri? FitzEndpoint { get; }
}
