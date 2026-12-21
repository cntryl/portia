using System.Text;

namespace Cntryl.Portia;

/// <summary>
///     Persists reactor checkpoints in Fitz KV — an <see cref="IProjectionCheckpointStore" /> for
///     applications that already depend on <c>Portia.Fitz</c> and would rather not stand up a second
///     persistence technology just to survive a restart. Projector checkpoints instead belong to
///     <see cref="FitzKvProjectionStore" />, which commits them atomically with projection data; this type
///     is for reactors, whose checkpoint and effects are never part of one transaction.
/// </summary>
/// <remarks>
///     One instance of this store serves every reactor the app registers, because
///     <see cref="PortiaFitzBuilder.UseKvCheckpoints(string)" /> resolves to a single
///     <see cref="IProjectionCheckpointStore" /> for the whole app. Fitz KV locks a resource
///     exclusively for a ReadWrite transaction's whole lifetime rather than the keys it touches, so
///     transacting against the configured route directly would make any two reactors' saves — or two
///     tenants of one reactor, which share its name and run concurrently — contend for that one lock
///     purely because they share this store, not because they touch the same data. Every transaction here instead targets <see cref="FitzKvCheckpoints.WorkloadRoute(string, CheckpointIdentity)" />,
///     one resource per reactor per tenant, so no two reactor workloads ever share a resource lock.
///     Commits default to <see cref="KvDurability.Buffered" />; a crash can rewind progress and
///     replay external effects. Applications can explicitly select <see cref="KvDurability.Sync" />.
/// </remarks>
/// <param name="client">The Fitz KV client to open transactions against.</param>
/// <param name="route">The Fitz KV base route this store's reactor checkpoints live under.</param>
public sealed class FitzKvCheckpointStore(IKvClient client, string route) :
    IProjectionCheckpointStore, IConditionalProjectionCheckpointStore, IReactionCheckpointSourceStore
{
    readonly IKvClient _client = client ?? throw new ArgumentNullException(nameof(client));

    readonly string _route = FitzKvCheckpoints.Route(route, nameof(route));
    readonly KvDurability _durability = KvDurability.Buffered;

    /// <summary>Creates a checkpoint store with an explicit KV persistence choice.</summary>
    /// <param name="client">The Fitz KV client.</param>
    /// <param name="route">The checkpoint base route.</param>
    /// <param name="durability">The persistence requested when committing progress.</param>
    public FitzKvCheckpointStore(IKvClient client, string route, KvDurability durability) : this(client, route)
        => _durability = FitzKvCheckpoints.RequireDurability(durability);

    async ValueTask IConditionalProjectionCheckpointStore.SaveAsync(
        CheckpointIdentity identity,
        ProjectionCheckpoint expected,
        ProjectionCheckpoint checkpoint,
        CancellationToken ct
    )
        => await SaveCoreAsync(identity, expected, checkpoint, ct).ConfigureAwait(false);

    ValueTask IReactionCheckpointSourceStore.SaveAsync(
        CheckpointIdentity identity,
        ProjectionCheckpoint expected,
        ProjectionCheckpoint checkpoint,
        DomainEventPosition source,
        CancellationToken ct
    ) => SaveCoreAsync(identity, expected, checkpoint, ct, source);

    async ValueTask<DomainEventPosition?> IReactionCheckpointSourceStore.ReadCheckpointSourceAsync(
        CheckpointIdentity identity,
        ProjectionCheckpoint checkpoint,
        CancellationToken ct
    )
    {
        var route = FitzKvCheckpoints.WorkloadRoute(_route, identity);
        var receipt = await FitzKvCheckpoints.GetAsync(_client, route, SourceKey(identity), ct).ConfigureAwait(false);
        var (saved, source) = FitzKvProjectionStore.DecodeProgress(receipt, identity);
        return saved == checkpoint ? source : null;
    }

    static ReadOnlyMemory<byte> SourceKey(CheckpointIdentity identity) =>
        Encoding.UTF8.GetBytes(string.Join('\0', "reaction-source", identity.ComponentName, identity.Pattern));

    /// <inheritdoc />
    public ValueTask<ProjectionCheckpoint> LoadAsync(CheckpointIdentity identity, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(identity);
        return FitzKvCheckpoints.LoadAsync(_client, FitzKvCheckpoints.WorkloadRoute(_route, identity),
            identity, ct);
    }

    /// <inheritdoc />
    public async ValueTask SaveAsync(
        CheckpointIdentity identity,
        ProjectionCheckpoint checkpoint,
        CancellationToken ct = default
    )
        => await SaveCoreAsync(identity, null, checkpoint, ct).ConfigureAwait(false);

    async ValueTask SaveCoreAsync(
        CheckpointIdentity identity,
        ProjectionCheckpoint? expected,
        ProjectionCheckpoint checkpoint,
        CancellationToken ct,
        DomainEventPosition? source = null
    )
    {
        ArgumentNullException.ThrowIfNull(identity);
        var componentRoute = FitzKvCheckpoints.WorkloadRoute(_route, identity);
        var tx = await FitzKvCheckpoints
            .BeginAsync(_client, componentRoute, KvMode.ReadWrite, "Checkpoint", identity, ct).ConfigureAwait(false);
        var failed = false;

        try
        {
            if (expected is { } expectedCheckpoint)
            {
                var stored = await tx.GetAsync(FitzKvCheckpoints.Key(identity), ct).ConfigureAwait(false);
                var actual = stored is KvFound { Value: var storedBytes }
                    ? new ProjectionCheckpoint(FitzKvCheckpoints.Decode(storedBytes.Span))
                    : ProjectionCheckpoint.Start;

                if (actual != expectedCheckpoint)
                {
                    throw new ProjectionConcurrencyException(
                        $"Checkpoint for '{identity.ComponentName}' changed from the expected value before save.");
                }
            }

            await tx.PutAsync(FitzKvCheckpoints.Key(identity), FitzKvCheckpoints.Encode(checkpoint.Cursor), ct)
                .ConfigureAwait(false);

            if (source is not null)
            {
                await tx.PutAsync(SourceKey(identity), FitzKvProjectionStore.EncodeProgress(checkpoint, source), ct)
                    .ConfigureAwait(false);
            }

            await tx.CommitAsync(_durability, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            failed = true;
            await FitzKvCheckpoints.RollbackAsync(tx).ConfigureAwait(false);

            if (ex is KvException { DomainCode: FitzErrorCodes.KvIsolationConflict })
            {
                throw FitzKvCheckpoints.Conflict("Checkpoint", identity, ex);
            }
            else
            {
                throw;
            }
        }
        finally
        {
            try
            {
                await tx.DisposeAsync().ConfigureAwait(false);
            }
            catch when (failed)
            {
                // Cleanup must not replace the put or commit failure seen by the caller.
            }
        }
    }
}
