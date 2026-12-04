namespace Cntryl.Portia.Testing;

/// <summary>A test's own Cassie database and application.</summary>
public sealed class CassieTestDatabase : IAsyncDisposable
{
    internal CassieTestDatabase(ApplicationFixture application, string connectionString)
    {
        Application = application;
        ConnectionString = connectionString;
    }

    /// <summary>Gets the application composed with this database and its initialized schemas.</summary>
    public ApplicationFixture Application { get; }

    /// <summary>Gets the connection string of this test's database.</summary>
    public string ConnectionString { get; }

    /// <summary>Disposes the application services and drops the database, reporting cleanup failures.</summary>
    public ValueTask DisposeAsync() => Application.DisposeAsync();
}
