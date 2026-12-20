using System.Data;
using System.Data.Common;

namespace Acme.Accounts.Adapters.Postgres.Features.Accounts.Repositories;

public sealed partial class PostgresAccountRepository
{
    PreparedGeneration? _prepared;

    ProjectionRebuildStrategy IVersionedProjectionStore.RebuildStrategy => ProjectionRebuildStrategy.SideBySide;
    long? IVersionedProjectionStore.ModelVersion => _declaration.ModelVersion;

    void IVersionedProjectionStore.ValidateVersion(long? version)
    {
        if (_declaration.Checkpoint.Version != version)
            throw new InvalidOperationException("The PostgreSQL store requires its declared projection generation.");
    }

    async ValueTask IVersionedProjectionStore.PrepareVersionAsync(
        CheckpointIdentity identity,
        long version,
        ProjectionVersionOwner owner,
        IDomainEventReader reader,
        CancellationToken ct
    )
    {
        EnsureReadablePattern(identity);

        if (identity.Version != version || _declaration.Checkpoint.Version != version ||
            _declaration.ModelVersion is not { } modelVersion || reader is not IProjectionRebuildSource source)
        {
            throw new InvalidOperationException("Versioned PostgreSQL projections require the declared generation and a replay-capable source.");
        }

        await using var connection = await DataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct).ConfigureAwait(false);
        var pattern = identity.Pattern.ToString();
        await using var initialize = Command(connection, transaction, """
            INSERT INTO account_ledger_projection (pattern) VALUES (@pattern) ON CONFLICT (pattern) DO NOTHING
            """, ("pattern", pattern));
        _ = await initialize.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        var publication = await LockPublicationAsync(transaction, pattern, ct).ConfigureAwait(false);

        if (publication.Active != version && publication.Latest > version)
            throw VersionChanged();

        var build = await ReadBuildAsync(transaction, pattern, version, ct).ConfigureAwait(false);

        if (build is null)
        {
            const long initialFence = 1;

            // A rolled-back first claim left no durable build. The same owner can retry its
            // original fence only while no successor has claimed this generation.
            if (publication.Latest >= version || owner.Fence is not (null or initialFence))
                throw VersionChanged();

            var target = await source.CaptureRebuildTargetAsync(identity.Pattern, ct).ConfigureAwait(false);
            var evidence = await source.ReadRebuildTargetAsync(identity.Pattern, target, ct).ConfigureAwait(false);
            await VerifyPredecessorAsync(transaction, identity, publication, target, source, reader, ct).ConfigureAwait(false);
            build = new GenerationBuild(modelVersion, publication.Active, target, evidence, owner.Id, initialFence);
            owner.Fence = build.Fence;
            await using var insert = Command(connection, transaction, """
                INSERT INTO account_ledger_projection_generation
                    (pattern, generation, model_version, predecessor, target, target_source, owner, fence)
                VALUES (@pattern, @generation, @model, @predecessor, @target, @target_source, @owner, @fence);
                UPDATE account_ledger_projection SET latest_generation = @generation WHERE pattern = @pattern;
                """, ("pattern", pattern), ("generation", version), ("model", build.ModelVersion),
                ("predecessor", (object?)build.Predecessor ?? DBNull.Value), ("target", build.Target.Value ?? ""),
                ("target_source", build.TargetSource is { } position
                    ? JsonSerializer.Serialize(position, AccountsJsonContext.Default.DomainEventPosition) : DBNull.Value),
                ("owner", build.Owner), ("fence", build.Fence));
            _ = await insert.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        else
        {
            if (build.ModelVersion != modelVersion || !publication.Owns(version))
                throw VersionChanged();

            if (build.Owner != owner.Id)
            {
                var fence = checked(build.Fence + 1);

                if (owner.Fence is { } attempted && attempted != fence)
                    throw VersionChanged();

                owner.Fence = fence;
                await using var claim = Command(connection, transaction, """
                    UPDATE account_ledger_projection_generation SET owner = @owner, fence = @fence
                    WHERE pattern = @pattern AND generation = @generation AND fence = @previous
                    """, ("pattern", pattern), ("generation", version), ("owner", owner.Id), ("fence", fence),
                    ("previous", build.Fence));

                if (await claim.ExecuteNonQueryAsync(ct).ConfigureAwait(false) != 1)
                    throw VersionChanged();

                build = build with { Owner = owner.Id, Fence = fence };
            }
        }

        owner.Fence = build.Fence;
        await CommitDurablyAsync(transaction, ct).ConfigureAwait(false);
        _prepared = new PreparedGeneration(identity, version, build, source, reader);
    }

    async ValueTask IVersionedProjectionStore.ActivateVersionAsync(
        ProjectionCheckpoint checkpoint,
        bool sourceDrained,
        CancellationToken ct
    )
    {
        var prepared = _prepared ?? throw VersionChanged();
        var (identity, version, build, source, reader) = prepared;

        if (source.Compare(identity.Pattern, checkpoint.Cursor, build.Target) < 0)
        {
            if (sourceDrained)
                throw IncompleteSource();

            return;
        }

        await using var connection = await DataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct).ConfigureAwait(false);
        var pattern = identity.Pattern.ToString();
        var publication = await LockPublicationAsync(transaction, pattern, ct).ConfigureAwait(false);

        if (await ReadBuildAsync(transaction, pattern, version, ct).ConfigureAwait(false) != build)
            throw VersionChanged();

        // A successful publication can lose its reply. The durable record still identifies the exact build.
        if (publication.Active == version)
            return;

        if (publication.Latest != version || publication.Active != build.Predecessor)
            throw VersionChanged();

        var (committed, evidence) = await ReadProgressAsync(connection, transaction, identity, ct).ConfigureAwait(false);

        if (committed != checkpoint)
            throw VersionChanged();

        if (await source.ReadRebuildTargetAsync(identity.Pattern, build.Target, ct).ConfigureAwait(false) != build.TargetSource)
            throw IncompleteSource();

        await VerifyEvidenceAsync(committed, evidence, reader, ct).ConfigureAwait(false);

        if (publication.Active is { } predecessor)
        {
            // The serving writer may have advanced since the candidate captured its target.
            // Recheck that evidence while the publication lock excludes either writer.
            var servingIdentity = CheckpointIdentity.ForVersion(identity.ComponentName, identity.Pattern, predecessor);
            var (servingCheckpoint, servingEvidence) = await ReadProgressAsync(connection, transaction, servingIdentity, ct)
                .ConfigureAwait(false);
            await VerifyEvidenceAsync(servingCheckpoint, servingEvidence, reader, ct).ConfigureAwait(false);
        }

        await using var publish = Command(connection, transaction, """
            UPDATE account_ledger_projection SET active_generation = @generation
            WHERE pattern = @pattern AND latest_generation = @generation
                AND active_generation IS NOT DISTINCT FROM @predecessor
            """, ("pattern", pattern), ("generation", version), ("predecessor", (object?)build.Predecessor ?? DBNull.Value));

        if (await publish.ExecuteNonQueryAsync(ct).ConfigureAwait(false) != 1)
            throw VersionChanged();

        await CommitDurablyAsync(transaction, ct).ConfigureAwait(false);
    }

    async ValueTask LockGenerationForWriteAsync(DbTransaction transaction, CheckpointIdentity identity, CancellationToken ct)
    {
        if (_prepared is not { } prepared || prepared.Identity != identity)
            throw VersionChanged();

        // Every versioned batch holds this row until its own model and checkpoint transaction
        // finishes. A takeover or publication cannot race ahead of a writer with the old fence.
        var pattern = identity.Pattern.ToString();
        var publication = await LockPublicationAsync(transaction, pattern, ct).ConfigureAwait(false);

        if (!publication.Owns(prepared.Version) ||
            await ReadBuildAsync(transaction, pattern, prepared.Version, ct).ConfigureAwait(false) != prepared.Build)
        {
            throw VersionChanged();
        }

        await RequireSynchronousCommitAsync(transaction, ct).ConfigureAwait(false);
    }

    static async ValueTask<Publication> LockPublicationAsync(DbTransaction transaction, string pattern, CancellationToken ct)
    {
        await using var select = Command(transaction.Connection!, transaction, """
            SELECT active_generation, latest_generation FROM account_ledger_projection WHERE pattern = @pattern FOR UPDATE
            """, ("pattern", pattern));
        await using var row = await select.ExecuteReaderAsync(ct).ConfigureAwait(false);

        if (!await row.ReadAsync(ct).ConfigureAwait(false))
            throw VersionChanged();

        return new Publication(NullableInt64(row, 0), NullableInt64(row, 1));
    }

    static async ValueTask<GenerationBuild?> ReadBuildAsync(DbTransaction transaction, string pattern, long version, CancellationToken ct)
    {
        await using var select = Command(transaction.Connection!, transaction, """
            SELECT model_version, predecessor, target, target_source, owner, fence
            FROM account_ledger_projection_generation WHERE pattern = @pattern AND generation = @generation
            """, ("pattern", pattern), ("generation", version));
        await using var row = await select.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await row.ReadAsync(ct).ConfigureAwait(false)
            ? new GenerationBuild(row.GetInt64(0), NullableInt64(row, 1), Decode(row.GetString(2)).Cursor,
                row.IsDBNull(3) ? null : DecodeSource(row.GetString(3)), row.GetString(4), row.GetInt64(5))
            : null;
    }

    static async ValueTask VerifyPredecessorAsync(
        DbTransaction transaction,
        CheckpointIdentity identity,
        Publication publication,
        EventCursor target,
        IProjectionRebuildSource source,
        IDomainEventReader reader,
        CancellationToken ct
    )
    {
        var pattern = identity.Pattern;
        var previous = publication.Latest;

        if (previous.HasValue)
        {
            var latest = await ReadBuildAsync(transaction, pattern.ToString(), previous.Value, ct).ConfigureAwait(false)
                ?? throw VersionChanged();

            if (source.Compare(pattern, target, latest.Target) < 0 ||
                await source.ReadRebuildTargetAsync(pattern, latest.Target, ct).ConfigureAwait(false) != latest.TargetSource)
            {
                throw IncompleteSource();
            }
        }

        if (publication.Active is not { } active)
            return;

        var predecessor = CheckpointIdentity.ForVersion(identity.ComponentName, pattern, active);
        var (checkpoint, evidence) = await ReadProgressAsync(transaction.Connection!, transaction, predecessor, ct).ConfigureAwait(false);

        if (source.Compare(pattern, target, checkpoint.Cursor) < 0)
            throw IncompleteSource();

        await VerifyEvidenceAsync(checkpoint, evidence, reader, ct).ConfigureAwait(false);
    }

    static async ValueTask VerifyEvidenceAsync(
        ProjectionCheckpoint checkpoint,
        DomainEventPosition? evidence,
        IDomainEventReader reader,
        CancellationToken ct
    )
    {
        if (checkpoint == ProjectionCheckpoint.Start
                ? evidence is not null
                : evidence is null || !await evidence.MatchesAsync(reader, ct).ConfigureAwait(false))
        {
            throw IncompleteSource();
        }
    }

    async ValueTask<Result<T>> ReadPinnedAsync<T>(
        CheckpointIdentity identity,
        Func<DbConnection, DbTransaction?, CheckpointIdentity, CancellationToken, ValueTask<Result<T>>> read,
        CancellationToken ct
    )
    {
        EnsureReadablePattern(identity);

        try
        {
            await using var connection = await DataSource.OpenConnectionAsync(ct).ConfigureAwait(false);

            if (_declaration.ModelVersion is not { } modelVersion)
            {
                if (identity.Version.HasValue)
                    return RequestError.Unavailable("The reader does not declare the PostgreSQL projection model version.");

                return await read(connection, null, identity, ct).ConfigureAwait(false);
            }

            // Resolve the active pointer and read its rows from the same PostgreSQL snapshot.
            // A publication and retirement committed in between these statements cannot mix generations.
            await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct).ConfigureAwait(false);
            await using var select = Command(connection, transaction, """
                SELECT publication.active_generation
                FROM account_ledger_projection AS publication
                JOIN account_ledger_projection_generation AS generation
                    ON generation.pattern = publication.pattern AND generation.generation = publication.active_generation
                WHERE publication.pattern = @pattern AND generation.model_version = @model
                """, ("pattern", identity.Pattern.ToString()), ("model", modelVersion));

            if (await select.ExecuteScalarAsync(ct).ConfigureAwait(false) is not long generation)
                return RequestError.Unavailable("The PostgreSQL balance projection has no compatible serving generation.");

            return await read(connection, transaction,
                CheckpointIdentity.ForVersion(identity.ComponentName, identity.Pattern, generation), ct).ConfigureAwait(false);
        }
        catch (Exception error) when (IsReadFailure(error))
        {
            ct.ThrowIfCancellationRequested();
            return ReadUnavailable(error);
        }
    }

    void EnsureReadablePattern(CheckpointIdentity identity)
    {
        ArgumentNullException.ThrowIfNull(identity);
        var configured = _declaration.Checkpoint;

        if (identity.Pattern.IsTenantTemplate || identity.ComponentName != _declaration.Name ||
            identity.Pattern != (configured.Pattern.IsTenantTemplate ? configured.BindTenant(new TenantId(identity.Pattern.Realm)).Pattern :
                configured.Pattern))
        {
            throw new ArgumentException("Use a bound source for the configured PostgreSQL balance projection.", nameof(identity));
        }
    }

    static async ValueTask CommitDurablyAsync(DbTransaction transaction, CancellationToken ct)
    {
        await RequireSynchronousCommitAsync(transaction, ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
    }

    static async ValueTask RequireSynchronousCommitAsync(DbTransaction transaction, CancellationToken ct)
    {
        await using var durability = Command(transaction.Connection!, transaction, "SET LOCAL synchronous_commit = on");
        _ = await durability.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    static long? NullableInt64(DbDataReader row, int ordinal) => row.IsDBNull(ordinal) ? null : row.GetInt64(ordinal);

    static ProjectionConcurrencyException VersionChanged() =>
        new("The PostgreSQL balance projection generation or its ownership changed.");

    static InvalidOperationException IncompleteSource() =>
        new("The PostgreSQL balance projection cannot verify the retained replay source.");

    readonly record struct Publication(long? Active, long? Latest)
    {
        public bool Owns(long generation) => Active == generation || Latest == generation;
    }

    sealed record GenerationBuild(
        long ModelVersion,
        long? Predecessor,
        EventCursor Target,
        DomainEventPosition? TargetSource,
        string Owner,
        long Fence
    );

    sealed record PreparedGeneration(
        CheckpointIdentity Identity,
        long Version,
        GenerationBuild Build,
        IProjectionRebuildSource Source,
        IDomainEventReader Reader
    );
}
