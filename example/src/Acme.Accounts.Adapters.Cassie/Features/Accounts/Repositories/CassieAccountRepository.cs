using System.Collections.Generic;
using System.Linq;

namespace Acme.Accounts.Adapters.Cassie.Features.Accounts.Repositories;

/// <summary>Stores the typed Accounts read model and evidence in a versioned Cassie projection.</summary>
public sealed class CassieAccountRepository : CassieProjectionStore,
    IAccountProjectionView, IAccountProjectionRepository, IAccountBalanceDirectory
{
    /// <summary>The deployed Accounts balance schema version.</summary>
    public const long SchemaVersion = 1;

    const string TableName = "account_ledger_balances";
    static readonly CassieProjectionTable<AccountProjectionEntry, Uuid> Balances = CreateTable();
    static readonly CassieProjectionPageOrder[] BalanceOrder = [new("balance_cents", descending: true), new("account_id")];

    /// <summary>Creates the account repository for its deployed balance schema.</summary>
    /// <param name="database">The Cassie projection database.</param>
    /// <param name="identity">The bound Accounts balance projection identity.</param>
    public CassieAccountRepository(CassieProjectionDatabase database, CheckpointIdentity identity)
        : this(database, identity, SchemaVersion)
    {
    }

    internal CassieAccountRepository(CassieProjectionDatabase database, CheckpointIdentity identity, long declaredVersion)
        : base(database, identity, declaredVersion, [TableName], PrepareAsync)
    {
    }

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

    ValueTask<Result<ProjectionSnapshot<AccountProjectionEntry?>>> IAccountProjectionView.ReadAsync(
        CheckpointIdentity identity,
        Uuid account,
        CancellationToken ct
    )
    {
        RequireIdentity(identity);
        return ReadVersionedSnapshotAsync(Balances, account, ct);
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

    /// <inheritdoc />
    public async ValueTask<Result<Page<AccountReadModel>>> ReadPageAsync(
        TenantId tenant,
        PageRequest page,
        DecimalString? minimumBalanceCents,
        CancellationToken ct
    )
    {
        if (VersionedIdentity.Pattern.Realm != tenant.Value)
            return RequestError.Validation("The selected projection does not serve this tenant.");

        var options = minimumBalanceCents is { } minimum
            ? new CassieProjectionPageOptions(BalanceOrder, page, "balance_cents >= @minimum",
                new Dictionary<string, object?> { ["minimum"] = minimum.Value })
            : new CassieProjectionPageOptions(BalanceOrder, page);
        var result = await ReadVersionedPageAsync(Balances, options, ct).ConfigureAwait(false);
        return result.Map(static rows => rows.ToPage(static row => row.Balance));
    }

    void RequireIdentity(CheckpointIdentity identity)
    {
        if (identity != VersionedIdentity)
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
