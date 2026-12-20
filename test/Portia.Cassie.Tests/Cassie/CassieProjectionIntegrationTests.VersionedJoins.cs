using Cntryl.Cassie;

namespace Cntryl.Portia;

public sealed partial class CassieProjectionIntegrationTests
{
    /// <summary>Checks both models before accepting joined rows or interpreting a native SQL error.</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ShouldValidateJoinedVersionGivenNativeQuery(bool rebuild, bool invalidSql)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var database = await Database.OpenAsync();
        await using var primary = new JoinModel(database, database.Accounts, "Primary", 1);
        await using var dependency = new JoinModel(database, database.VersionedAccounts, "Related", 1);
        await using var replacement = new JoinModel(database, database.VersionedAccounts, "Related", 2);
        await primary.ActivateAsync(ct);
        await dependency.ActivateAsync(ct);
        var admitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Result<long> result = default;

        // Act
        var read = primary.JoinAsync(dependency, invalidSql, async token =>
        {
            admitted.TrySetResult();
            await resume.Task.WaitAsync(token);
        }, ct).AsTask();

        try
        {
            await admitted.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);

            if (rebuild)
                await replacement.ActivateAsync(ct);
        }
        finally
        {
            resume.TrySetResult();
        }

        var error = await Record.ExceptionAsync(async () => result = await read);

        // Assert
        if (rebuild)
        {
            Assert.Null(error);
            var unavailable = Assert.IsType<RequestError>(result.Error);
            Assert.Equal(RequestErrorKind.Unavailable, unavailable.Kind);
            Assert.True(unavailable.IsTransient);
            Assert.Equal(3, (await primary.JoinAsync(replacement, false, null, ct)).Value);
        }
        else if (invalidSql)
        {
            Assert.Equal("42703", Assert.IsType<CassieException>(error).SqlState);
        }
        else
        {
            Assert.Null(error);
            Assert.Equal(2, result.Value);
        }
    }

    /// <summary>A missing dependency prevents the SQL query from running.</summary>
    [Fact]
    public async Task ShouldSkipJoinGivenUnpreparedDependency()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var database = await Database.OpenAsync();
        await using var primary = new JoinModel(database, database.Accounts, "Primary", 1);
        await using var dependency = new JoinModel(database, database.VersionedAccounts, "Related", 1);
        await primary.ActivateAsync(ct);
        var ran = false;

        // Act
        var result = await primary.JoinAsync(dependency, false, _ =>
        {
            ran = true;
            return ValueTask.CompletedTask;
        }, ct);

        // Assert
        Assert.False(ran);
        var unavailable = Assert.IsType<RequestError>(result.Error);
        Assert.Equal(RequestErrorKind.Unavailable, unavailable.Kind);
        Assert.True(unavailable.IsTransient);
    }

    sealed class JoinModel(Database database, string table, string component, long version)
        : CassieProjectionStore(database.Persistence, new ProjectorIdentity(Bound(component, version), ProjectionRebuildStrategy.InPlace), [table],
            (schema, ct) => PrepareAsync(schema, table, version, ct))
    {
        string Table => table;

        public async ValueTask ActivateAsync(CancellationToken ct)
        {
            var store = (IVersionedProjectionStore)this;
            await store.PrepareVersionAsync(VersionedIdentity, VersionedIdentity.Version!.Value,
                new ProjectionVersionOwner(), new InMemoryEventStore(), ct);
            await store.ActivateVersionAsync(ProjectionCheckpoint.Start, sourceDrained: true, ct);
        }

        public ValueTask<Result<long>> JoinAsync(
            JoinModel dependency,
            bool invalidSql,
            Func<CancellationToken, ValueTask>? beforeQuery,
            CancellationToken ct
        ) => ReadVersionedAsync(async (read, token) =>
        {
            if (beforeQuery is not null)
                await beforeQuery(token);

            var column = invalidSql ? "missing_column" : "amount";
            await using var command = read.CreateCommand(
                $"SELECT a.amount + b.{column} FROM {Table} a INNER JOIN {dependency.Table} b ON a.id = b.id");
            return (long)(await command.ExecuteScalarAsync(token))!;
        }, [dependency], ct);

        static CheckpointIdentity Bound(string component, long version) =>
            CheckpointIdentity.ForVersion(component, EventStreamPattern.ForPattern("test", "accounts"), version);

        static async ValueTask PrepareAsync(CassieProjectionSchema schema, string table, long version, CancellationToken ct)
        {
            await using var create = schema.CreateCommand($"CREATE TABLE {table} (id TEXT PRIMARY KEY, amount BIGINT NOT NULL)");
            _ = await create.ExecuteNonQueryAsync(ct);
            await using var insert = schema.CreateCommand($"INSERT INTO {table} (id, amount) VALUES ('a', {version})");
            _ = await insert.ExecuteNonQueryAsync(ct);
        }
    }
}
