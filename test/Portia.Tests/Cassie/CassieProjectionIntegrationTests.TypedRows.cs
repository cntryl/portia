namespace Cntryl.Portia;

public sealed partial class CassieProjectionIntegrationTests
{
    /// <summary>Generated row commands commit with progress and scope every key.</summary>
    [Fact]
    public async Task ShouldCommitAndReadTypedRowsGivenSharedKeysAcrossProjectionScopes()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var database = await Database.OpenAsync();
        var tableName = database.Accounts + "_typed";
        var table = new CassieProjectionTable<AccountRow, AccountKey>(tableName,
            [
                new("account_id", CassieProjectionColumnType.Text, static row => row.Key.Account, static key => key.Account),
                new("currency", CassieProjectionColumnType.Text, static row => row.Key.Currency, static key => key.Currency),
                new("balance", CassieProjectionColumnType.BigInt, static row => row.Balance)
            ],
            static reader => new AccountRow(new AccountKey(reader.GetString(0), reader.GetString(1)), reader.GetInt64(2)),
            [new CassieProjectionIndex(database.Accounts + "_balance", ["balance"])]);
        await using var connection = await database.Source.OpenConnectionAsync(ct);
        await using var cleanup = new TypedTableCleanup(connection, tableName);
        await table.CreateSchemaAsync(connection, ct);
        await using var writer = new TypedAccountRepository(database.Persistence, table);
        await using var reader = new TypedAccountRepository(database.Persistence, table);
        var live = Identity("row-live");
        var candidate = new CheckpointIdentity(live.ComponentName, live.Pattern, "candidate");
        var other = Identity("row-other");
        var dollar = new AccountKey("primary", "USD");
        var euro = new AccountKey("primary", "EUR");
        var missing = new AccountKey("absent", "USD");
        var checkpoint = new ProjectionCheckpoint(new EventCursor("1"));

        // Act
        AccountRow? staged;
        await using (var batch = await writer.BeginAsync(new ProjectionBatchContext(live, ProjectionCheckpoint.Start), ct))
        {
            await writer.PutAsync(new AccountRow(dollar, 1), ct);
            await writer.PutAsync(new AccountRow(dollar, 25), ct);
            await writer.PutAsync(new AccountRow(euro, 75), ct);
            staged = await writer.GetStagedAsync(dollar, ct);
            await batch.CommitAsync(checkpoint, ct);
        }

        await using (await writer.BeginAsync(new ProjectionBatchContext(live, checkpoint), ct))
        {
            await writer.RemoveAsync(dollar, ct);
            await writer.PutAsync(new AccountRow(euro, 0), ct);
        }

        var rows = await reader.GetAsync(live, [dollar, euro, dollar, missing], ct);
        var one = await reader.GetAsync(live, dollar, ct);
        var projection = await reader.LoadCheckpointAsync(live, ct);
        var emptyCandidate = await reader.GetAsync(candidate, dollar, ct);
        var emptyOther = await reader.GetAsync(other, dollar, ct);
        await using (var batch = await writer.BeginAsync(new ProjectionBatchContext(live, checkpoint), ct))
        {
            await writer.RemoveAsync(dollar, ct);
            await batch.CommitAsync(new ProjectionCheckpoint(new EventCursor("2")), ct);
        }

        await using var foreignRead = await writer.StartReadAsync(ct);
        var foreignSession = await Record.ExceptionAsync(() => reader.GetAsync(foreignRead, live, dollar, ct).AsTask());

        // Assert
        Assert.IsType<ArgumentException>(foreignSession);
        Assert.Equal(new AccountRow(dollar, 25), staged);
        Assert.Equal(new AccountRow(dollar, 25), one);
        Assert.Contains(new AccountRow(dollar, 25), rows);
        Assert.Contains(new AccountRow(euro, 75), rows);
        Assert.Equal(2, rows.Count);
        Assert.Equal(checkpoint, projection);
        Assert.Null(emptyCandidate);
        Assert.Null(emptyOther);
        Assert.Null(await reader.GetAsync(live, dollar, ct));
    }

    /// <summary>Compound cursors continue through repeated sort values and bind to the same filter and scope.</summary>
    [Fact]
    public async Task ShouldPageKeyedRowsGivenTiesAndScopedCursor()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var database = await Database.OpenAsync();
        var tableName = database.Accounts + "_page";
        var table = new CassieProjectionTable<AccountRow, AccountKey>(tableName,
            [
                new("account_id", CassieProjectionColumnType.Text, static row => row.Key.Account, static key => key.Account),
                new("currency", CassieProjectionColumnType.Text, static row => row.Key.Currency, static key => key.Currency),
                new("balance", CassieProjectionColumnType.BigInt, static row => row.Balance)
            ],
            static reader => new AccountRow(new AccountKey(reader.GetString(0), reader.GetString(1)), reader.GetInt64(2) + 100));
        await using var connection = await database.Source.OpenConnectionAsync(ct);
        await using var cleanup = new TypedTableCleanup(connection, tableName);
        await table.CreateSchemaAsync(connection, ct);
        await using var repository = new TypedAccountRepository(database.Persistence, table);
        var identity = Identity("page-live");
        var other = Identity("page-other");
        var dollar = new AccountRow(new AccountKey("primary", "USD"), 25);
        var euro = new AccountRow(new AccountKey("primary", "EUR"), 25);
        var high = new AccountRow(new AccountKey("primary", "CAD"), 50);
        await using (var batch = await repository.BeginAsync(new ProjectionBatchContext(identity, ProjectionCheckpoint.Start), ct))
        {
            await repository.PutAsync(dollar, ct);
            await repository.PutAsync(euro, ct);
            await repository.PutAsync(high, ct);
            await repository.PutAsync(new AccountRow(new AccountKey("excluded", "EUR"), 10), ct);
            await batch.CommitAsync(new ProjectionCheckpoint(new EventCursor("1")), ct);
        }

        // Act
        var first = await repository.GetPageAsync(identity, Page(20), ct);
        await using (var batch = await repository.BeginAsync(
            new ProjectionBatchContext(identity, new ProjectionCheckpoint(new EventCursor("1"))), ct))
        {
            await repository.PutAsync(new AccountRow(new AccountKey("earlier", "USD"), 100), ct);
            await batch.CommitAsync(new ProjectionCheckpoint(new EventCursor("2")), ct);
        }

        var last = await repository.GetPageAsync(identity, Page(20, first.NextCursor), ct);
        var empty = await repository.GetPageAsync(identity, Page(101), ct);
        var foreign = await Record.ExceptionAsync(() => repository.GetPageAsync(other, Page(20, first.NextCursor), ct).AsTask());
        var filter = await Record.ExceptionAsync(() => repository.GetPageAsync(identity, Page(21, first.NextCursor), ct).AsTask());
        var malformed = await Record.ExceptionAsync(() => repository.GetPageAsync(identity, Page(20, "%"), ct).AsTask());
        var limit = await Record.ExceptionAsync(() => repository.GetPageAsync(identity,
            new CassieProjectionPageOptions([new("account_id"), new("currency")], 0), ct).AsTask());

        // Assert
        Assert.Equal([high with { Balance = 150 }, euro with { Balance = 125 }], first.Rows);
        Assert.Equal(["CAD", "EUR"], first.Rows.Select(row => row.Key.Currency));
        Assert.NotNull(first.NextCursor);
        Assert.Equal(3, first.Total);
        var remaining = Assert.Single(last.Rows);
        Assert.Equal(dollar with { Balance = 125 }, remaining);
        Assert.Equal("USD", remaining.Key.Currency);
        Assert.Null(last.NextCursor);
        Assert.Equal(4, last.Total);
        Assert.Empty(empty.Rows);
        Assert.Equal(0, empty.Total);
        Assert.Equal("cursor", Assert.IsType<ArgumentException>(foreign).ParamName);
        Assert.Equal("cursor", Assert.IsType<ArgumentException>(filter).ParamName);
        Assert.Equal("cursor", Assert.IsType<ArgumentException>(malformed).ParamName);
        Assert.Equal("limit", Assert.IsType<ArgumentOutOfRangeException>(limit).ParamName);

        static CassieProjectionPageOptions Page(long minimum, string? cursor = null) =>
            new([new("balance", descending: true), new("account_id"), new("currency")], 2,
                cursor, includeTotal: true, filter: "balance >= @minimum",
                parameters: new Dictionary<string, object?>(StringComparer.Ordinal) { ["minimum"] = minimum });
    }

    sealed class TypedTableCleanup(System.Data.Common.DbConnection connection, string table) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await using var cleanup = connection.CreateCommand();
            cleanup.CommandText = $"DROP TABLE IF EXISTS {table}";
            _ = await cleanup.ExecuteNonQueryAsync();
        }
    }

    sealed record AccountKey(string Account, string Currency)
    {
        // Application equality ignores currency. The declared storage key uses both columns.
        public bool Equals(AccountKey? other) => other?.Account == Account;

        public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(Account);
    }

    sealed record AccountRow(AccountKey Key, long Balance);

    sealed class TypedAccountRepository(
        CassieProjectionDatabase database,
        CassieProjectionTable<AccountRow, AccountKey> table
    ) : CassieProjectionRepository(database, "AccountProjector")
    {
        internal ValueTask PutAsync(AccountRow row, CancellationToken ct) => UpsertRowAsync(table, row, ct);

        internal ValueTask RemoveAsync(AccountKey key, CancellationToken ct) => DeleteRowAsync(table, key, ct);

        internal async ValueTask<CassieProjectionPage<AccountRow>> GetPageAsync(
            CheckpointIdentity identity,
            CassieProjectionPageOptions options,
            CancellationToken ct
        )
        {
            await using var read = await OpenReadAsync(ct);
            return await ReadPageAsync(read, table, identity, options, ct);
        }

        internal ValueTask<AccountRow?> GetStagedAsync(AccountKey key, CancellationToken ct) => ReadStagedRowAsync(table, key, ct);

        internal ValueTask<CassieProjectionReadSession> StartReadAsync(CancellationToken ct) => OpenReadAsync(ct);

        internal ValueTask<AccountRow?> GetAsync(
            CassieProjectionReadSession read,
            CheckpointIdentity identity,
            AccountKey key,
            CancellationToken ct
        ) => ReadRowAsync(read, table, identity, key, ct);

        internal async ValueTask<AccountRow?> GetAsync(CheckpointIdentity identity, AccountKey key, CancellationToken ct)
        {
            await using var read = await OpenReadAsync(ct);
            return await ReadRowAsync(read, table, identity, key, ct);
        }

        internal async ValueTask<IReadOnlyList<AccountRow>> GetAsync(
            CheckpointIdentity identity,
            IReadOnlyCollection<AccountKey> keys,
            CancellationToken ct
        )
        {
            await using var read = await OpenReadAsync(ct);
            return await ReadRowsAsync(read, table, identity, keys, ct);
        }
    }
}
