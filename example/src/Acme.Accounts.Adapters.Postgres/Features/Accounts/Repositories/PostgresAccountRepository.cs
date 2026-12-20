using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Linq;
using Npgsql;

namespace Acme.Accounts.Adapters.Postgres.Features.Accounts.Repositories;

/// <summary>Stores the Accounts balance and its checkpoint in one PostgreSQL transaction.</summary>
public sealed partial class PostgresAccountRepository
    : RelationalProjectionStore, IAccountProjectionView, IAccountProjectionRepository, IProjectionSourceStore,
        IVersionedProjectionStore
{
    const string CheckpointTable = "account_ledger_checkpoint";
    readonly ProjectorIdentity _declaration;

    /// <summary>Creates a repository for the original balance projection or a declared versioned generation.</summary>
    public PostgresAccountRepository(DbDataSource source, ProjectorIdentity? declaration = null)
        : base(source, AccountsPortiaExtensions.BalanceProjection.Name, IsolationLevel.ReadCommitted)
    {
        _declaration = declaration ?? AccountsPortiaExtensions.BalanceProjection;

        if (_declaration.Name != AccountsPortiaExtensions.BalanceProjection.Name ||
            _declaration.RebuildStrategy is { } strategy && strategy != ProjectionRebuildStrategy.SideBySide)
        {
            throw new ArgumentException("The PostgreSQL Accounts store requires the balance projector and side-by-side rebuilding.",
                nameof(declaration));
        }
    }

    /// <summary>Creates the balance and progress tables for the example application.</summary>
    public static async ValueTask InitializeAsync(DbDataSource source, CancellationToken ct)
    {
        await using var connection = await source.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct).ConfigureAwait(false);
        // Serialize schema creation when workers start together.
        await using var command = Command(connection, transaction, """
            SELECT pg_advisory_xact_lock(671224336077918513);
            CREATE TABLE IF NOT EXISTS account_ledger_projection (
                pattern text PRIMARY KEY,
                latest_generation bigint CHECK (latest_generation > 0),
                active_generation bigint CHECK (active_generation > 0),
                CHECK (active_generation IS NULL OR (latest_generation IS NOT NULL AND latest_generation >= active_generation))
            );
            CREATE TABLE IF NOT EXISTS account_ledger_projection_generation (
                pattern text NOT NULL REFERENCES account_ledger_projection (pattern),
                generation bigint NOT NULL CHECK (generation > 0),
                model_version bigint NOT NULL CHECK (model_version > 0),
                predecessor bigint CHECK (predecessor < generation),
                target text NOT NULL,
                target_source text,
                owner text NOT NULL,
                fence bigint NOT NULL CHECK (fence > 0),
                PRIMARY KEY (pattern, generation),
                CHECK ((target = '') = (target_source IS NULL))
            );
            CREATE TABLE IF NOT EXISTS account_ledger_checkpoint (
                pattern text NOT NULL,
                generation text NOT NULL,
                cursor text NOT NULL,
                PRIMARY KEY (pattern, generation)
            );
            CREATE TABLE IF NOT EXISTS account_ledger_source (
                pattern text NOT NULL,
                generation text NOT NULL,
                event text NOT NULL,
                PRIMARY KEY (pattern, generation)
            );
            CREATE TABLE IF NOT EXISTS account_ledger_balance (
                pattern text NOT NULL,
                generation text NOT NULL,
                account_id uuid NOT NULL,
                balance_cents numeric(29,0) NOT NULL,
                PRIMARY KEY (pattern, generation, account_id)
            );
            CREATE TABLE IF NOT EXISTS account_ledger_history (
                pattern text NOT NULL,
                generation text NOT NULL,
                account_id uuid NOT NULL,
                history text NOT NULL,
                PRIMARY KEY (pattern, generation, account_id)
            );
            """);
        _ = await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Reads the account and its checkpoint from one committed projection snapshot.</summary>
    public ValueTask<Result<ProjectionSnapshot<AccountProjectionEntry?>>> ReadAsync(
        CheckpointIdentity identity,
        Uuid account,
        CancellationToken ct
    ) => ReadPinnedAsync<ProjectionSnapshot<AccountProjectionEntry?>>(identity,
        (connection, transaction, pinned, token) => ReadSnapshotAsync(connection, transaction, pinned, account, token), ct);

    /// <summary>Inspects an exact generation without following the active pointer.</summary>
    public async ValueTask<Result<ProjectionSnapshot<AccountProjectionEntry?>>> ReadGenerationAsync(
        CheckpointIdentity identity,
        Uuid account,
        CancellationToken ct
    )
    {
        EnsureReadablePattern(identity);

        try
        {
            await using var connection = await DataSource.OpenConnectionAsync(ct).ConfigureAwait(false);

            if (identity.Version is not { } generation)
                return await ReadSnapshotAsync(connection, null, identity, account, ct).ConfigureAwait(false);

            await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct).ConfigureAwait(false);
            var build = await ReadBuildAsync(transaction, identity.Pattern.ToString(), generation, ct).ConfigureAwait(false);

            return build is { } prepared && prepared.ModelVersion == _declaration.ModelVersion
                ? await ReadSnapshotAsync(connection, transaction, identity, account, ct).ConfigureAwait(false)
                : RequestError.Unavailable("The requested PostgreSQL generation is not compatible with this reader.");
        }
        catch (Exception error) when (IsReadFailure(error))
        {
            ct.ThrowIfCancellationRequested();
            return ReadUnavailable(error);
        }
    }

    /// <summary>Reads the balance and its account history from one PostgreSQL snapshot.</summary>
    public ValueTask<Result<AccountProjectionEntry?>> ReadBalanceAsync(
        CheckpointIdentity identity,
        Uuid account,
        CancellationToken ct
    ) => ReadPinnedAsync<AccountProjectionEntry?>(identity, async (connection, transaction, pinned, token) =>
    {
        await using var command = Command(connection, transaction, """
            SELECT balance.balance_cents, history.history
            FROM account_ledger_balance AS balance
            LEFT JOIN account_ledger_history AS history USING (pattern, generation, account_id)
            WHERE balance.pattern = @pattern AND balance.generation = @generation AND balance.account_id = @account
            """, ("pattern", pinned.Pattern.ToString()), ("generation", pinned.RebuildId ?? ""), ("account", account.ToGuid()));
        await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);

        if (!await reader.ReadAsync(token).ConfigureAwait(false))
            return Result<AccountProjectionEntry?>.Success(null);

        return !reader.IsDBNull(1) && DecodeHistory(reader.GetString(1)) is { } history
            ? new AccountProjectionEntry(new AccountReadModel(account, reader.GetDecimal(0)), history)
            : RequestError.Unavailable("The balance projection is missing account history.");
    }, ct);

    static async ValueTask<Result<ProjectionSnapshot<AccountProjectionEntry?>>> ReadSnapshotAsync(
        DbConnection connection,
        DbTransaction? transaction,
        CheckpointIdentity identity,
        Uuid account,
        CancellationToken ct
    )
    {
        await using var command = Command(connection, transaction, $"""
            SELECT (SELECT cursor FROM {CheckpointTable} WHERE pattern = @pattern AND generation = @generation),
                   (SELECT balance_cents FROM account_ledger_balance
                    WHERE pattern = @pattern AND generation = @generation AND account_id = @account),
                   (SELECT event FROM account_ledger_source WHERE pattern = @pattern AND generation = @generation),
                   (SELECT history FROM account_ledger_history
                    WHERE pattern = @pattern AND generation = @generation AND account_id = @account)
            """, ("pattern", identity.Pattern.ToString()), ("generation", identity.RebuildId ?? ""), ("account", account.ToGuid()));
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        _ = await reader.ReadAsync(ct).ConfigureAwait(false);
        var checkpoint = reader.IsDBNull(0) ? ProjectionCheckpoint.Start : Decode(reader.GetValue(0));
        var proof = reader.IsDBNull(2) ? null : DecodeSource(reader.GetString(2));

        if (reader.IsDBNull(1))
            return new ProjectionSnapshot<AccountProjectionEntry?>(null, identity, checkpoint, proof);

        var history = reader.IsDBNull(3) ? null : DecodeHistory(reader.GetString(3));

        if (history is null)
            return RequestError.Unavailable("The balance projection is missing account history.");

        var entry = new AccountProjectionEntry(new AccountReadModel(account, reader.GetDecimal(1)), history);
        return new ProjectionSnapshot<AccountProjectionEntry?>(entry, identity, checkpoint, proof);
    }

    static bool IsReadFailure(Exception error) =>
        error is PostgresException { SqlState: PostgresErrorCodes.UndefinedTable } or DbException { IsTransient: true } or TimeoutException;

    static RequestError ReadUnavailable(Exception error) => error switch
    {
        PostgresException { SqlState: PostgresErrorCodes.UndefinedTable } =>
            RequestError.Unavailable("The selected balance projection has not been initialized."),
        TimeoutException => RequestError.Unavailable("Reading the balance projection timed out."),
        _ => RequestError.Unavailable("The balance database is temporarily unavailable.")
    };

    /// <inheritdoc />
    public ValueTask<(AccountReadModel? Balance, AccountProjectionHistory? History)> GetForUpdateAsync(
        ProjectionWriteBatch batch,
        Uuid accountId,
        CancellationToken ct
    )
    {
        var identity = batch.Identity;
        return QueryBatchAsync(batch, """
            SELECT balance.balance_cents, history.history FROM account_ledger_balance AS balance
            LEFT JOIN account_ledger_history AS history USING (pattern, generation, account_id)
            WHERE balance.pattern = @pattern AND balance.generation = @generation AND balance.account_id = @account
            """, [("pattern", identity.Pattern.ToString()), ("generation", identity.RebuildId ?? ""), ("account", accountId.ToGuid())],
            async (reader, token) => await reader.ReadAsync(token).ConfigureAwait(false)
                ? (new AccountReadModel(accountId, reader.GetDecimal(0)), reader.IsDBNull(1) ? null : DecodeHistory(reader.GetString(1)))
                : (null, null), ct);
    }

    /// <inheritdoc />
    public async ValueTask<DomainEventPosition?> ReadCheckpointSourceAsync(
        ProjectionBatchContext context,
        CancellationToken ct
    )
    {
        var identity = context.Identity;
        await using var connection = await DataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
        var (checkpoint, evidence) = await ReadProgressAsync(connection, null, identity, ct).ConfigureAwait(false);

        if (checkpoint != context.Checkpoint)
            throw new ProjectionConcurrencyException("The account projection checkpoint changed. Reload progress before replay.");

        return evidence;
    }

    static async ValueTask<(ProjectionCheckpoint Checkpoint, DomainEventPosition? Evidence)> ReadProgressAsync(
        DbConnection connection,
        DbTransaction? transaction,
        CheckpointIdentity identity,
        CancellationToken ct
    )
    {
        await using var command = Command(connection, transaction, $"""
            SELECT checkpoint.cursor, source.event
            FROM {CheckpointTable} AS checkpoint
            LEFT JOIN account_ledger_source AS source USING (pattern, generation)
            WHERE checkpoint.pattern = @pattern AND checkpoint.generation = @generation
            """, ("pattern", identity.Pattern.ToString()), ("generation", identity.RebuildId ?? ""));
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);

        return await reader.ReadAsync(ct).ConfigureAwait(false)
            ? (Decode(reader.GetValue(0)), reader.IsDBNull(1) ? null : DecodeSource(reader.GetString(1)))
            : (ProjectionCheckpoint.Start, null);
    }

    static DomainEventPosition? DecodeSource(string json) =>
        JsonSerializer.Deserialize(json, AccountsJsonContext.Default.DomainEventPosition);

    static AccountProjectionHistory? DecodeHistory(string json) =>
        JsonSerializer.Deserialize(json, AccountsJsonContext.Default.AccountProjectionHistory);

    /// <inheritdoc />
    public async ValueTask StageCheckpointSourceAsync(ProjectionWriteBatch batch, DomainEventPosition source, CancellationToken ct)
    {
        var identity = batch.Identity;
        _ = await ExecuteBatchAsync(batch, """
            INSERT INTO account_ledger_source (pattern, generation, event)
            VALUES (@pattern, @generation, @event)
            ON CONFLICT (pattern, generation) DO UPDATE SET event = EXCLUDED.event
            """, [("pattern", identity.Pattern.ToString()), ("generation", identity.RebuildId ?? ""),
                ("event", JsonSerializer.Serialize(source, AccountsJsonContext.Default.DomainEventPosition))],
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask SaveAsync(ProjectionWriteBatch batch, AccountReadModel account, AccountProjectionHistory history, CancellationToken ct)
    {
        var identity = batch.Identity;
        var pattern = identity.Pattern.ToString();
        var generation = identity.RebuildId ?? "";
        _ = await ExecuteBatchAsync(batch, """
            INSERT INTO account_ledger_balance (pattern, generation, account_id, balance_cents)
            VALUES (@pattern, @generation, @account, @balance)
            ON CONFLICT (pattern, generation, account_id) DO UPDATE SET balance_cents = EXCLUDED.balance_cents;
            INSERT INTO account_ledger_history (pattern, generation, account_id, history)
            VALUES (@pattern, @generation, @account, @history)
            ON CONFLICT (pattern, generation, account_id) DO UPDATE SET history = EXCLUDED.history
            """, [("pattern", pattern), ("generation", generation), ("account", account.AccountId.ToGuid()),
                ("balance", account.BalanceCents), ("history", JsonSerializer.Serialize(history, AccountsJsonContext.Default.AccountProjectionHistory))],
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public ValueTask<Dictionary<Uuid, AccountProjectionEntry>> LoadBatchAsync(ProjectionWriteBatch batch, IReadOnlySet<Uuid> accountIds, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(accountIds.Count, IAccountProjectionRepository.MaxBatchSize);
        var identity = batch.Identity;
        return QueryBatchAsync(batch, """
            SELECT balance.account_id, balance.balance_cents, history.history
            FROM account_ledger_balance AS balance
            JOIN account_ledger_history AS history USING (pattern, generation, account_id)
            WHERE balance.pattern = @pattern AND balance.generation = @generation AND balance.account_id = ANY(@accounts)
            """, [("pattern", identity.Pattern.ToString()), ("generation", identity.RebuildId ?? ""),
                ("accounts", accountIds.Select(static id => id.ToGuid()).ToArray())],
            async (reader, token) =>
            {
                var loaded = new Dictionary<Uuid, AccountProjectionEntry>(accountIds.Count);

                while (await reader.ReadAsync(token).ConfigureAwait(false))
                {
                    var id = Uuid.FromGuid(reader.GetGuid(0));

                    if (DecodeHistory(reader.GetString(2)) is { } history)
                        loaded.Add(id, new AccountProjectionEntry(new AccountReadModel(id, reader.GetDecimal(1)), history));
                }

                return loaded;
            }, ct);
    }

    /// <inheritdoc />
    public async ValueTask SaveBatchAsync(ProjectionWriteBatch batch, IReadOnlyCollection<AccountProjectionEntry> updates, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(updates.Count, IAccountProjectionRepository.MaxBatchSize);
        var identity = batch.Identity;
        var accounts = new Guid[updates.Count];
        var balances = new decimal[updates.Count];
        var histories = new string[updates.Count];
        var index = 0;

        foreach (var entry in updates)
        {
            accounts[index] = entry.Balance.AccountId.ToGuid();
            balances[index] = entry.Balance.BalanceCents;
            histories[index] = JsonSerializer.Serialize(entry.History, AccountsJsonContext.Default.AccountProjectionHistory);
            index++;
        }

        _ = await ExecuteBatchAsync(batch, """
            WITH staged AS (
                SELECT * FROM unnest(@accounts, @balances, @histories) AS model(account_id, balance_cents, history)
            ), upsert_balances AS (
                INSERT INTO account_ledger_balance (pattern, generation, account_id, balance_cents)
                SELECT @pattern, @generation, account_id, balance_cents FROM staged
                ON CONFLICT (pattern, generation, account_id) DO UPDATE SET balance_cents = EXCLUDED.balance_cents
            )
            INSERT INTO account_ledger_history (pattern, generation, account_id, history)
            SELECT @pattern, @generation, account_id, history FROM staged
            ON CONFLICT (pattern, generation, account_id) DO UPDATE SET history = EXCLUDED.history
            """, [("pattern", identity.Pattern.ToString()), ("generation", identity.RebuildId ?? ""), ("accounts", accounts),
                ("balances", balances), ("histories", histories)], ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    protected override async ValueTask<ProjectionCheckpoint> ReadCheckpointAsync(
        DbConnection connection,
        CheckpointIdentity identity,
        CancellationToken ct
    )
    {
        await using var command = Command(connection, null, $"""
            SELECT cursor FROM {CheckpointTable} WHERE pattern = @pattern AND generation = @generation
            """, ("pattern", identity.Pattern.ToString()), ("generation", identity.RebuildId ?? ""));
        return Decode(await command.ExecuteScalarAsync(ct).ConfigureAwait(false));
    }

    /// <inheritdoc />
    protected override async ValueTask<ProjectionCheckpoint> LockCheckpointAsync(
        DbTransaction transaction,
        CheckpointIdentity identity,
        CancellationToken ct
    )
    {
        var connection = transaction.Connection!;

        if (identity.Version.HasValue || _declaration.ModelVersion.HasValue)
            await LockGenerationForWriteAsync(transaction, identity, ct).ConfigureAwait(false);

        var pattern = identity.Pattern.ToString();
        var generation = identity.RebuildId ?? "";
        await using var insert = Command(connection, transaction, $"""
            INSERT INTO {CheckpointTable} (pattern, generation, cursor)
            VALUES (@pattern, @generation, '') ON CONFLICT (pattern, generation) DO NOTHING
            """, ("pattern", pattern), ("generation", generation));
        _ = await insert.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

        await using var read = Command(connection, transaction, $"""
            SELECT cursor FROM {CheckpointTable} WHERE pattern = @pattern AND generation = @generation FOR UPDATE
            """, ("pattern", pattern), ("generation", generation));
        var cursor = await read.ExecuteScalarAsync(ct).ConfigureAwait(false)
            ?? throw new ProjectionConcurrencyException("The account projection checkpoint could not be locked.");
        return Decode(cursor);
    }

    /// <inheritdoc />
    protected override async ValueTask<bool> WriteCheckpointAsync(
        DbTransaction transaction,
        CheckpointIdentity identity,
        ProjectionCheckpoint checkpoint,
        CancellationToken ct
    )
    {
        await using var command = Command(transaction.Connection!, transaction, $"""
            UPDATE {CheckpointTable} SET cursor = @cursor WHERE pattern = @pattern AND generation = @generation
            """, ("cursor", checkpoint.Cursor.Value ?? ""), ("pattern", identity.Pattern.ToString()), ("generation", identity.RebuildId ?? ""));
        return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1;
    }

    static ProjectionCheckpoint Decode(object? value) => value switch
    {
        null or "" => ProjectionCheckpoint.Start,
        string cursor => new ProjectionCheckpoint(new EventCursor(cursor)),
        _ => throw new NotSupportedException("The account projection checkpoint cursor column must contain a text value.")
    };

    static DbCommand Command(DbConnection connection, DbTransaction? transaction, string sql, params (string Name, object Value)[] parameters)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;

        foreach (var (name, value) in parameters)
        {
            var parameter = command.CreateParameter();
            parameter.ParameterName = name;
            parameter.Value = value;
            _ = command.Parameters.Add(parameter);
        }

        return command;
    }
}
