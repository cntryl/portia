using System.Collections.Generic;
using System.Linq;

namespace Portia.Accounts.Host.Persistence;

/// <summary>Stores the typed Accounts read model and evidence in a versioned Cassie projection.</summary>
public sealed class CassieAccountRepository(CassieProjectionDatabase database, EventStreamPattern pattern)
    : CassieProjectionRepository(database, ProjectionVersion, [TableName], PrepareAsync, pattern),
        ICassieVersionedProjectionRepository, IAccountProjectionView, IAccountProjectionRepository
{
    const string TableName = "account_ledger_balances";
    static readonly CassieProjectionTable<AccountProjectionEntry, Uuid> Balances = CreateTable();
    readonly CheckpointIdentity _identity = CheckpointIdentity.ForVersion(ProjectionVersion.ComponentName, pattern, ProjectionVersion.Version);

    /// <inheritdoc />
    public static CassieProjectionVersion ProjectionVersion { get; } = new(AccountsPortiaExtensions.ProjectorName, 1);

    /// <inheritdoc />
    public async ValueTask<(AccountReadModel? Balance, AccountProjectionHistory? History)> GetForUpdateAsync(
        Uuid accountId,
        CancellationToken ct
    )
    {
        var row = await ReadStagedRowAsync(Balances, accountId, ct).ConfigureAwait(false);
        return (row?.Balance, row?.History);
    }

    /// <inheritdoc />
    public ValueTask SaveAsync(AccountReadModel account, AccountProjectionHistory history, CancellationToken ct) =>
        UpsertRowAsync(Balances, new AccountProjectionEntry(account, history), ct);

    /// <inheritdoc />
    public async ValueTask<Dictionary<Uuid, AccountProjectionEntry>> LoadBatchAsync(IReadOnlySet<Uuid> accountIds, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(accountIds.Count, IAccountProjectionRepository.MaxBatchSize);
        var rows = await ReadStagedRowsAsync(Balances, accountIds, ct).ConfigureAwait(false);
        return rows.ToDictionary(static row => row.Balance.AccountId);
    }

    /// <inheritdoc />
    public ValueTask SaveBatchAsync(IReadOnlyCollection<AccountProjectionEntry> updates, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(updates.Count, IAccountProjectionRepository.MaxBatchSize);
        return UpsertRowsAsync(Balances, updates, ct);
    }

    async ValueTask<Result<AccountProjectionSnapshot>> IAccountProjectionView.ReadAsync(
        CheckpointIdentity identity,
        Uuid account,
        CancellationToken ct
    )
    {
        RequireIdentity(identity);
        var captured = await ReadVersionedSnapshotAsync(Balances, account, ct).ConfigureAwait(false);
        return captured.Map(static snapshot => new AccountProjectionSnapshot(snapshot.Checkpoint,
            snapshot.Model?.Balance, snapshot.Source, snapshot.Model?.History));
    }

    ValueTask<Result<AccountProjectionEntry?>> IAccountProjectionView.ReadBalanceAsync(
        CheckpointIdentity identity,
        Uuid account,
        CancellationToken ct
    )
    {
        RequireIdentity(identity);
        return ReadVersionedRowAsync(Balances, account, ct);
    }

    /// <summary>Lists balances in descending order with a stable account ID tie breaker.</summary>
    public async ValueTask<Result<CassieProjectionPage<AccountReadModel>>> ListBalancesAsync(
        int limit,
        string? cursor = null,
        CancellationToken ct = default
    )
    {
        var page = await ReadVersionedPageAsync(Balances,
            new CassieProjectionPageOptions([new("balance_cents", descending: true), new("account_id")], limit, cursor), ct)
            .ConfigureAwait(false);
        return page.Map(static result => new CassieProjectionPage<AccountReadModel>(
            result.Rows.Select(static row => row.Balance).ToArray(), result.NextCursor, result.Total));
    }

    void RequireIdentity(CheckpointIdentity identity)
    {
        if (identity != _identity)
            throw new ArgumentException("Use the configured Accounts projection identity.", nameof(identity));
    }

    static ValueTask PrepareAsync(CassieProjectionSchema schema, CancellationToken ct) => schema.CreateTableAsync(Balances, ct);

    static CassieProjectionTable<AccountProjectionEntry, Uuid> CreateTable()
    {
        var account = CassieProjectionColumn<AccountProjectionEntry, Uuid>.CreateMapped(
            "account_id", CassieProjectionColumnType.Uuid, static row => row.Balance.AccountId,
            static id => id.ToGuid(), static id => Uuid.FromGuid(id), static id => id);
        var balance = CassieProjectionColumn<AccountProjectionEntry, Uuid>.Create(
            "balance_cents", CassieProjectionColumnType.Numeric, static row => row.Balance.BalanceCents);
        var history = CassieProjectionColumn<AccountProjectionEntry, Uuid>.CreateMapped(
            "history", CassieProjectionColumnType.Text, static row => row.History,
            static value => JsonSerializer.Serialize(value, AccountsJsonContext.Default.AccountProjectionHistory),
            static value => JsonSerializer.Deserialize(value, AccountsJsonContext.Default.AccountProjectionHistory)
                ?? throw new JsonException("The stored account history is missing."));
        return new(TableName, [account, balance, history], bindings =>
        {
            var readAccount = bindings.Read(account);
            var readBalance = bindings.Read(balance);
            var readHistory = bindings.Read(history);
            return row => new AccountProjectionEntry(new AccountReadModel(readAccount(row), readBalance(row)), readHistory(row));
        });
    }
}
