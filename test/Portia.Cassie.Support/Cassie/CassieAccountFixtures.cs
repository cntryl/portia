// These fixtures deliberately bind a concrete projection store to exercise the store contract itself.
#pragma warning disable PORTIA112

using System.Data;
using System.Globalization;
using Cntryl.Cassie.Commands;
using Cntryl.Cassie.Connection;

namespace Cntryl.Portia;

/// <summary>
///     Account projector, repository and database fixtures over a real Cassie server, shared by the Cassie
///     integration tests and the operational journey and fixture tests that project through them.
/// </summary>
public static class CassieAccountFixtures
{
    public sealed class FailurePlan(RequestError error)
    {
        int _attempts;
        public int Attempts => Volatile.Read(ref _attempts);
        public RequestError? TakeError() => Interlocked.Increment(ref _attempts) == 1 ? error : null;
    }

    public sealed record AccountReadModel(string AccountId, long BalanceCents);

    public sealed class AccountProjector(
        AccountRepository accounts,
        FailurePlan? failures = null)
        : IProjectorHandler<ValueChanged>,
            IProjectorHandler<ValueIncremented>
    {
        public async ValueTask<Result> HandleAsync(IProjectorContext<ValueChanged> context, CancellationToken ct)
        {
            await accounts.AddAsync(context.Batch, context.Trigger.Metadata.AggregateId.ToString(), context.Trigger.Value, ct);
            return Result.Success;
        }

        public async ValueTask<Result> HandleAsync(IProjectorContext<ValueIncremented> context, CancellationToken ct)
        {
            await accounts.AddAsync(context.Batch, context.Trigger.Metadata.AggregateId.ToString(), context.Trigger.Amount, ct);
            var failure = failures?.TakeError();
            return failure is null ? Result.Success : Result.Failure(failure);
        }
    }

    public sealed class Database(CassieDataSource source, string prefix) : IAsyncDisposable
    {
        public CassieDataSource Source { get; } = source;
        public string Checkpoints { get; } = prefix + "_checkpoints";
        public string Accounts { get; } = prefix + "_accounts";
        public string VersionedAccounts { get; } = prefix + "_versioned_accounts";
        public CassieProjectionDatabase Persistence { get; } = new(source, prefix + "_checkpoints");

        public static async Task<Database> OpenAsync()
        {
            var connectionString = Environment.GetEnvironmentVariable("CASSIE_TEST_CONNECTION_STRING")
                                   ?? throw new InvalidOperationException(
                                       "Start Compose's cassie and fitz services and set CASSIE_TEST_CONNECTION_STRING.");
            var database = new Database(new CassieDataSource(connectionString),
                "portia_" + Guid.NewGuid().ToString("N"));
            await using var connection = await database.Source.OpenConnectionAsync();
            await using var command = connection.CreateCommand();
            await database.Persistence.InitializeAsync();
            command.CommandText =
                $"CREATE TABLE {database.Accounts} (identity TEXT PRIMARY KEY, balance BIGINT NOT NULL, label TEXT NOT NULL)";
            _ = await command.ExecuteNonQueryAsync();
            return database;
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                await using var connection = await Source.OpenConnectionAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = $"DROP TABLE {Accounts}";
                _ = await command.ExecuteNonQueryAsync();
                command.CommandText = $"DROP TABLE IF EXISTS {VersionedAccounts}";
                _ = await command.ExecuteNonQueryAsync();
                command.CommandText = $"DROP TABLE IF EXISTS {Persistence.VersionTable}";
                _ = await command.ExecuteNonQueryAsync();
                command.CommandText = $"DROP TABLE {Checkpoints}";
                _ = await command.ExecuteNonQueryAsync();
            }
            finally
            {
                Persistence.Dispose();
                await Source.DisposeAsync();
            }
        }
    }

    // Native application schema and operations; the library owns transaction and checkpoint plumbing.
    public sealed class AccountRepository(
        CassieProjectionDatabase persistence,
        string accountsTable,
        Action? onCommitted = null)
        : CassieProjectionStore(persistence, "AccountProjector"),
            IProjectionStoreConformanceSession, IProjectionStore
    {
        public AccountRepository(Database database, Action? onCommitted = null)
            : this(database.Persistence, database.Accounts, onCommitted)
        {
        }

        bool _failCommit;
        readonly Action? _onCommitted = onCommitted;
        public IProjectionStore Store => this;

        async ValueTask<IProjectionBatch> IProjectionStore.BeginAsync(
            ProjectionBatchContext context,
            CancellationToken ct
        )
            => new ObservedBatch(await base.BeginAsync(context, ct), this);

        public async ValueTask AddAsync(ProjectionWriteBatch batch, string accountId, long amount, CancellationToken ct)
        {
            await using var command =
                CreateCommand(batch,
                    $"INSERT INTO {accountsTable} (identity, balance, label) VALUES (@identity, @amount, '') ON CONFLICT (identity) DO UPDATE SET balance = {accountsTable}.balance + EXCLUDED.balance");
            Bind(command, ("identity", GetBatchProjectionKey(batch) + accountId), ("amount", amount));
            _ = await command.ExecuteNonQueryAsync(ct);
        }

        public async Task<int> BulkAddAsync(ProjectionWriteBatch batch, AccountReadModel[] rows, string input, CancellationToken ct)
        {
            var key = GetBatchProjectionKey(batch);
            (string, Func<AccountReadModel, object?>)[] columns =
            [
                ("identity", row => key + row.AccountId),
                ("balance", row => row.BalanceCents),
                ("label", _ => "")
            ];

            if (input == "table")
            {
                using var table = new DataTable();
                _ = table.Columns.Add("identity", typeof(string));
                _ = table.Columns.Add("balance", typeof(long));
                _ = table.Columns.Add("label", typeof(string));

                foreach (var row in rows)
                    _ = table.Rows.Add(key + row.AccountId, row.BalanceCents, "");

                return await BulkCopyAsync(batch, accountsTable, table, ct);
            }

            return input == "async"
                ? await BulkCopyAsync(batch, accountsTable, rows.ToAsyncEnumerable(), columns, ct)
                : await BulkCopyAsync(batch, accountsTable, rows, columns, ct);
        }

        public async ValueTask<AccountReadModel?> GetAsync(
            CheckpointIdentity identity,
            string accountId,
            CancellationToken ct = default
        )
        {
            await using var read = await OpenReadAsync(ct);
            await using var command =
                read.CreateCommand($"SELECT balance FROM {accountsTable} WHERE identity = @identity");
            Bind(command, ("identity", GetProjectionKey(identity) + accountId));
            var value = await command.ExecuteScalarAsync(ct);
            return value is null or DBNull
                ? null
                : new AccountReadModel(accountId, Convert.ToInt64(value, CultureInfo.InvariantCulture));
        }

        public async ValueTask StageValueAsync(ProjectionWriteBatch batch, string value, CancellationToken ct = default)
        {
            await using var command =
                CreateCommand(batch,
                    $"INSERT INTO {accountsTable} (identity, balance, label) VALUES (@identity, 0, @label) ON CONFLICT (identity) DO UPDATE SET label = EXCLUDED.label");
            Bind(command, ("identity", GetBatchProjectionKey(batch) + "probe"), ("label", value));
            _ = await command.ExecuteNonQueryAsync(ct);
        }

        public async ValueTask<string?> ReadWriteModeAsync(ProjectionWriteBatch batch, CancellationToken ct = default)
        {
            await using var command = CreateCommand(batch, "SELECT current_setting('cassie.projection_write_mode')");
            return await command.ExecuteScalarAsync(ct) as string;
        }

        public async ValueTask<long> ReadBackendIdAsync(ProjectionWriteBatch batch, CancellationToken ct = default)
        {
            await using var command = CreateCommand(batch, "SELECT pg_backend_pid()");
            return Convert.ToInt64(await command.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
        }

        public async ValueTask<string?> ReadValueAsync(CheckpointIdentity identity, CancellationToken ct = default)
        {
            await using var read = await OpenReadAsync(ct);
            await using var command =
                read.CreateCommand($"SELECT label FROM {accountsTable} WHERE identity = @identity");
            Bind(command, ("identity", GetProjectionKey(identity) + "probe"));
            return await command.ExecuteScalarAsync(ct) as string;
        }

        public async ValueTask<IAsyncDisposable> OpenReopenedReadAsync()
        {
            var read = await OpenReadAsync();
            await using var command = read.CreateCommand("SELECT 1");
            await command.Connection!.CloseAsync();
            await command.Connection.OpenAsync();
            return read;
        }

        public ValueTask FailNextCommitAsync(CancellationToken ct = default)
        {
            _failCommit = true;
            return ValueTask.CompletedTask;
        }

        static void Bind(System.Data.Common.DbCommand command, params (string Name, object Value)[] parameters)
        {
            foreach (var parameter in parameters)
            {
                _ = command.Parameters.Add(new CassieParameter
                { ParameterName = parameter.Name, Value = parameter.Value });
            }
        }

        sealed class ObservedBatch(IProjectionBatch batch, AccountRepository repository)
            : IProjectionBatch, IProjectionCommitEvidence
        {
            public ProjectionWriteBatch? Writes => batch.Writes;

            public ProjectionCommitOutcome CommitOutcome =>
                ((IProjectionCommitEvidence)batch).CommitOutcome;

            public async ValueTask CommitAsync(ProjectionCheckpoint checkpoint, CancellationToken ct = default)
            {
                if (repository._failCommit)
                    throw new IOException("Injected before commit.");

                await batch.CommitAsync(checkpoint, ct);
                repository._onCommitted?.Invoke();
            }

            public ValueTask DisposeAsync() => batch.DisposeAsync();
        }
    }
}
