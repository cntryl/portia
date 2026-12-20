using Microsoft.Extensions.DependencyInjection;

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

    /// <summary>Commits test rows through a registered projection repository without advancing source progress.</summary>
    /// <typeparam name="TStore">The repository registered in the test application.</typeparam>
    /// <param name="identity">The projection scope and generation the test will query.</param>
    /// <param name="write">The repository operations to run within one batch.</param>
    /// <param name="ct">Cancels the write.</param>
    public async ValueTask WriteProjectionAsync<TStore>(
        CheckpointIdentity identity,
        Func<TStore, ProjectionWriteBatch, CancellationToken, ValueTask> write,
        CancellationToken ct = default
    )
        where TStore : CassieProjectionStore
    {
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentNullException.ThrowIfNull(write);
        await using var scope = Application.Services.CreateAsyncScope();
        var repository = scope.ServiceProvider.GetRequiredService<TStore>();
        var checkpoint = await repository.LoadCheckpointAsync(identity, ct).ConfigureAwait(false);
        await using var batch = await ((IProjectionStore)repository)
            .BeginAsync(new ProjectionBatchContext(identity, checkpoint), ct).ConfigureAwait(false);
        var writes = batch.Writes ?? throw new InvalidOperationException("The Cassie repository did not supply write access.");
        await write(repository, writes, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        await batch.CommitAsync(checkpoint, ct).ConfigureAwait(false);
    }

    /// <summary>Disposes the application services and drops the database, reporting cleanup failures.</summary>
    public ValueTask DisposeAsync() => Application.DisposeAsync();
}
