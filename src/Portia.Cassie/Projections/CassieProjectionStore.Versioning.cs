using System.Collections.Generic;
using System.Data;
using System.Text.Json;
using Cntryl.Cassie;
using Cntryl.Cassie.Commands;
using Cntryl.Cassie.Connection;
using Cntryl.Cassie.Data;

namespace Cntryl.Portia;

public abstract partial class CassieProjectionStore
{
    readonly long? _version;
    readonly long? _modelVersion;
    readonly CheckpointIdentity? _boundProjection;
    readonly string[] _ownedTables = [];
    readonly string _binding = "";
    readonly Func<CassieProjectionSchema, CancellationToken, ValueTask>? _prepareSchema;
    VersionState? _versionState;

    /// <summary>Configures a single read model to be rebuilt in place when its version increases.</summary>
    /// <param name="database">The database containing the model and its checkpoint.</param>
    /// <param name="projector">The bound projector declaration with an in-place rebuild strategy.</param>
    /// <param name="tables">The unqualified SQL table names exclusively owned by this projector and bound source.</param>
    /// <param name="prepareSchema">Creates the declared tables and indexes in the reset transaction.</param>
    protected CassieProjectionStore(
        CassieProjectionDatabase database,
        ProjectorIdentity projector,
        IReadOnlyCollection<string> tables,
        Func<CassieProjectionSchema, CancellationToken, ValueTask> prepareSchema
    ) : this(database, (projector ?? throw new ArgumentNullException(nameof(projector))).Name)
    {
        ArgumentNullException.ThrowIfNull(tables);
        ArgumentNullException.ThrowIfNull(prepareSchema);

        var identity = projector.Checkpoint;

        if (identity.Pattern.IsTenantTemplate || identity.Version is not { } schemaVersion ||
            projector.RebuildStrategy != ProjectionRebuildStrategy.InPlace)
        {
            throw new ArgumentException(
                $"Cassie projector '{identity.ComponentName}' requires a bound version with an in-place rebuild strategy.",
                nameof(projector));
        }

        _ownedTables = tables.Select(database.GetOwnedTableIdentifier).Order(StringComparer.Ordinal).ToArray();

        if (_ownedTables.Length == 0 || _ownedTables.Distinct(StringComparer.Ordinal).Count() != _ownedTables.Length)
            throw new ArgumentException("Declare at least one table and list each table once.", nameof(tables));

        _version = schemaVersion;
        _modelVersion = projector.ModelVersion;
        _boundProjection = identity;
        _binding = string.Join(',', _ownedTables);
        _prepareSchema = prepareSchema;
    }

    /// <summary>Reads a fully materialized value while the configured version is available.</summary>
    /// <typeparam name="T">The materialized query result.</typeparam>
    /// <param name="query">A read-only operation that materializes its result before returning.</param>
    /// <param name="ct">Cancels the query or its readiness checks.</param>
    /// <returns>The query result, or a retryable unavailable result if a rebuild overlaps the read.</returns>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("ApiDesign", "RS0027", Justification = "The join overload requires an explicit dependency collection and cancellation token.")]
    protected ValueTask<Result<T>> ReadVersionedAsync<T>(
        Func<CassieProjectionReadSession, CancellationToken, ValueTask<T>> query,
        CancellationToken ct = default
    ) => ReadVersionedAsync(query, [], ct);

    /// <summary>Reads a fully materialized value while all selected projection versions are available.</summary>
    /// <typeparam name="T">The materialized query result.</typeparam>
    /// <param name="query">A read-only operation that materializes its result before returning.</param>
    /// <param name="dependsOn">Other bound versioned stores read by the query, sharing this store's database.</param>
    /// <param name="ct">Cancels the query or its readiness checks.</param>
    /// <returns>The query result, or retryable unavailability if any selected version is unavailable.</returns>
    protected ValueTask<Result<T>> ReadVersionedAsync<T>(
        Func<CassieProjectionReadSession, CancellationToken, ValueTask<T>> query,
        IReadOnlyCollection<CassieProjectionStore> dependsOn,
        CancellationToken ct
    )
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(dependsOn);
        return ReadVersionedResultAsync<T>(async (read, token) =>
            Result<T>.Success(await query(read, token).ConfigureAwait(false)), ct, dependsOn);
    }

    async ValueTask<Result<T>> ReadVersionedResultAsync<T>(
        Func<CassieProjectionReadSession, CancellationToken, ValueTask<Result<T>>> query,
        CancellationToken ct,
        IReadOnlyCollection<CassieProjectionStore>? dependsOn = null
    )
    {
        var identity = VersionedIdentity;
        var expected = new Dictionary<string, (long ModelVersion, string Binding)>(StringComparer.Ordinal);
        var primary = AddDependency(this);

        if (dependsOn is not null)
        {
            foreach (var store in dependsOn)
                _ = AddDependency(store);
        }

        var keys = expected.Keys.ToArray();
        var parameters = string.Join(", ", Enumerable.Range(0, keys.Length).Select(static index => $"@key{index}"));
        await _database.InitializeVersionsAsync(ct).ConfigureAwait(false);
        await using var read = await OpenReadCoreAsync(ct).ConfigureAwait(false);
        var pinned = await ResolveServingAsync().ConfigureAwait(false);

        if (pinned is null)
            return Unavailable();

        read.VersionedIdentity = CheckpointIdentity.ForVersion(identity.ComponentName, identity.Pattern, pinned[primary]);
        Result<T> result;

        try
        {
            result = await query(read, ct).ConfigureAwait(false);
        }
        catch (Exception error) when (error is CassieException { IsTransient: false, SqlState: not null }
                                     or InvalidCastException or IndexOutOfRangeException or FormatException or JsonException)
        {
            // Cassie resolves names against its current catalog even for a read admitted before the reset.
            if (!await IsReadyAsync().ConfigureAwait(false))
                return Unavailable();

            throw;
        }

        return await IsReadyAsync().ConfigureAwait(false) ? result : Unavailable();

        async ValueTask<bool> IsReadyAsync()
        {
            var current = await ResolveServingAsync().ConfigureAwait(false);
            return current is not null && pinned.All(item => current[item.Key] == item.Value);
        }

        async ValueTask<Dictionary<string, long>?> ResolveServingAsync()
        {
            await using var command = read.CreateCommand(
                $"SELECT identity, requested, prepared, active, binding, model_version FROM {_database.VersionTable} WHERE identity IN ({parameters})");

            for (var index = 0; index < keys.Length; index++)
                _ = command.Parameters.Add(new CassieParameter { ParameterName = $"key{index}", Value = keys[index] });

            await using var rows = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            var ready = new Dictionary<string, long>(StringComparer.Ordinal);

            while (await rows.ReadAsync(ct).ConfigureAwait(false))
            {
                var key = rows.GetString(0);
                var (modelVersion, binding) = expected[key];
                var active = rows.GetInt64(3);

                if (active == 0 || rows.GetInt64(1) != active || rows.GetInt64(2) != active ||
                    rows.GetString(4) != binding || rows.GetInt64(5) != modelVersion)
                {
                    return null;
                }

                ready.Add(key, active);
            }

            return ready.Count == keys.Length ? ready : null;
        }

        string AddDependency(CassieProjectionStore store)
        {
            if (store is null || !ReferenceEquals(store._database, _database) ||
                store._boundProjection is not { } bound || store._modelVersion is not { } version)
            {
                throw new ArgumentException("Dependencies must be bound versioned stores sharing this projection database.", nameof(dependsOn));
            }

            ObjectDisposedException.ThrowIf(store._disposed, store);
            var key = store.GetProjectionKey(new CheckpointIdentity(bound.ComponentName, bound.Pattern));
            var requirement = (version, store._binding);

            if (!expected.TryAdd(key, requirement) && expected[key] != requirement)
                throw new ArgumentException($"Conflicting version or binding for projection '{bound.ComponentName}'.", nameof(dependsOn));

            return key;
        }

        Result<T> Unavailable() => Result<T>.Failure(RequestError.Unavailable(
            $"Projection '{_componentName}' version {_version} is unavailable."));
    }

    ProjectionRebuildStrategy IVersionedProjectionStore.RebuildStrategy => ProjectionRebuildStrategy.InPlace;
    long? IVersionedProjectionStore.ModelVersion => _modelVersion;

    void IVersionedProjectionStore.ValidateVersion(long? version)
    {
        if (_version != version)
        {
            throw new InvalidOperationException(
                $"Projector '{_componentName}' uses version {version?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "none"}, "
                + $"but its repository declares version {_version?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "none"}.");
        }
    }

    /// <summary>Gets the bound identity of the configured version.</summary>
    protected CheckpointIdentity VersionedIdentity => _boundProjection
        ?? throw new InvalidOperationException("Configure a version for this projection repository.");

    async ValueTask IVersionedProjectionStore.PrepareVersionAsync(
        CheckpointIdentity identity,
        long version,
        ProjectionVersionOwner owner,
        IDomainEventReader reader,
        CancellationToken ct
    )
    {
        EnsureBoundIdentity(identity);
        _database.RequireWritable();
        var modelVersion = _modelVersion.GetValueOrDefault();

        if (_version != version || reader is not IProjectionRebuildSource source)
        {
            throw new NotSupportedException(
                "Versioned Cassie processing requires a matching repository version and a replay-capable source.");
        }

        var key = GetProjectionKey(new CheckpointIdentity(identity.ComponentName, identity.Pattern));
        await _database.InitializeVersionsAsync(ct).ConfigureAwait(false);
        var row = await ClaimAsync().ConfigureAwait(false);

        if (row.Prepared != version)
        {
            if (owner.PrepareSeparately is { } separate)
                await separate(PrepareAsync).ConfigureAwait(false);
            else
                await PrepareAsync().ConfigureAwait(false);
        }
        else if (row.Active != version)
        {
            // The preparation receipt proves the DDL committed. Verify the retained target before resuming replay.
            await VerifyRebuildTargetAsync(identity, row, source, ct).ConfigureAwait(false);
        }

        _versionState = new VersionState(identity, key, row, source, reader);

        async ValueTask PrepareAsync()
        {
            await _database.Preparation.WaitAsync(ct).ConfigureAwait(false);

            try
            {
                await using var connection = await _database.DataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
                var current = await ReadVersionAsync(connection, key, ct).ConfigureAwait(false);

                if (current != row)
                    throw VersionChanged();

                await VerifyRetainedHistoryAsync(connection, identity, row, reader, source, ct).ConfigureAwait(false);
                await PrepareSchemaAsync(connection, key, row, owner, ct).ConfigureAwait(false);
            }
            finally
            {
                _ = _database.Preparation.Release();
            }
        }

        async ValueTask<VersionRow> ClaimAsync()
        {
            await using var connection = await _database.DataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
            var row = await ReadVersionAsync(connection, key, ct).ConfigureAwait(false);

            if (row is { } observed && (observed.Requested > version ||
                    observed.Binding != _binding || observed.Requested == version && observed.ModelVersion != modelVersion ||
                    observed.Owner == owner.Id && observed.Requested != version))
            {
                throw VersionChanged();
            }

            var target = row?.Requested == version
                ? row.Target : await source.CaptureRebuildTargetAsync(identity.Pattern, ct).ConfigureAwait(false);
            var targetSource = row?.Requested == version
                ? row.TargetSource : await source.ReadRebuildTargetAsync(identity.Pattern, target, ct).ConfigureAwait(false);

            if (row is { } previous && source.Compare(identity.Pattern, target, previous.Target) < 0)
                throw IncompleteHistory();

            if (row?.Owner != owner.Id)
            {
                var fence = checked((row?.Fence ?? 0) + 1);

                if (owner.Fence is { } attempted && attempted != fence)
                    throw VersionChanged();

                ct.ThrowIfCancellationRequested();
                owner.Fence = fence;
                await using var claim = row is null
                    ? Command(connection, null,
                        $"INSERT INTO {_database.VersionTable} (identity, requested, model_version, binding, active, prepared, target, target_source, owner, fence, write_count, reached) "
                        + "VALUES (@identity, @version, @model, @binding, 0, 0, @target, @target_source, @owner, @fence, 0, FALSE) ON CONFLICT (identity) DO NOTHING",
                        ("identity", key), ("version", version), ("model", modelVersion), ("binding", _binding),
                        ("target", target.Value ?? ""), ("target_source", (object?)EncodeSource(targetSource) ?? DBNull.Value), ("owner", owner.Id), ("fence", fence))
                    : row.Requested == version
                        ? Command(connection, null,
                            $"UPDATE {_database.VersionTable} SET owner = @owner, fence = @fence "
                            + "WHERE identity = @identity AND fence = @expected",
                            ("owner", owner.Id), ("fence", fence), ("identity", key), ("expected", row.Fence))
                        : Command(connection, null,
                            $"UPDATE {_database.VersionTable} SET requested = @version, model_version = @model, target = @target, target_source = @target_source, "
                            + "owner = @owner, fence = @fence, reached = FALSE WHERE identity = @identity AND fence = @expected",
                            ("version", version), ("model", modelVersion), ("target", target.Value ?? ""),
                            ("target_source", (object?)EncodeSource(targetSource) ?? DBNull.Value), ("owner", owner.Id), ("fence", fence), ("identity", key), ("expected", row.Fence));

                if (await claim.ExecuteNonQueryAsync(ct).ConfigureAwait(false) != 1)
                    throw VersionChanged();

                row = new VersionRow(version, modelVersion, _binding, row?.Active ?? 0, row?.Prepared ?? 0, target, targetSource, owner.Id, fence);
            }

            owner.Fence = row.Fence;

            return row;
        }
    }

    async ValueTask<VersionRow?> ReadVersionAsync(CassieConnection connection, string key, CancellationToken ct)
    {
        await using var select = Command(connection, null,
            $"SELECT requested, binding, active, prepared, target, owner, fence, model_version, target_source FROM {_database.VersionTable} WHERE identity = @identity",
            ("identity", key));
        await using var row = await select.ExecuteReaderAsync(ct).ConfigureAwait(false);

        if (!await row.ReadAsync(ct).ConfigureAwait(false))
            return null;

        var target = row.GetString(4);
        return new VersionRow(row.GetInt64(0), row.GetInt64(7), row.GetString(1), row.GetInt64(2), row.GetInt64(3),
            target.Length == 0 ? EventCursor.Start : new EventCursor(target), DecodeSource(row, 8), row.GetString(5), row.GetInt64(6));
    }

    async ValueTask VerifyRetainedHistoryAsync(
        CassieConnection connection,
        CheckpointIdentity identity,
        VersionRow row,
        IDomainEventReader reader,
        IProjectionRebuildSource source,
        CancellationToken ct
    )
    {
        var priorIdentity = row.Prepared == 0
            ? new CheckpointIdentity(identity.ComponentName, identity.Pattern)
            : CheckpointIdentity.ForVersion(identity.ComponentName, identity.Pattern, row.Prepared);
        var priorKey = GetProjectionKey(priorIdentity);
        var prior = await ReadCheckpointAsync(connection, null, priorKey, ct).ConfigureAwait(false);

        if (prior is { Cursor.Length: > 0 } &&
            source.Compare(identity.Pattern, new EventCursor(prior.Value.Cursor), row.Target) > 0)
        {
            throw IncompleteHistory();
        }

        if (row.Target == EventCursor.Start)
            return;

        await foreach (var record in reader.ReadAsync(identity.Pattern, EventCursor.Start, ct)
                           .WithCancellation(ct).ConfigureAwait(false))
        {
            if (source.Compare(identity.Pattern, record.NextCursor, row.Target) == 0)
            {
                if (DomainEventPosition.FromRecord(record) != row.TargetSource ||
                    prior is { Cursor.Length: > 0 } &&
                    (prior.Value.Source is not { } evidence || !await evidence.MatchesAsync(reader, ct).ConfigureAwait(false)))
                {
                    throw IncompleteHistory();
                }

                return;
            }
        }

        throw IncompleteHistory();
    }

    async ValueTask PrepareSchemaAsync(
        CassieConnection connection,
        string key,
        VersionRow row,
        ProjectionVersionOwner owner,
        CancellationToken ct
    )
    {
        const int maxAttempts = 4;

        for (var attempt = 1; ; attempt++)
        {
            var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct).ConfigureAwait(false);
            CassieTransactionOutcome? commitOutcome = null;

            try
            {
                await using (transaction.ConfigureAwait(false))
                {
                    await StageSchemaAsync(connection, transaction, key, row, ct).ConfigureAwait(false);

                    try
                    {
                        await transaction.CommitAsync(ct).ConfigureAwait(false);
                    }
                    finally
                    {
                        // Preserve the driver's observed commit outcome before transaction cleanup.
                        commitOutcome = transaction.Outcome;
                    }
                }

                return;
            }
            catch (CassieException error) when (error.SqlState == "40001")
            {
                // Check rollback after disposal. A failed commit also needs confirmation before cleanup.
                if (commitOutcome is not (null or CassieTransactionOutcome.RolledBack) ||
                    transaction.Outcome != CassieTransactionOutcome.RolledBack || connection.State != ConnectionState.Open)
                {
                    throw;
                }

                owner.ReportSchemaConflict?.Invoke();
                ct.ThrowIfCancellationRequested();

                if (attempt >= maxAttempts)
                    throw;
            }

            // Stagger retries and recheck the fence in a fresh transaction.
            var delay = TimeSpan.FromMilliseconds(Random.Shared.Next(20, 41) * (1 << (attempt - 1)));
            await Task.Delay(delay, ct).ConfigureAwait(false);
        }
    }

    async ValueTask StageSchemaAsync(
        CassieConnection connection,
        CassieTransaction transaction,
        string key,
        VersionRow row,
        CancellationToken ct
    )
    {
        var owner = _database.CheckpointTable + ":" + key;

        // The durable receipt changes in the same transaction as the DDL. A replacement owner either
        // sees this receipt or can retry the whole reset. A concurrent owner conflicts on the fence row.
        await using var receipt = Command(connection, transaction,
            $"UPDATE {_database.VersionTable} SET prepared = @version "
            + "WHERE identity = @identity AND requested = @version AND prepared < @version AND fence = @fence",
            ("identity", key), ("version", row.Requested), ("fence", row.Fence));

        if (await receipt.ExecuteNonQueryAsync(ct).ConfigureAwait(false) != 1)
            throw VersionChanged();

        foreach (var table in _ownedTables)
        {
            await using var claim = Command(connection, transaction,
                $"INSERT INTO {CassieProjectionDatabase.OwnedTables} (table_name, owner) VALUES (@table, @owner) "
                + "ON CONFLICT (table_name) DO NOTHING",
                ("table", table), ("owner", owner));
            _ = await claim.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

            await using var verify = Command(connection, transaction,
                $"SELECT owner FROM {CassieProjectionDatabase.OwnedTables} WHERE table_name = @table", ("table", table));

            if (await verify.ExecuteScalarAsync(ct).ConfigureAwait(false) is not string existingOwner ||
                existingOwner != owner)
            {
                throw new InvalidOperationException($"Projection table {table} is owned by a different projector or source.");
            }
        }

        await using (var drop = Command(connection, transaction, $"DROP TABLE IF EXISTS {_binding} RESTRICT"))
            _ = await drop.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

        var schema = new CassieProjectionSchema(connection, transaction);

        try
        {
            await _prepareSchema!(schema, ct).ConfigureAwait(false);
        }
        finally
        {
            schema.Close();
        }

        // Verify the application created every owned table before recording successful preparation.
        foreach (var table in _ownedTables)
        {
            await using var verify = Command(connection, transaction, $"SELECT 1 FROM {table} WHERE 1 = 0");
            _ = await verify.ExecuteScalarAsync(ct).ConfigureAwait(false);
        }
    }

    InvalidOperationException IncompleteHistory() =>
        new($"Projection '{_componentName}' cannot rebuild because its recorded source history is incomplete.");

    async ValueTask VerifyRebuildTargetAsync(
        CheckpointIdentity identity,
        VersionRow row,
        IProjectionRebuildSource source,
        CancellationToken ct
    )
    {
        if (await source.ReadRebuildTargetAsync(identity.Pattern, row.Target, ct).ConfigureAwait(false) != row.TargetSource)
            throw IncompleteHistory();
    }

    async ValueTask IVersionedProjectionStore.ActivateVersionAsync(
        ProjectionCheckpoint checkpoint,
        bool sourceDrained,
        CancellationToken ct
    )
    {
        var state = _versionState ?? throw new InvalidOperationException("Prepare the projection version before activation.");

        if (state.Row.Active != state.Row.Requested &&
            state.Source.Compare(state.Identity.Pattern, checkpoint.Cursor, state.Row.Target) < 0)
        {
            if (sourceDrained)
                throw new InvalidOperationException($"Projection '{_componentName}' could not replay through its recorded source end.");

            return;
        }

        await using var connection = await _database.DataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
        var current = await ReadVersionAsync(connection, state.Key, ct).ConfigureAwait(false);
        var activated = state.Row with { Active = state.Row.Requested, Prepared = state.Row.Requested };

        // Confirm the durable owner even on an idle pass. A previous publication may also
        // have committed before its acknowledgment was lost.
        if (current == activated)
        {
            _versionState = state with { Row = activated };
            return;
        }

        if (current != state.Row with { Prepared = state.Row.Requested })
            throw VersionChanged();

        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        var committed = await ReadCheckpointAsync(connection, transaction, GetProjectionKey(state.Identity), ct)
            .ConfigureAwait(false);

        if ((committed?.Cursor ?? "") != (checkpoint.Cursor.Value ?? ""))
            throw VersionChanged();

        await VerifyRebuildTargetAsync(state.Identity, state.Row, state.Source, ct).ConfigureAwait(false);

        if (committed is { Cursor.Length: > 0 } &&
            (committed.Value.Source is not { } lastSource || !await lastSource.MatchesAsync(state.Reader, ct).ConfigureAwait(false)))
        {
            throw IncompleteHistory();
        }

        await using var select = Command(connection, transaction,
            $"UPDATE {_database.VersionTable} SET active = @requested "
            + "WHERE identity = @identity AND requested = @requested AND prepared = @requested "
            + "AND active = @predecessor AND fence = @fence AND (reached = TRUE OR target = '')",
            ("requested", state.Row.Requested), ("predecessor", state.Row.Active),
            ("identity", state.Key), ("fence", state.Row.Fence));

        if (await select.ExecuteNonQueryAsync(ct).ConfigureAwait(false) != 1)
            throw VersionChanged();

        await transaction.CommitAsync(ct).ConfigureAwait(false);
        _versionState = state with { Row = activated };
    }

    async ValueTask FenceVersionWriteAsync(
        CassieConnection connection,
        CassieTransaction transaction,
        VersionState? state,
        ProjectionCheckpoint checkpoint,
        CancellationToken ct
    )
    {
        if (state is null)
            return;

        var reached = state.Source.Compare(state.Identity.Pattern, checkpoint.Cursor, state.Row.Target) >= 0;
        await using var fence = Command(connection, transaction,
            $"UPDATE {_database.VersionTable} SET write_count = write_count + 1, reached = @reached "
            + "WHERE identity = @identity AND requested = @requested AND fence = @fence",
            ("identity", state.Key), ("requested", state.Row.Requested), ("fence", state.Row.Fence), ("reached", reached));

        if (await fence.ExecuteNonQueryAsync(ct).ConfigureAwait(false) != 1)
            throw VersionChanged();
    }

    ProjectionConcurrencyException VersionChanged() =>
        new($"Projection '{_componentName}' no longer owns the requested generation or its schema binding has changed.");

    sealed record VersionRow(
        long Requested,
        long ModelVersion,
        string Binding,
        long Active,
        long Prepared,
        EventCursor Target,
        DomainEventPosition? TargetSource,
        string Owner,
        long Fence
    );

    sealed record VersionState(
        CheckpointIdentity Identity,
        string Key,
        VersionRow Row,
        IProjectionRebuildSource Source,
        IDomainEventReader Reader
    );
}
