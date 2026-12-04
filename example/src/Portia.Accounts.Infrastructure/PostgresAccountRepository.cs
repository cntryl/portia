using System.Data;
using System.Data.Common;
using Npgsql;

namespace Portia.Accounts;

/// <summary>Stores the Accounts balance and its checkpoint in one PostgreSQL transaction.</summary>
public sealed class PostgresAccountRepository(DbDataSource source)
    : RelationalProjectionStore(source, AccountFeature.ProjectorName, IsolationLevel.ReadCommitted),
        IAccountProjectionView, IAccountProjectionRepository
{
    const string CheckpointTable = "accounts_balance_checkpoint";

    /// <summary>Creates the balance and progress tables for the example application.</summary>
    public static async ValueTask InitializeAsync(DbDataSource source, CancellationToken ct)
    {
        await using var connection = await source.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct).ConfigureAwait(false);
        // Serialize schema creation when workers start together.
        await using var command = Command(connection, transaction, """
            SELECT pg_advisory_xact_lock(671224336077918513);
            CREATE TABLE IF NOT EXISTS accounts_balance_checkpoint (
                pattern text NOT NULL,
                generation text NOT NULL,
                cursor text NOT NULL,
                PRIMARY KEY (pattern, generation)
            );
            CREATE TABLE IF NOT EXISTS accounts_balance_source (
                pattern text NOT NULL,
                generation text NOT NULL,
                event text NOT NULL,
                PRIMARY KEY (pattern, generation)
            );
            CREATE TABLE IF NOT EXISTS accounts_balance (
                pattern text NOT NULL,
                generation text NOT NULL,
                account_id uuid NOT NULL,
                balance_cents bigint NOT NULL,
                PRIMARY KEY (pattern, generation, account_id)
            );
            """);
        _ = await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Reads the account and its checkpoint from one committed projection snapshot.</summary>
    public async ValueTask<Result<AccountProjectionSnapshot>> ReadAsync(
        CheckpointIdentity identity,
        Uuid account,
        CancellationToken ct
    )
    {
        try
        {
            await using var connection = await DataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var command = Command(connection, null, $"""
                SELECT (SELECT cursor FROM {CheckpointTable} WHERE pattern = @pattern AND generation = @generation),
                       (SELECT balance_cents FROM accounts_balance
                        WHERE pattern = @pattern AND generation = @generation AND account_id = @account),
                       (SELECT event FROM accounts_balance_source WHERE pattern = @pattern AND generation = @generation)
                """, ("pattern", identity.Pattern.ToString()), ("generation", identity.RebuildId ?? ""), ("account", account.ToGuid()));
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            _ = await reader.ReadAsync(ct).ConfigureAwait(false);
            var checkpoint = reader.IsDBNull(0) ? ProjectionCheckpoint.Start : Decode(reader.GetValue(0));
            var balance = reader.IsDBNull(1) ? null : new AccountReadModel(account, reader.GetInt64(1));
            var proof = reader.IsDBNull(2) ? null : DecodeSource(reader.GetString(2));
            return new AccountProjectionSnapshot(checkpoint, balance, proof);
        }
        catch (PostgresException error) when (error.SqlState == PostgresErrorCodes.UndefinedTable)
        {
            return RequestError.Unavailable("The selected balance projection has not been initialized.");
        }
        catch (DbException error) when (error.IsTransient)
        {
            return RequestError.Unavailable("The balance database is temporarily unavailable.");
        }
        catch (TimeoutException)
        {
            return RequestError.Unavailable("Reading the balance projection timed out.");
        }
    }

    /// <inheritdoc />
    public async ValueTask<AccountReadModel?> GetForUpdateAsync(Uuid accountId, CancellationToken ct)
    {
        var identity = BatchIdentity;
        var cents = await QueryBatchAsync("""
            SELECT balance_cents FROM accounts_balance
            WHERE pattern = @pattern AND generation = @generation AND account_id = @account
            """, [("pattern", identity.Pattern.ToString()), ("generation", identity.RebuildId ?? ""), ("account", accountId.ToGuid())],
            ReadBalanceAsync, ct).ConfigureAwait(false);
        return cents is { } value ? new AccountReadModel(accountId, value) : null;
    }

    static async ValueTask<long?> ReadBalanceAsync(DbDataReader reader, CancellationToken ct) =>
        await reader.ReadAsync(ct).ConfigureAwait(false) ? reader.GetInt64(0) : null;

    /// <inheritdoc />
    public ValueTask<(ProjectionCheckpoint Checkpoint, AccountProjectionSource? Source)> GetProgressAsync(
        CheckpointIdentity identity,
        CancellationToken ct
    ) =>
        QueryBatchAsync($"""
            SELECT checkpoint.cursor, source.event
            FROM {CheckpointTable} AS checkpoint
            LEFT JOIN accounts_balance_source AS source USING (pattern, generation)
            WHERE checkpoint.pattern = @pattern AND checkpoint.generation = @generation
            """, [("pattern", identity.Pattern.ToString()), ("generation", identity.RebuildId ?? "")],
            static async (reader, token) => await reader.ReadAsync(token).ConfigureAwait(false)
                ? (Decode(reader.GetValue(0)), reader.IsDBNull(1) ? null : DecodeSource(reader.GetString(1)))
                : (ProjectionCheckpoint.Start, null), ct);

    static AccountProjectionSource? DecodeSource(string json) =>
        JsonSerializer.Deserialize(json, AccountsJsonContext.Default.AccountProjectionSource);

    /// <inheritdoc />
    public async ValueTask SaveAsync(AccountReadModel account, AccountProjectionSource source, CancellationToken ct)
    {
        var identity = BatchIdentity;
        var pattern = identity.Pattern.ToString();
        var generation = identity.RebuildId ?? "";
        _ = await ExecuteBatchAsync("""
            INSERT INTO accounts_balance (pattern, generation, account_id, balance_cents)
            VALUES (@pattern, @generation, @account, @balance)
            ON CONFLICT (pattern, generation, account_id) DO UPDATE SET balance_cents = EXCLUDED.balance_cents;
            INSERT INTO accounts_balance_source (pattern, generation, event)
            VALUES (@pattern, @generation, @event)
            ON CONFLICT (pattern, generation) DO UPDATE SET event = EXCLUDED.event
            """, [("pattern", pattern), ("generation", generation), ("account", account.AccountId.ToGuid()),
            ("balance", account.BalanceCents), ("event", JsonSerializer.Serialize(source, AccountsJsonContext.Default.AccountProjectionSource))],
            ct).ConfigureAwait(false);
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
