using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Cntryl.Portia;

public abstract partial class FitzKvProjectionStore
{
    const int VersionFormat = 1;
    static readonly ReadOnlyMemory<byte> ManifestKey = "portia-projection-versions\0"u8.ToArray();
    static readonly ReadOnlyMemory<byte> FenceKey = "portia-projection-fence\0"u8.ToArray();
    PreparedGeneration? _prepared;

    ProjectionRebuildStrategy IVersionedProjectionStore.RebuildStrategy => ProjectionRebuildStrategy.SideBySide;
    long? IVersionedProjectionStore.ModelVersion => _projector.ModelVersion;

    void IVersionedProjectionStore.ValidateVersion(long? version)
    {
        if (_projector.Checkpoint.Version != version ||
            version is not null && _projector.RebuildStrategy != ProjectionRebuildStrategy.SideBySide)
        {
            throw new InvalidOperationException(
                $"Fitz projector '{_componentName}' requires a matching side-by-side version declaration.");
        }
    }

    async ValueTask IVersionedProjectionStore.PrepareVersionAsync(
        CheckpointIdentity identity,
        long version,
        ProjectionVersionOwner owner,
        IDomainEventReader reader,
        CancellationToken ct
    )
    {
        ValidateDeclaredGeneration(identity);

        if (identity.Version != version || reader is not IProjectionRebuildSource source)
            throw new InvalidOperationException("Versioned Fitz processing requires a matching generation and a replay-capable source.");

        var modelVersion = _projector.ModelVersion!.Value;
        var route = FitzKvCheckpoints.VersionRoute(_route, identity);
        var snapshot = await LoadManifestAsync(route, ct).ConfigureAwait(false);
        var previous = FindGeneration(snapshot, version);

        if (previous is not null && previous.Owner == owner.Id && previous.ModelVersion == modelVersion)
        {
            await VerifyCurrentWriteFenceAsync(identity, previous, ct).ConfigureAwait(false);

            if (snapshot.Candidate == previous)
                await VerifyTargetAsync(identity, previous, source, ct).ConfigureAwait(false);

            owner.Fence = previous.Fence;
            _prepared = new PreparedGeneration(identity, route, previous, source, reader);
            return;
        }

        await using var transaction = await FitzKvCheckpoints.BeginAsync(_client, route, KvMode.ReadWrite,
            "Projection generation claim", identity, ct).ConfigureAwait(false);
        var manifest = DecodeManifest(await transaction.GetAsync(ManifestKey, ct).ConfigureAwait(false));
        previous = FindGeneration(manifest, version);
        var active = manifest.Active?.Generation == version;

        if (!active && (manifest.Active?.Generation >= version || manifest.Candidate?.Generation > version) ||
            previous is not null && previous.ModelVersion != modelVersion)
        {
            throw VersionChanged();
        }

        if (!active && previous is not null)
            await VerifyTargetAsync(identity, previous, source, ct).ConfigureAwait(false);

        var target = previous is null
            ? await source.CaptureRebuildTargetAsync(identity.Pattern, ct).ConfigureAwait(false)
            : DecodeTarget(previous.Target);
        var targetSource = previous is null
            ? await source.ReadRebuildTargetAsync(identity.Pattern, target, ct).ConfigureAwait(false)
            : previous.TargetSource;

        if (previous is null && manifest.Active is { } serving)
        {
            var servingIdentity = GenerationIdentity(identity, serving.Generation);
            var (checkpoint, evidence) = await GetCommittedProgressAsync(servingIdentity, ct).ConfigureAwait(false);

            if (source.Compare(identity.Pattern, target, checkpoint.Cursor) < 0)
                throw IncompleteSource();

            await VerifyProgressSourceAsync(checkpoint, evidence, reader, ct).ConfigureAwait(false);
        }

        if (previous is null && manifest.Candidate is { } discarded)
        {
            var discardedTarget = DecodeTarget(discarded.Target);

            if (source.Compare(identity.Pattern, target, discardedTarget) < 0)
                throw IncompleteSource();

            await VerifyTargetAsync(identity, discarded, source, ct).ConfigureAwait(false);
            await SealAsync(GenerationIdentity(identity, discarded.Generation), discarded, null, ct).ConfigureAwait(false);
        }

        var fence = await ClaimWriteFenceAsync(identity, owner, previous?.Fence, modelVersion, ct).ConfigureAwait(false);
        var next = new FitzProjectionBuild(version, modelVersion, owner.Id, fence,
            previous is null ? manifest.Active?.Generation : previous.Predecessor, target.ToString(), targetSource);
        manifest = active ? manifest with { Active = next } : manifest with { Candidate = next };

        await transaction.PutAsync(ManifestKey,
            JsonSerializer.SerializeToUtf8Bytes(manifest, FitzJsonContext.Default.FitzProjectionVersionManifest), ct)
            .ConfigureAwait(false);
        await transaction.CommitAsync(KvDurability.Sync, ct).ConfigureAwait(false);
        _prepared = new PreparedGeneration(identity, route, next, source, reader);
    }

    async ValueTask<long> ClaimWriteFenceAsync(
        CheckpointIdentity identity,
        ProjectionVersionOwner owner,
        long? recordedFence,
        long modelVersion,
        CancellationToken ct
    )
    {
        // Lock order is publication resource followed by a generation resource. Projection batches
        // lock only their generation. The native fence and any model write share that resource.
        await using var transaction = await FitzKvCheckpoints.BeginAsync(_client,
            FitzKvCheckpoints.ProjectionRoute(_route, identity), KvMode.ReadWrite,
            "Projection generation fence", identity, ct).ConfigureAwait(false);
        var current = await ReadFenceAsync(transaction, ct).ConfigureAwait(false);

        if (current is { } existing && (existing.Sealed || existing.ModelVersion != modelVersion))
            throw VersionChanged();

        if (current is { } prior && prior.Owner == owner.Id && prior.Fence >= recordedFence.GetValueOrDefault())
        {
            owner.Fence = prior.Fence;
            return prior.Fence;
        }

        var fence = checked(Math.Max(current?.Fence ?? 0, recordedFence ?? 0) + 1);

        if (owner.Fence is { } attempted && attempted != fence)
            throw VersionChanged();

        owner.Fence = fence;
        await PutFenceAsync(transaction, new FitzProjectionGenerationFence(VersionFormat, owner.Id, fence, modelVersion, false), ct)
            .ConfigureAwait(false);
        await transaction.CommitAsync(KvDurability.Sync, ct).ConfigureAwait(false);
        return fence;
    }

    async ValueTask ValidateWriteFenceAsync(IKvTransaction transaction, CheckpointIdentity identity, CancellationToken ct)
    {
        if (_prepared is not { } prepared || prepared.Identity != identity)
            throw VersionChanged();

        ValidateWriteFence(await ReadFenceAsync(transaction, ct).ConfigureAwait(false), prepared.Build);
    }

    async ValueTask VerifyCurrentWriteFenceAsync(CheckpointIdentity identity, FitzProjectionBuild build, CancellationToken ct)
    {
        // The resource fence can advance before a takeover updates the manifest.
        var stored = await FitzKvCheckpoints.GetAsync(_client, FitzKvCheckpoints.ProjectionRoute(_route, identity), FenceKey, ct)
            .ConfigureAwait(false);
        ValidateWriteFence(DecodeFence(stored), build);
    }

    void ValidateWriteFence(FitzProjectionGenerationFence? fence, FitzProjectionBuild build)
    {
        if (fence is not { Sealed: false } ||
            fence.Owner != build.Owner || fence.Fence != build.Fence || fence.ModelVersion != build.ModelVersion)
        {
            throw VersionChanged();
        }
    }

    async ValueTask IVersionedProjectionStore.ActivateVersionAsync(
        ProjectionCheckpoint checkpoint,
        bool sourceDrained,
        CancellationToken ct
    )
    {
        var prepared = _prepared ?? throw VersionChanged();
        var (identity, route, build, source, reader) = prepared;
        var target = DecodeTarget(build.Target);

        if (source.Compare(identity.Pattern, checkpoint.Cursor, target) < 0)
        {
            if (sourceDrained)
                throw IncompleteSource();

            return;
        }

        var manifest = await LoadManifestAsync(route, ct).ConfigureAwait(false);

        if (manifest.Active == build)
        {
            await VerifyCurrentWriteFenceAsync(identity, build, ct).ConfigureAwait(false);
            return;
        }

        await using var transaction = await FitzKvCheckpoints.BeginAsync(_client, route, KvMode.ReadWrite,
            "Projection generation publication", identity, ct).ConfigureAwait(false);
        manifest = DecodeManifest(await transaction.GetAsync(ManifestKey, ct).ConfigureAwait(false));

        if (manifest.Active == build)
        {
            await VerifyCurrentWriteFenceAsync(identity, build, ct).ConfigureAwait(false);
            return;
        }

        if (manifest.Candidate != build || manifest.Active?.Generation != build.Predecessor)
            throw VersionChanged();

        await using var candidate = await BeginReadAsync(identity, ct).ConfigureAwait(false);
        ValidateWriteFence(await ReadFenceAsync(candidate, ct).ConfigureAwait(false), build);
        var (durable, evidence) = await ReadProgressAsync(candidate, identity, ct).ConfigureAwait(false);

        if (durable != checkpoint)
            throw VersionChanged();

        await VerifyTargetAsync(identity, build, source, ct).ConfigureAwait(false);
        await VerifyProgressSourceAsync(durable, evidence, reader, ct).ConfigureAwait(false);

        // A publication that loses its acknowledgment can be retried. A predecessor already fenced
        // by an interrupted publication stays readable, but its obsolete writer cannot reopen it.
        if (manifest.Active is { } serving)
            await SealAsync(GenerationIdentity(identity, serving.Generation), serving, reader, ct).ConfigureAwait(false);

        await transaction.PutAsync(ManifestKey, JsonSerializer.SerializeToUtf8Bytes(
            manifest with { Active = build, Candidate = null }, FitzJsonContext.Default.FitzProjectionVersionManifest), ct)
            .ConfigureAwait(false);
        await transaction.CommitAsync(KvDurability.Sync, ct).ConfigureAwait(false);
    }

    async ValueTask SealAsync(
        CheckpointIdentity identity,
        FitzProjectionBuild serving,
        IDomainEventReader? predecessorSource,
        CancellationToken ct
    )
    {
        await using var transaction = await FitzKvCheckpoints.BeginAsync(_client,
            FitzKvCheckpoints.ProjectionRoute(_route, identity), KvMode.ReadWrite, "Projection writer retirement", identity, ct)
            .ConfigureAwait(false);

        if (await ReadFenceAsync(transaction, ct).ConfigureAwait(false) is not { } fence ||
            fence.ModelVersion != serving.ModelVersion || fence.Fence < serving.Fence)
        {
            throw VersionChanged();
        }

        if (predecessorSource is not null)
        {
            // A live predecessor can advance past the candidate's captured target before cutover.
            var (checkpoint, evidence) = await ReadProgressAsync(transaction, identity, ct).ConfigureAwait(false);
            await VerifyProgressSourceAsync(checkpoint, evidence, predecessorSource, ct).ConfigureAwait(false);
        }

        if (fence.Sealed)
            return;

        await PutFenceAsync(transaction, fence with { Sealed = true }, ct).ConfigureAwait(false);
        await transaction.CommitAsync(KvDurability.Sync, ct).ConfigureAwait(false);
    }

    /// <summary>Materializes a query from the active generation when it has the declared model shape.</summary>
    /// <typeparam name="T">The fully materialized query result.</typeparam>
    /// <param name="identity">The bound, configured projection identity.</param>
    /// <param name="query">Reads the selected generation within its pinned native snapshot.</param>
    /// <param name="ct">Cancels the read.</param>
    /// <returns>The query result, or retryable unavailability when no compatible generation is published.</returns>
    protected async ValueTask<Result<T>> ReadServingAsync<T>(
        CheckpointIdentity identity,
        Func<IKvTransaction, CheckpointIdentity, CancellationToken, ValueTask<Result<T>>> query,
        CancellationToken ct = default
    )
    {
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentNullException.ThrowIfNull(query);
        ValidateDeclaredGeneration(identity);

        var manifest = await LoadManifestAsync(FitzKvCheckpoints.VersionRoute(_route, identity), ct).ConfigureAwait(false);

        if (manifest.Active is not { } serving || serving.ModelVersion != _projector.ModelVersion)
            return Unavailable();

        var pinned = GenerationIdentity(identity, serving.Generation);
        await using var transaction = await BeginReadAsync(pinned, ct).ConfigureAwait(false);
        var fence = await ReadFenceAsync(transaction, ct).ConfigureAwait(false);

        if (fence is null || fence.ModelVersion != serving.ModelVersion || fence.Fence < serving.Fence)
            return Unavailable();

        return await query(transaction, pinned, ct).ConfigureAwait(false);

        Result<T> Unavailable() => RequestError.Unavailable(
            $"Fitz projector '{_componentName}' has no compatible serving generation.");
    }

    async ValueTask VerifyTargetAsync(
        CheckpointIdentity identity,
        FitzProjectionBuild build,
        IProjectionRebuildSource source,
        CancellationToken ct
    )
    {
        var evidence = await source.ReadRebuildTargetAsync(identity.Pattern, DecodeTarget(build.Target), ct).ConfigureAwait(false);

        if (evidence != build.TargetSource)
            throw IncompleteSource();
    }

    async ValueTask VerifyProgressSourceAsync(
        ProjectionCheckpoint checkpoint,
        DomainEventPosition? evidence,
        IDomainEventReader reader,
        CancellationToken ct
    )
    {
        if (checkpoint != ProjectionCheckpoint.Start &&
            (evidence is null || !await evidence.MatchesAsync(reader, ct).ConfigureAwait(false)))
        {
            throw IncompleteSource();
        }
    }

    async ValueTask<(ProjectionCheckpoint Checkpoint, DomainEventPosition? Source)> GetCommittedProgressAsync(
        CheckpointIdentity identity,
        CancellationToken ct
    ) => DecodeProgress(await FitzKvCheckpoints.GetAsync(_client,
        FitzKvCheckpoints.ProjectionRoute(_route, identity), FitzKvCheckpoints.Key(identity), ct).ConfigureAwait(false), identity);

    async ValueTask<FitzProjectionVersionManifest> LoadManifestAsync(string route, CancellationToken ct) =>
        DecodeManifest(await FitzKvCheckpoints.GetAsync(_client, route, ManifestKey, ct).ConfigureAwait(false));

    static FitzProjectionVersionManifest DecodeManifest(KvGetResult result)
    {
        var manifest = Decode(result, FitzJsonContext.Default.FitzProjectionVersionManifest);

        if (manifest is null)
            return new FitzProjectionVersionManifest(VersionFormat, null, null);

        if (manifest.Format != VersionFormat || !Valid(manifest.Active) || !Valid(manifest.Candidate) ||
            manifest.Candidate is { } candidate &&
            (candidate.Predecessor != manifest.Active?.Generation || candidate.Generation <= manifest.Active?.Generation))
        {
            throw InvalidVersionRecord();
        }

        return manifest;

        static bool Valid(FitzProjectionBuild? value) => value is null ||
            value.Generation > 0 && value.ModelVersion > 0 && value.Fence > 0 && !string.IsNullOrEmpty(value.Owner) &&
            value.Target is { } target && (target.Length == 0) == (value.TargetSource is null);
    }

    static async ValueTask<FitzProjectionGenerationFence?> ReadFenceAsync(IKvTransaction transaction, CancellationToken ct) =>
        DecodeFence(await transaction.GetAsync(FenceKey, ct).ConfigureAwait(false));

    static FitzProjectionGenerationFence? DecodeFence(KvGetResult result)
    {
        var fence = Decode(result, FitzJsonContext.Default.FitzProjectionGenerationFence);

        if (fence is { } value &&
            (value.Format != VersionFormat || value.ModelVersion <= 0 || value.Fence <= 0 || string.IsNullOrEmpty(value.Owner)))
        {
            throw InvalidVersionRecord();
        }

        return fence;
    }

    static Task PutFenceAsync(IKvTransaction transaction, FitzProjectionGenerationFence fence, CancellationToken ct) =>
        transaction.PutAsync(FenceKey, JsonSerializer.SerializeToUtf8Bytes(fence, FitzJsonContext.Default.FitzProjectionGenerationFence), ct);

    static T? Decode<T>(KvGetResult result, JsonTypeInfo<T> type) where T : class
    {
        if (result is not KvFound found)
            return null;

        try
        {
            return JsonSerializer.Deserialize(found.Value.Span, type) ?? throw InvalidVersionRecord();
        }
        catch (JsonException error)
        {
            throw InvalidVersionRecord(error);
        }
    }

    static InvalidDataException InvalidVersionRecord(Exception? inner = null) =>
        new("Fitz returned an unsupported projection generation record.", inner);

    static CheckpointIdentity GenerationIdentity(CheckpointIdentity identity, long generation) =>
        CheckpointIdentity.ForVersion(identity.ComponentName, identity.Pattern, generation);

    static EventCursor DecodeTarget(string target) => target.Length == 0 ? EventCursor.Start : new EventCursor(target);

    static FitzProjectionBuild? FindGeneration(FitzProjectionVersionManifest manifest, long generation) =>
        manifest.Active?.Generation == generation ? manifest.Active :
        manifest.Candidate?.Generation == generation ? manifest.Candidate : null;

    void ValidateDeclaredGeneration(CheckpointIdentity identity)
    {
        var declaration = _projector.Checkpoint;

        if (declaration.Pattern.IsTenantTemplate)
            declaration = declaration.BindTenant(new TenantId(identity.Pattern.Realm));

        if (identity.Pattern.IsTenantTemplate || identity != declaration ||
            _projector.RebuildStrategy != ProjectionRebuildStrategy.SideBySide || _projector.ModelVersion is null)
        {
            throw new InvalidOperationException(
                $"Fitz projector '{_componentName}' requires its declared, bound side-by-side generation.");
        }
    }

    ProjectionConcurrencyException VersionChanged() =>
        new($"Fitz projector '{_componentName}' no longer owns the selected generation.");

    InvalidOperationException IncompleteSource() =>
        new($"Fitz projector '{_componentName}' could not verify its retained replay source.");

    sealed record PreparedGeneration(
        CheckpointIdentity Identity,
        string Route,
        FitzProjectionBuild Build,
        IProjectionRebuildSource Source,
        IDomainEventReader Reader
    );
}

sealed record FitzProjectionVersionManifest(int Format, FitzProjectionBuild? Active, FitzProjectionBuild? Candidate);

sealed record FitzProjectionBuild(
    long Generation,
    long ModelVersion,
    string Owner,
    long Fence,
    long? Predecessor,
    string Target,
    DomainEventPosition? TargetSource
);

sealed record FitzProjectionGenerationFence(int Format, string Owner, long Fence, long ModelVersion, bool Sealed);
