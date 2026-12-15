using System.Text;
using System.Text.Json;

namespace Cntryl.Portia;

/// <summary>
/// Persists operational evidence alongside the existing Fitz checkpoint keys. Every mutation uses
/// a short synchronous resource transaction; no application handler runs in these transactions.
/// </summary>
public sealed partial class FitzOperationalStore : IOperationalStore, IOperationalReactionCheckpointStore,
    IOperationalNotificationHealthStore
{
    readonly IKvClient _client;
    readonly string _route;
    readonly TimeProvider _clock;
    readonly HashSet<OperationalScope> _notificationScopes;

    /// <summary>Creates a journal using the application-configured checkpoint base route.</summary>
    public FitzOperationalStore(IKvClient client, string checkpointBaseRoute)
        : this(client, checkpointBaseRoute, [])
    {
    }

    internal FitzOperationalStore(
        IKvClient client,
        string checkpointBaseRoute,
        IReadOnlyCollection<OperationalScope> notificationScopes,
        TimeProvider? clock = null
    )
    {
        _clock = clock ?? TimeProvider.System;
        _notificationScopes = [.. notificationScopes];
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _route = FitzKvCheckpoints.Route(checkpointBaseRoute, nameof(checkpointBaseRoute));
    }

    /// <inheritdoc />
    public async ValueTask<OperationalProcessorState?> ReadAsync(
        OperationalTarget target,
        CancellationToken ct = default
    )
    {
        var result = await FitzKvCheckpoints.GetAsync(
            _client, FitzKvCheckpoints.WorkloadRoute(_route, target.Identity), Key(target), ct).ConfigureAwait(false);
        return DecodeState(result, target);
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<OperationalProcessorState>> ListAsync(
        OperationalScope scope,
        CancellationToken ct = default
    )
    {
        var matching = await ListTargetsAsync(scope, ct).ConfigureAwait(false);
        var results = await _client.GetBatchAsync(matching.Select(target =>
                new KvGetBatchRequest(FitzKvCheckpoints.WorkloadRoute(_route, target.Identity), Key(target))).ToArray(), ct)
            .ConfigureAwait(false);

        if (results.Count != matching.Length)
            throw new InvalidDataException("Fitz returned an invalid number of results for the operational state batch.");

        var states = new List<OperationalProcessorState>();

        for (var index = 0; index < matching.Length; index++)
        {
            if (DecodeState(results[index], matching[index]) is { } state)
                states.Add(state);
        }


        return states;
    }

    /// <inheritdoc />
    public async ValueTask<bool> CompareExchangeAsync(
        OperationalProcessorState replacement,
        long expectedRevision,
        Guid expectedOwner,
        CancellationToken ct = default
    )
    {
        ArgumentNullException.ThrowIfNull(replacement);
        ValidateRevision(replacement, expectedRevision);
        var identity = replacement.Target.Identity;
        // A discoverable pointer is written first. A crash may leave a pointer to absent evidence,
        // which List ignores; it can never leave a running workload undiscoverable.

        if (expectedRevision == 0)
            await AddIndexAsync(replacement.Target, ct).ConfigureAwait(false);

        return await WriteAsync(identity, async tx =>
        {
            var actual = await ReadStateAsync(tx, replacement.Target, ct).ConfigureAwait(false);

            if (!Matches(actual, expectedRevision, expectedOwner))
                return false;

            await PutBlockTransitionAsync(tx, actual, replacement, ct).ConfigureAwait(false);
            await PutStateAsync(tx, replacement, ct).ConfigureAwait(false);
            return true;
        }, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public ValueTask<ProjectionCheckpoint> LoadAsync(CheckpointIdentity identity, CancellationToken ct = default)
        => FitzKvCheckpoints.LoadAsync(_client, FitzKvCheckpoints.WorkloadRoute(_route, identity), identity, ct);

    /// <summary>Rejects writes without the owning worker's fenced completion receipt.</summary>
    public ValueTask SaveAsync(
        CheckpointIdentity identity,
        ProjectionCheckpoint checkpoint,
        CancellationToken ct = default
    )
        => ValueTask.FromException(new InvalidOperationException(
            "Operational reactor progress must commit through its owning worker and completion receipt."));

    /// <inheritdoc />
    public async ValueTask<bool> CommitAsync(
        OperationalProcessorState replacement,
        long expectedRevision,
        Guid ownerSession,
        Guid attemptId,
        string? expectedCheckpoint,
        string? nextCheckpoint,
        CancellationToken ct = default
    )
    {
        ArgumentNullException.ThrowIfNull(replacement);
        ValidateRevision(replacement, expectedRevision);
        var identity = replacement.Target.Identity;
        return await WriteAsync(identity, async tx =>
        {
            var actual = await ReadStateAsync(tx, replacement.Target, ct).ConfigureAwait(false);

            if (!Matches(actual, expectedRevision, ownerSession)
                || actual!.Attempts.SingleOrDefault(a => a.Id == attemptId) is not
                { Outcome: OperationalAttemptOutcomes.Running } attempt
                || attempt.OwnerSession != ownerSession || attempt.ExpectedCheckpoint != expectedCheckpoint)
            {
                return false;
            }

            var stored = await tx.GetAsync(FitzKvCheckpoints.Key(identity), ct).ConfigureAwait(false);
            var checkpoint = stored is KvFound { Value: var storedBytes }
                ? FitzKvCheckpoints.Decode(storedBytes.Span).Value
                : null;

            if (checkpoint != expectedCheckpoint)
                throw new OperationalCheckpointConflictException();

            var receipt = replacement.Attempts.Single(a => a.Id == attemptId);

            if (replacement.OwnerSession != ownerSession || replacement.Checkpoint != nextCheckpoint
                                                         || receipt.Outcome != OperationalAttemptOutcomes.Committed ||
                                                         receipt.NextCheckpoint != nextCheckpoint
                                                         || receipt.OwnerSession != ownerSession ||
                                                         receipt.StartedAt != attempt.StartedAt
                                                         || attempt.NextCheckpoint != nextCheckpoint
                                                         || receipt.ExpectedCheckpoint != expectedCheckpoint ||
                                                         !receipt.Sources.SequenceEqual(attempt.Sources)
                                                         || replacement.Settings != actual.Settings)
            {
                throw new ArgumentException("A reactor commit requires its matching completion receipt.",
                    nameof(replacement));
            }

            await tx.PutAsync(FitzKvCheckpoints.Key(identity), FitzKvCheckpoints.Encode(
                    nextCheckpoint is null ? EventCursor.Start : new EventCursor(nextCheckpoint)), ct)
                .ConfigureAwait(false);
            await PutBlockTransitionAsync(tx, actual, replacement, ct).ConfigureAwait(false);
            await PutStateAsync(tx, replacement, ct).ConfigureAwait(false);
            return true;
        }, ct).ConfigureAwait(false);
    }

    static void ValidateRevision(OperationalProcessorState replacement, long expectedRevision)
    {
        if (replacement.Revision != checked(expectedRevision + 1))
        {
            throw new ArgumentException("An operational transition must advance the revision exactly once.",
                nameof(replacement));
        }
    }

    static bool Matches(OperationalProcessorState? actual, long revision, Guid owner)
        => actual is null
            ? revision == 0 && owner == Guid.Empty
            : actual.Revision == revision && actual.OwnerSession == owner;

    static ReadOnlyMemory<byte> Key(OperationalTarget target) => Encoding.UTF8.GetBytes(
        "operations-v1\0" + Encoding.UTF8.GetString(FitzKvCheckpoints.Key(target.Identity).Span)
                          + "\0" + (target.Scope.Tenant is null ? "global" : "tenant:" + target.Scope.Tenant));

    static async ValueTask<OperationalProcessorState?> ReadStateAsync(
        IKvTransaction tx,
        OperationalTarget target,
        CancellationToken ct
    )
        => DecodeState(await tx.GetAsync(Key(target), ct).ConfigureAwait(false), target);

    static OperationalProcessorState? DecodeState(KvGetResult value, OperationalTarget target)
    {
        var state = value is KvFound { Value: var valueBytes }
            ? JsonSerializer.Deserialize(valueBytes.Span,
                FitzJsonContext.Default.OperationalProcessorState)
            : null;

        if (state is not null && state.Target != target)
            throw new InvalidDataException("The operational document does not match the requested target.");

        return state;
    }

    static async ValueTask PutStateAsync(IKvTransaction tx, OperationalProcessorState state, CancellationToken ct)
        => await tx.PutAsync(Key(state.Target), JsonSerializer.SerializeToUtf8Bytes(state,
            FitzJsonContext.Default.OperationalProcessorState), ct).ConfigureAwait(false);

    string IndexRoute(OperationalScope scope) => FitzKvCheckpoints.WorkloadRoute(_route,
        "portia-operations-index", scope.Tenant is null ? "global" : "tenant:" + scope.Tenant);

    internal async ValueTask<OperationalTarget[]> ListTargetsAsync(OperationalScope scope, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(scope);
        scope.Validate();
        var index = await FitzKvCheckpoints.GetAsync(_client, IndexRoute(scope), IndexKey(scope), ct)
            .ConfigureAwait(false);
        return index is KvFound found
            ? JsonSerializer.Deserialize(found.Value.Span, FitzJsonContext.Default.OperationalTargetArray)!
                .Where(target => target.Scope == scope).ToArray()
            : [];
    }

    static ReadOnlyMemory<byte> IndexKey(OperationalScope scope)
        => Encoding.UTF8.GetBytes(
            "operations-index-v1\0" + (scope.Tenant is null ? "global" : "tenant:" + scope.Tenant));

    async ValueTask AddIndexAsync(OperationalTarget target, CancellationToken ct)
    {
        await using var tx = await _client.BeginAsync(IndexRoute(target.Scope), KvMode.ReadWrite, ct)
            .ConfigureAwait(false);
        var value = await tx.GetAsync(IndexKey(target.Scope), ct).ConfigureAwait(false);
        var existing = value is KvFound { Value: var valueBytes }
            ? JsonSerializer.Deserialize(valueBytes.Span,
                FitzJsonContext.Default.OperationalTargetArray)!
            : [];

        if (existing.Contains(target))
            return;

        await tx.PutAsync(IndexKey(target.Scope), JsonSerializer.SerializeToUtf8Bytes(
                existing.Append(target).ToArray(), FitzJsonContext.Default.OperationalTargetArray), ct)
            .ConfigureAwait(false);
        await tx.CommitAsync(KvDurability.Sync, ct).ConfigureAwait(false);
    }

    async ValueTask<bool> WriteAsync(
        CheckpointIdentity identity,
        Func<IKvTransaction, ValueTask<bool>> write,
        CancellationToken ct
    )
    {
        var tx = await FitzKvCheckpoints.BeginAsync(_client, FitzKvCheckpoints.WorkloadRoute(_route, identity),
            KvMode.ReadWrite, "Operations", identity, ct).ConfigureAwait(false);
        var committed = false;

        try
        {
            if (!await write(tx).ConfigureAwait(false))
                return false;

            await tx.CommitAsync(KvDurability.Sync, ct).ConfigureAwait(false);
            committed = true;
            return true;
        }
        catch
        {
            await FitzKvCheckpoints.RollbackAsync(tx).ConfigureAwait(false);
            throw;
        }
        finally
        {
            try
            {
                await tx.DisposeAsync().ConfigureAwait(false);
            }
            catch when (committed)
            {
                /* The receipt already proves the journal commit. */
            }
        }
    }
}
