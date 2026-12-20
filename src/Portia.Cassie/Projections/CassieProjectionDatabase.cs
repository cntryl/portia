using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using Cntryl.Cassie;
using Cntryl.Cassie.Connection;
using Cntryl.Cassie.Data;

namespace Cntryl.Portia;

/// <summary>Initializes shared projection metadata in the same Cassie database as application read models.</summary>
/// <remarks>The data source is borrowed and retains its own lifetime. Application schemas remain application-owned.</remarks>
public sealed class CassieProjectionDatabase : IDisposable
{
    internal SemaphoreSlim Preparation { get; } = new(1, 1);
    readonly SemaphoreSlim _initialization = new(1, 1);
    readonly string _legacyVersionTable;
    bool _initialized;
    bool _versionsInitialized;
    bool _disposed;

    /// <summary>Creates a shared projection database.</summary>
    /// <param name="dataSource">The application's Cassie data source.</param>
    /// <param name="checkpointTable">An unqualified metadata table name, using ASCII letters, digits, and underscores.</param>
    /// <param name="writePolicy">The transaction durability declaration for projection writes.</param>
    /// <param name="readOnly">Verify existing metadata without issuing writes.</param>
    public CassieProjectionDatabase(
        CassieDataSource dataSource,
        string checkpointTable = "portia_projection_checkpoints",
        CassieProjectionWritePolicy writePolicy = CassieProjectionWritePolicy.CassieDefault,
        bool readOnly = false
    )
    {
        ArgumentNullException.ThrowIfNull(dataSource);
        ArgumentException.ThrowIfNullOrWhiteSpace(checkpointTable);

        if (!Enum.IsDefined(writePolicy))
            throw new ArgumentOutOfRangeException(nameof(writePolicy));

        if (checkpointTable.Length > 63 || !(char.IsAsciiLetter(checkpointTable[0]) || checkpointTable[0] == '_')
                                        || checkpointTable.Any(static c => !(char.IsAsciiLetterOrDigit(c) || c == '_')))
        {
            throw new ArgumentException("Use an unqualified SQL identifier of at most 63 ASCII characters.",
                nameof(checkpointTable));
        }

        DataSource = dataSource;
        WritePolicy = writePolicy;
        ReadOnly = readOnly;
        CheckpointTable = "\"" + checkpointTable + "\"";
        var namespaceHash = SHA256.HashData(Encoding.UTF8.GetBytes(checkpointTable)).AsSpan(0, 16);
        VersionTable = "\"portia_versions_" + Convert.ToHexStringLower(namespaceHash) + "\"";
        _legacyVersionTable = "\"portia_versions_" + Convert.ToHexString(namespaceHash) + "\"";
    }

    /// <summary>Gets the borrowed native Cassie data source.</summary>
    public CassieDataSource DataSource { get; }

    /// <summary>Gets the durability declaration used by projection transactions.</summary>
    public CassieProjectionWritePolicy WritePolicy { get; }

    internal bool ReadOnly { get; }

    internal void RequireWritable()
    {
        if (ReadOnly)
            throw new InvalidOperationException("The Cassie projection database is configured for read-only access.");
    }

    internal string CheckpointTable { get; }
    internal string VersionTable { get; }
    internal const string SchemaPreparations = "\"portia_schema_preparations\"";
    internal const string OwnedTables = "\"portia_projection_owned_tables\"";

    internal string GetOwnedTableIdentifier(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        if (name.Length > 63 || !(char.IsAsciiLetter(name[0]) || name[0] == '_') ||
            name.Any(static c => !(char.IsAsciiLetterOrDigit(c) || c == '_')))
        {
            throw new ArgumentException("Use an unqualified SQL identifier of at most 63 ASCII characters.", nameof(name));
        }

        var quoted = "\"" + name + "\"";

        if (quoted == CheckpointTable || quoted == OwnedTables || quoted == SchemaPreparations ||
            name.StartsWith("portia_versions_", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Projection metadata cannot be used as an owned read-model table.", nameof(name));
        }

        return quoted;
    }

    internal async ValueTask InitializeVersionsAsync(CancellationToken ct)
    {
        await InitializeAsync(ct).ConfigureAwait(false);
        await _initialization.WaitAsync(ct).ConfigureAwait(false);

        try
        {
            if (_versionsInitialized)
                return;

            await using (var legacyConnection = await DataSource.OpenConnectionAsync(ct).ConfigureAwait(false))
            await using (var legacyCheck = legacyConnection.CreateCommand())
                await RejectLegacyVersionTableAsync(legacyCheck, ct).ConfigureAwait(false);

            if (!ReadOnly)
            {
                var versionSql = $"CREATE TABLE IF NOT EXISTS {VersionTable} "
                                 + "(identity TEXT PRIMARY KEY, requested BIGINT NOT NULL, model_version BIGINT NOT NULL, binding TEXT NOT NULL, "
                                 + "active BIGINT NOT NULL, prepared BIGINT NOT NULL, target TEXT NOT NULL, target_source TEXT, "
                                 + "owner TEXT NOT NULL, fence BIGINT NOT NULL, write_count BIGINT NOT NULL, reached BOOLEAN NOT NULL)";
                await CassieManagedSchemaPreparation.PrepareMetadataAsync(this, VersionTable, versionSql, ct).ConfigureAwait(false);
                var ownershipSql = $"CREATE TABLE IF NOT EXISTS {OwnedTables} "
                                   + "(table_name TEXT PRIMARY KEY, owner TEXT NOT NULL)";
                await CassieManagedSchemaPreparation.PrepareMetadataAsync(this, OwnedTables, ownershipSql, ct).ConfigureAwait(false);
            }

            await using var connection = await DataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = $"SELECT prepared, model_version, target_source FROM {VersionTable} WHERE 1 = 0";

            try
            {
                _ = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
            }
            catch (CassieException ex) when (IsCheckpointSchemaFailure(ex))
            {
                throw new NotSupportedException(
                    $"Cassie projection version table {VersionTable} has an unsupported schema. "
                    + "Configure a new checkpoint table and rebuild from retained history.", ex);
            }

            _versionsInitialized = true;
        }
        finally
        {
            _initialization.Release();
        }
    }

    async ValueTask RejectLegacyVersionTableAsync(System.Data.Common.DbCommand command, CancellationToken ct)
    {
        if (_legacyVersionTable == VersionTable)
            return;

        command.CommandText = $"SELECT 1 FROM {_legacyVersionTable} WHERE 1 = 0";

        try
        {
            _ = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
        }
        catch (CassieException error) when (!error.IsTransient && error.SqlState == "42P01")
        {
            return;
        }

        throw new NotSupportedException(
            $"Cassie projection version table {_legacyVersionTable} uses an unsupported identifier. "
            + $"Stop all readers and workers, then rename it to {VersionTable} before restarting.");
    }

    /// <summary>Creates the metadata table once and verifies that an existing table can hold Portia's metadata.</summary>
    /// <param name="ct">Cancels initialization or waiting for another initializer.</param>
    /// <returns>A task that completes once metadata can be used.</returns>
    /// <exception cref="NotSupportedException">An existing table does not match the metadata schema.</exception>
    /// <remarks>Failed initialization remains retryable.</remarks>
    public async ValueTask InitializeAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _initialization.WaitAsync(ct).ConfigureAwait(false);

        try
        {
            if (_initialized)
                return;

            if (!ReadOnly)
            {
                var sql = $"CREATE TABLE IF NOT EXISTS {CheckpointTable} "
                          + "(identity TEXT PRIMARY KEY, cursor TEXT NOT NULL, revision BIGINT NOT NULL, source_event TEXT)";
                await CassieManagedSchemaPreparation.PrepareMetadataAsync(this, CheckpointTable, sql, ct).ConfigureAwait(false);
            }

            await using var connection = await DataSource.OpenConnectionAsync(ct).ConfigureAwait(false);

            if (ReadOnly)
            {
                await VerifyColumnsAsync(connection, null, ct).ConfigureAwait(false);
            }
            else
            {
                await VerifySchemaAsync(connection, ct).ConfigureAwait(false);
            }

            _initialized = true;
        }
        finally
        {
            _initialization.Release();
        }
    }

    async ValueTask VerifyColumnsAsync(CassieConnection connection, CassieTransaction? transaction, CancellationToken ct)
    {
        await using var schema = connection.CreateCommand();
        schema.Transaction = transaction;
        schema.CommandText = $"SELECT identity, cursor, revision, source_event FROM {CheckpointTable} WHERE 1 = 0";

        try
        {
            await using var fields = await schema.ExecuteReaderAsync(ct).ConfigureAwait(false);

            if (fields.GetFieldType(0) != typeof(string) || fields.GetFieldType(1) != typeof(string) ||
                fields.GetFieldType(2) != typeof(long) || fields.GetFieldType(3) != typeof(string))
            {
                throw Incompatible(null);
            }
        }
        catch (CassieException ex) when (IsCheckpointSchemaFailure(ex))
        {
            throw Incompatible(ex);
        }
    }

    // Exercises the statements batches depend on inside a discarded transaction. The empty identity is
    // never a projection key, so the probe row cannot collide with real progress.
    async ValueTask VerifySchemaAsync(CassieConnection connection, CancellationToken ct)
    {
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        Exception? failure = null;

        try
        {
            await VerifyColumnsAsync(connection, transaction, ct).ConfigureAwait(false);

            if (failure is null)
            {
                await using (var insert = connection.CreateCommand())
                {
                    insert.Transaction = transaction;
                    insert.CommandText =
                        $"INSERT INTO {CheckpointTable} (identity, cursor, revision) VALUES ('', '', 0) ON CONFLICT (identity) DO NOTHING";
                    _ = await insert.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                await using var select = connection.CreateCommand();
                select.Transaction = transaction;
                select.CommandText = $"SELECT identity, cursor, revision FROM {CheckpointTable} WHERE identity = ''";
                await using var row = await select.ExecuteReaderAsync(ct).ConfigureAwait(false);

                if (!await row.ReadAsync(ct).ConfigureAwait(false))
                    failure = Incompatible(null);
            }
        }
        catch (CassieException ex) when (IsCheckpointSchemaFailure(ex))
        {
            failure = Incompatible(ex);
        }
        catch (Exception ex)
        {
            failure = ex;
        }


        try
        {
            await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception cleanup) when (failure is not null)
        {
            failure.Data["Portia.CleanupException"] = cleanup;
        }

        if (failure is not null)
            ExceptionDispatchInfo.Capture(failure).Throw();
    }

    NotSupportedException Incompatible(Exception? inner) => new(
        $"Cassie could not verify or use checkpoint table {CheckpointTable}; it must be "
        + "(identity TEXT PRIMARY KEY, cursor TEXT NOT NULL, revision BIGINT NOT NULL, source_event TEXT), and the server must "
        + "support the required statements. Rebuild the projection and its metadata from retained event history.", inner);

    internal static bool IsCheckpointSchemaFailure(CassieException exception) =>
        !exception.IsTransient && exception.SqlState is
            "42601" or "22P02" or "23502" or "42703" or "42P10" or "42804" or "42846";

    /// <summary>Releases initialization resources after repository scopes have stopped.</summary>
    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        Preparation.Dispose();
        _initialization.Dispose();
        GC.SuppressFinalize(this);
    }
}
