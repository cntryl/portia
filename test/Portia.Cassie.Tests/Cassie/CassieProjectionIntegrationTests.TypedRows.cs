// These fixtures deliberately bind a concrete projection store to exercise the store contract itself.
#pragma warning disable PORTIA112
using System.Diagnostics;
using Cntryl.Cassie.Diagnostics;


namespace Cntryl.Portia;

public sealed partial class CassieProjectionIntegrationTests
{
    /// <summary>Bound typed reads use the same version and scope for data and cursor validation.</summary>
    [Fact]
    public async Task ShouldReadTypedRowsGivenBoundVersionedRepository()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var database = await Database.OpenAsync();
        await using var client = await broker.CreateClientAsync();
        var events = new FitzEventStore(client.Stream, TestJson.DomainSerializer(new DomainEventTypeCatalog()
            .Register<ValueChanged>(1, "test.value.changed")));
        var stream = new EventStreamAddress("typed-version-" + Uuid.CreateVersion4(), "accounts", "one");
        var pattern = EventStreamPattern.ForPattern(stream.Realm, stream.Area);
        var aggregate = Uuid.CreateVersion4();
        var account = aggregate.ToGuid();
        await events.AppendAsync(stream, 0, [DomainEventSeed.Attach(new ValueChanged(500), aggregate, 1)], ct);
        var identity = CheckpointIdentity.ForVersion("typed-accounts", pattern, VersionedTypedRepository.SchemaVersion);
        await using var repository = new VersionedTypedRepository(database, identity);
        var projector = ProjectorDispatch<TypedVersionProjector>.Create(
            new TypedVersionProjector(repository), repository, identity);
        var runner = new ProjectorRunner(events);

        // Act
        var beforeActivation = await repository.FindAsync(account, ct);
        _ = await runner.RunAsync(projector, ProjectionCheckpoint.Start,
            ct: ct);
        var row = await repository.FindAsync(account, ct);
        var page = await repository.PageAsync(cursor: null, ct);
        var invalid = await repository.PageAsync(cursor: "%", ct);

        // Assert
        Assert.Equal(RequestErrorKind.Unavailable, beforeActivation.Error?.Kind);
        Assert.Equal(500L, row.Map(value => value?.Amount).Value);
        Assert.Equal(new VersionedTypedRow(account, 500), Assert.Single(page.Value.Rows));
        Assert.Equal(RequestErrorKind.Validation, invalid.Error?.Kind);
        Assert.Same(invalid.Error, invalid.Map(value => value.Rows).Error);
    }

    /// <summary>Generated row commands commit with progress and scope every key.</summary>
    [Fact]
    public async Task ShouldCommitAndReadTypedRowsGivenSharedKeysAcrossProjectionScopes()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var database = await Database.OpenAsync();
        var tableName = database.Accounts + "_typed";
        var table = AccountTable(tableName, 0,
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
        var closedAt = new DateTimeOffset(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);
        var closed = new AccountRow(dollar, 25, closedAt);

        // Act
        AccountRow? staged;
        await using (var batch = await writer.BeginAsync(new ProjectionBatchContext(live, ProjectionCheckpoint.Start), ct))
        {
            await writer.PutAsync(batch.Writes!, new AccountRow(dollar, 1), ct);
            await writer.PutAsync(batch.Writes!, closed, ct);
            await writer.PutAsync(batch.Writes!, new AccountRow(euro, 75), ct);
            staged = await writer.GetStagedAsync(batch.Writes!, dollar, ct);
            await batch.CommitAsync(checkpoint, ct);
        }

        await using (var batch = await writer.BeginAsync(new ProjectionBatchContext(live, checkpoint), ct))
        {
            await writer.RemoveAsync(batch.Writes!, dollar, ct);
            await writer.PutAsync(batch.Writes!, new AccountRow(euro, 0), ct);
        }

        var rows = await reader.GetAsync(live, [dollar, euro, dollar, missing], ct);
        var one = await reader.GetAsync(live, dollar, ct);
        var projection = await reader.LoadCheckpointAsync(live, ct);
        var emptyCandidate = await reader.GetAsync(candidate, dollar, ct);
        var emptyOther = await reader.GetAsync(other, dollar, ct);
        await using (var batch = await writer.BeginAsync(new ProjectionBatchContext(live, checkpoint), ct))
        {
            await writer.RemoveAsync(batch.Writes!, dollar, ct);
            await batch.CommitAsync(new ProjectionCheckpoint(new EventCursor("2")), ct);
        }

        await using var foreignRead = await writer.StartReadAsync(ct);
        var foreignSession = await Record.ExceptionAsync(() => reader.GetAsync(foreignRead, live, dollar, ct).AsTask());

        // Assert
        Assert.IsType<ArgumentException>(foreignSession);
        Assert.Equal(closed, staged);
        Assert.Equal(closed, one);
        Assert.Contains(closed, rows);
        Assert.Contains(new AccountRow(euro, 75), rows);
        Assert.Equal(2, rows.Count);
        Assert.Equal(checkpoint, projection);
        Assert.Null(emptyCandidate);
        Assert.Null(emptyOther);
        Assert.Null(await reader.GetAsync(live, dollar, ct));
    }

    /// <summary>A grouped write and staged read see the same scoped rows and roll back with the checkpoint.</summary>
    [Fact]
    public async Task ShouldGroupTypedOperationsGivenAccountBatchWithRepeatedStoredKeys()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var database = await Database.OpenAsync();
        var tableName = database.Accounts + "_batch";
        var table = AccountTable(tableName, 0, numericBalance: true);
        await using var connection = await database.Source.OpenConnectionAsync(ct);
        await using var cleanup = new TypedTableCleanup(connection, tableName);
        await table.CreateSchemaAsync(connection, ct);
        await using var writer = new TypedAccountRepository(database.Persistence, table);
        await using var reader = new TypedAccountRepository(database.Persistence, table);
        var identity = Identity("typed-batch");
        var checkpoint = new ProjectionCheckpoint(new EventCursor("1"));
        var rows = Enumerable.Range(0, 256).SelectMany(i => new[]
        {
            new AccountRow(new AccountKey($"account-{i}", "USD"), i),
            new AccountRow(new AccountKey($"account-{i}", "EUR"), i)
        }).ToArray();
        var updated = rows[0] with { Balance = 7_500 };
        AccountKey[] keys = [.. rows.Select(row => row.Key), updated.Key, new("missing", "USD")];
        using var operation = new Activity("projection-batch-test").Start();
        var commands = 0;
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == CassieDiagnostics.ActivitySource.Name,
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            SampleUsingParentId = static (ref ActivityCreationOptions<string> _) => ActivitySamplingResult.AllData,
            ActivityStarted = activity =>
            {
                if (activity.OperationName == "cassie.query" && activity.ParentId == operation.Id)
                    Interlocked.Increment(ref commands);
            }
        };
        ActivitySource.AddActivityListener(listener);
        await using var batch = await writer.BeginAsync(new ProjectionBatchContext(identity, ProjectionCheckpoint.Start), ct);

        // Act
        var beforeCommands = Volatile.Read(ref commands);
        await writer.PutManyAsync(batch.Writes!, [.. rows, updated], ct);
        var staged = await writer.GetStagedManyAsync(batch.Writes!, keys, ct);
        var batchCommands = Volatile.Read(ref commands) - beforeCommands;
        var empty = await writer.GetStagedManyAsync(batch.Writes!, [], ct);
        var uncommitted = await reader.GetAsync(identity, updated.Key, ct);
        await batch.CommitAsync(checkpoint, ct);
        await batch.DisposeAsync();
        await using (var discarded = await writer.BeginAsync(new ProjectionBatchContext(identity, checkpoint), ct))
        {
            await writer.PutManyAsync(discarded.Writes!, [updated with { Balance = 0 }], ct);
        }

        // Assert
        Assert.InRange(batchCommands, 2, 13);
        Assert.Equal(512, staged.Count);
        Assert.Contains(staged, row => row.Key.Currency == "USD" && row.Balance == updated.Balance);
        Assert.Contains(staged, row => row.Key.Currency == "EUR" && row.Key.Account == updated.Key.Account && row.Balance == 0);
        Assert.Empty(empty);
        Assert.Null(uncommitted);
        Assert.Equal(updated, await reader.GetAsync(identity, updated.Key, ct));
        Assert.Equal(checkpoint, await reader.LoadCheckpointAsync(identity, ct));
    }

    /// <summary>Compound cursors continue through repeated sort values and bind to the same filter and scope.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldPageKeyedRowsGivenTiesAndScopedCursor(bool numericBalance)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var database = await Database.OpenAsync();
        var tableName = database.Accounts + "_page";
        var table = AccountTable(tableName, 100, numericBalance: numericBalance);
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
            await repository.PutAsync(batch.Writes!, dollar, ct);
            await repository.PutAsync(batch.Writes!, euro, ct);
            await repository.PutAsync(batch.Writes!, high, ct);
            await repository.PutAsync(batch.Writes!, new AccountRow(new AccountKey("excluded", "EUR"), 10), ct);
            await batch.CommitAsync(new ProjectionCheckpoint(new EventCursor("1")), ct);
        }

        // Act
        var first = (await repository.GetPageAsync(identity, Page(20), ct)).Value;
        await using (var batch = await repository.BeginAsync(
            new ProjectionBatchContext(identity, new ProjectionCheckpoint(new EventCursor("1"))), ct))
        {
            await repository.PutAsync(batch.Writes!, new AccountRow(new AccountKey("earlier", "USD"), 100), ct);
            await batch.CommitAsync(new ProjectionCheckpoint(new EventCursor("2")), ct);
        }

        var last = (await repository.GetPageAsync(identity, Page(20, first.NextCursor), ct)).Value;
        var empty = (await repository.GetPageAsync(identity, Page(101), ct)).Value;
        var foreign = await repository.GetPageAsync(other, Page(20, first.NextCursor), ct);
        var filter = await repository.GetPageAsync(identity, Page(21, first.NextCursor), ct);
        var malformed = await repository.GetPageAsync(identity, Page(20, "%"), ct);
        var limit = Record.Exception(() => new CassieProjectionPageOptions([new("account_id"), new("currency")], 0));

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
        Assert.Equal(RequestErrorKind.Validation, Assert.IsType<RequestError>(foreign.Error).Kind);
        Assert.Equal(RequestErrorKind.Validation, Assert.IsType<RequestError>(filter.Error).Kind);
        Assert.Equal(RequestErrorKind.Validation, Assert.IsType<RequestError>(malformed.Error).Kind);
        Assert.Equal("limit", Assert.IsType<ArgumentOutOfRangeException>(limit).ParamName);

        static CassieProjectionPageOptions Page(long minimum, string? cursor = null) =>
            new([new("balance", descending: true), new("account_id"), new("currency")], 2,
                cursor, includeTotal: true, filter: "balance >= @minimum",
                parameters: new Dictionary<string, object?>(StringComparer.Ordinal) { ["minimum"] = minimum });
    }

    static CassieProjectionTable<AccountRow, AccountKey> AccountTable(
        string name,
        long readAdjustment,
        IReadOnlyList<CassieProjectionIndex>? indexes = null,
        bool numericBalance = false
    )
    {
        var id = CassieProjectionColumn<AccountRow, AccountKey>.Create("account_id", CassieProjectionColumnType.Text,
            static row => row.Key.Account, static key => key.Account);
        var currency = CassieProjectionColumn<AccountRow, AccountKey>.Create("currency", CassieProjectionColumnType.Text,
            static row => row.Key.Currency, static key => key.Currency);
        var balance = numericBalance
            ? CassieProjectionColumn<AccountRow, AccountKey>.CreateMapped("balance", CassieProjectionColumnType.Numeric,
                static row => row.Balance, static value => value + 0.125m, stored => (long)stored + readAdjustment)
            : CassieProjectionColumn<AccountRow, AccountKey>.CreateMapped("balance", CassieProjectionColumnType.BigInt,
                static row => row.Balance, static value => value, stored => stored + readAdjustment);
        var closedAt = CassieProjectionColumn<AccountRow, AccountKey>.CreateMapped<DateTimeOffset?, long>(
            "closed_at", CassieProjectionColumnType.BigInt, static row => row.ClosedAt,
            static value => value!.Value.UtcTicks, static ticks => new DateTimeOffset(ticks, TimeSpan.Zero), nullable: true);
        return new CassieProjectionTable<AccountRow, AccountKey>(name, [balance, closedAt, currency, id], bindings =>
        {
            var readId = bindings.Read(id);
            var readCurrency = bindings.Read(currency);
            var readBalance = bindings.Read(balance);
            var readClosedAt = bindings.Read(closedAt);
            return row => new AccountRow(new AccountKey(readId(row), readCurrency(row)), readBalance(row), readClosedAt(row));
        }, indexes);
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

    sealed record AccountRow(AccountKey Key, long Balance, DateTimeOffset? ClosedAt = null);

    internal sealed record VersionedTypedRow(Guid Account, long Amount);

    internal sealed class TypedVersionProjector(VersionedTypedRepository repository) : IProjectorHandler<ValueChanged>
    {
        public async ValueTask<Result> HandleAsync(IProjectorContext<ValueChanged> context, CancellationToken ct)
        {
            await repository.SetAsync(context.Batch, new VersionedTypedRow(context.Trigger.Metadata.AggregateId.ToGuid(), context.Trigger.Value), ct);
            return Result.Success;
        }
    }

    internal sealed class VersionedTypedRepository(Database database, CheckpointIdentity identity, Action? onRead = null)
        : CassieProjectionStore(database.Persistence, new ProjectorIdentity(identity, ProjectionRebuildStrategy.InPlace),
            [database.VersionedAccounts], (schema, ct) => Table(database.VersionedAccounts).CreateSchemaAsync(schema, ct))
    {
        internal const long SchemaVersion = 1;

        readonly CassieProjectionTable<VersionedTypedRow, Guid> _table = Table(database.VersionedAccounts, onRead);

        static CassieProjectionTable<VersionedTypedRow, Guid> Table(string tableName, Action? onRead = null)
        {
            var account = CassieProjectionColumn<VersionedTypedRow, Guid>.Create(
                "account", CassieProjectionColumnType.Uuid, static row => row.Account, static key => key);
            var amount = CassieProjectionColumn<VersionedTypedRow, Guid>.Create(
                "amount", CassieProjectionColumnType.BigInt, static row => row.Amount);
            return new CassieProjectionTable<VersionedTypedRow, Guid>(tableName, [account, amount], bindings =>
            {
                var readAccount = bindings.Read(account);
                var readAmount = bindings.Read(amount);
                return row =>
                {
                    onRead?.Invoke();
                    return new VersionedTypedRow(readAccount(row), readAmount(row));
                };
            });
        }

        internal ValueTask SetAsync(ProjectionWriteBatch batch, VersionedTypedRow row, CancellationToken ct) => UpsertRowAsync(batch, _table, row, ct);

        internal ValueTask<Result<VersionedTypedRow?>> FindAsync(Guid account, CancellationToken ct) =>
            ReadVersionedRowAsync(_table, account, ct);

        internal ValueTask<Result<ProjectionSnapshot<VersionedTypedRow?>>> SnapshotAsync(Guid account, CancellationToken ct) =>
            ReadVersionedSnapshotAsync(_table, account, ct);

        internal ValueTask<Result<CassieProjectionPage<VersionedTypedRow>>> PageAsync(string? cursor, CancellationToken ct) =>
            ReadVersionedPageAsync(_table, new CassieProjectionPageOptions([new("account")], 10, cursor), ct);
    }

    sealed class TypedAccountRepository(
        CassieProjectionDatabase database,
        CassieProjectionTable<AccountRow, AccountKey> table
    ) : CassieProjectionStore(database, "AccountProjector")
    {
        internal ValueTask PutAsync(ProjectionWriteBatch batch, AccountRow row, CancellationToken ct) => UpsertRowAsync(batch, table, row, ct);

        internal ValueTask PutManyAsync(ProjectionWriteBatch batch, IReadOnlyCollection<AccountRow> rows, CancellationToken ct) => UpsertRowsAsync(batch, table, rows, ct);

        internal ValueTask RemoveAsync(ProjectionWriteBatch batch, AccountKey key, CancellationToken ct) => DeleteRowAsync(batch, table, key, ct);

        internal async ValueTask<Result<CassieProjectionPage<AccountRow>>> GetPageAsync(
            CheckpointIdentity identity,
            CassieProjectionPageOptions options,
            CancellationToken ct
        )
        {
            await using var read = await OpenReadAsync(ct);
            return await ReadPageAsync(read, table, identity, options, ct);
        }

        internal ValueTask<AccountRow?> GetStagedAsync(ProjectionWriteBatch batch, AccountKey key, CancellationToken ct) => ReadStagedRowAsync(batch, table, key, ct);

        internal ValueTask<IReadOnlyList<AccountRow>> GetStagedManyAsync(ProjectionWriteBatch batch, IReadOnlyCollection<AccountKey> keys, CancellationToken ct) =>
            ReadStagedRowsAsync(batch, table, keys, ct);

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
