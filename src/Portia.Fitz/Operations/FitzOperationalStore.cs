using System.Runtime.CompilerServices;
using System.Text;

namespace Cntryl.Portia;

/// <summary>
/// Persists operational evidence alongside the existing Fitz checkpoint keys. Every mutation uses
/// a short synchronous resource transaction; no application handler runs in these transactions.
/// </summary>
public sealed partial class FitzOperationalStore : IOperationalStore, IOperationalReactionCheckpointStore,
    IOperationalNotificationHealthStore, IOwnedOperationalStore
{
    readonly IKvClient _client;
    readonly string _route;
    readonly TimeProvider _clock;
    readonly HashSet<OperationalScope> _notificationScopes;
    readonly FitzOperationalFrames _frames;
    readonly FitzOperationalIndexWriteGate _indexWrites = new();
    readonly ConditionalWeakTable<OperationalProcessorState, IReadOnlyList<FactReference>> _references = [];

    /// <summary>Creates a journal using the application-configured checkpoint base route.</summary>
    public FitzOperationalStore(IKvClient client, string checkpointBaseRoute)
        : this(client, checkpointBaseRoute, [])
    {
    }

    internal FitzOperationalStore(
        IKvClient client,
        string checkpointBaseRoute,
        IReadOnlyCollection<OperationalScope> notificationScopes,
        TimeProvider? clock = null,
        int frameSize = FitzLimits.MaxFrameSize
    )
    {
        _clock = clock ?? TimeProvider.System;
        _notificationScopes = [.. notificationScopes];
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _route = FitzKvCheckpoints.Route(checkpointBaseRoute, nameof(checkpointBaseRoute));
        _frames = new FitzOperationalFrames(frameSize);
    }

    /// <inheritdoc />
    public async ValueTask<OperationalProcessorState?> ReadAsync(
        OperationalTarget target,
        CancellationToken ct = default
    )
    {
        var request = StateRequest(target);
        var result = await ReadRootAsync(request, ct).ConfigureAwait(false);
        return await ReadListedStateAsync(result, target, request, ct).ConfigureAwait(false);
    }

    async ValueTask<OperationalProcessorState?> IOwnedOperationalStore.ReadCurrentAsync(
        OperationalTarget target,
        OperationalProcessorState? known,
        CancellationToken ct
    )
    {
        var request = StateRequest(target);
        var result = await ReadRootAsync(request, ct).ConfigureAwait(false);

        if (known is not null && result is KvFound found)
        {
            var header = FitzOperationalFacts.ReadHead(found.Value);

            if (TryReuseJournal(DecodeState(header, target), header.FactCount, known) is not null)
                return known;
        }

        return await ReadListedStateAsync(result, target, request, ct, remember: true).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<OperationalProcessorState>> ListAsync(
        OperationalScope scope,
        CancellationToken ct = default
    )
    {
        var matching = await ListTargetsAsync(scope, ct).ConfigureAwait(false);
        var requests = matching.Select(StateRequest).ToArray();
        var states = new List<OperationalProcessorState>();
        var retried = false;

        for (var offset = 0; offset < matching.Length;)
        {
            var frameSize = _frames.Size;
            var count = BatchCount(_frames.CanBatchResponses ? requests.AsSpan(offset) : requests.AsSpan(offset, 1),
                frameSize);
            IReadOnlyList<KvGetResult> results;

            try
            {
                results = await ReadBatchAsync(requests.AsMemory(offset, count), ct).ConfigureAwait(false);
            }
            catch (Exception exception) when (!retried && _frames.TryLower(exception, frameSize, ct))
            {
                retried = true;
                continue;
            }
            catch (Exception exception) when (FitzOperationalFrames.IsSizeRefusal(exception))
            {
                throw OperationalJournalSizeException.Refused(exception);
            }

            for (var index = 0; index < count; index++)
            {
                if (await ReadListedStateAsync(results[index], matching[offset + index], requests[offset + index], ct)
                        .ConfigureAwait(false) is { } state)
                {
                    states.Add(state);
                }
            }

            offset += count;
        }

        return states;
    }

    /// <inheritdoc />
    public async ValueTask<bool> CompareExchangeAsync(
        OperationalProcessorState replacement,
        long expectedRevision,
        Guid expectedOwner,
        CancellationToken ct = default
    ) => (await CompareExchangeCoreAsync(replacement, expectedRevision, expectedOwner, null, false, ct)
        .ConfigureAwait(false)).Accepted;

    ValueTask<OperationalWrite> IOwnedOperationalStore.CompareExchangeOwnedAsync(
        OperationalProcessorState replacement,
        OperationalProcessorState? expected,
        CancellationToken ct
    ) => CompareExchangeCoreAsync(replacement, expected?.Revision ?? 0, expected?.OwnerSession ?? Guid.Empty,
        expected, true, ct);

    async ValueTask<OperationalWrite> CompareExchangeCoreAsync(
        OperationalProcessorState replacement,
        long expectedRevision,
        Guid expectedOwner,
        OperationalProcessorState? known,
        bool remember,
        CancellationToken ct
    )
    {
        ArgumentNullException.ThrowIfNull(replacement);
        ValidateRevision(replacement, expectedRevision);
        var identity = replacement.Target.Identity;
        // A discoverable pointer is written first. A crash may leave a pointer to absent evidence,
        // which List ignores; it can never leave a running workload undiscoverable.

        if (expectedRevision == 0)
            await AddIndexAsync(replacement.Target, ct).ConfigureAwait(false);

        JournalWrite written = default;
        var exchanged = await WriteAsync(WorkloadRoute(identity), identity, async (tx, frameSize) =>
        {
            var key = Key(replacement.Target);
            var facts = new FitzOperationalFacts(tx, key, frameSize);
            var stored = await ReadJournalAsync(tx, facts, key, replacement.Target, ct, known).ConfigureAwait(false);
            var actual = stored.State;

            if (!Matches(actual, expectedRevision, expectedOwner))
                return false;

            await PutBlockTransitionAsync(tx, actual, replacement, ct).ConfigureAwait(false);
            written = await WriteJournalAsync(facts, stored, replacement, ct).ConfigureAwait(false);
            return true;
        }, ct).ConfigureAwait(false);

        if (remember && exchanged)
            _references.TryAdd(replacement, written.References);

        return new OperationalWrite(exchanged, exchanged ? written.Bytes : null);
    }

    /// <inheritdoc />
    public async ValueTask<ProjectionCheckpoint> LoadAsync(CheckpointIdentity identity, CancellationToken ct = default)
    {
        var request = new KvGetBatchRequest(WorkloadRoute(identity), FitzKvCheckpoints.Key(identity));
        return await ReadRootAsync(request, ct).ConfigureAwait(false) is KvFound found
            ? new ProjectionCheckpoint(FitzKvCheckpoints.Decode(found.Value.Span))
            : ProjectionCheckpoint.Start;
    }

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
    ) => (await CommitCoreAsync(replacement, expectedRevision, ownerSession, attemptId, expectedCheckpoint,
        nextCheckpoint, null, ct).ConfigureAwait(false)).Accepted;

    ValueTask<OperationalWrite> IOwnedOperationalStore.CommitOwnedAsync(
        OperationalProcessorState replacement,
        OperationalProcessorState expected,
        Guid attemptId,
        string? expectedCheckpoint,
        string? nextCheckpoint,
        CancellationToken ct
    ) => CommitCoreAsync(replacement, expected.Revision, expected.OwnerSession, attemptId, expectedCheckpoint,
        nextCheckpoint, expected, ct);

    async ValueTask<OperationalWrite> CommitCoreAsync(
        OperationalProcessorState replacement,
        long expectedRevision,
        Guid ownerSession,
        Guid attemptId,
        string? expectedCheckpoint,
        string? nextCheckpoint,
        OperationalProcessorState? known,
        CancellationToken ct
    )
    {
        ArgumentNullException.ThrowIfNull(replacement);
        ValidateRevision(replacement, expectedRevision);
        var identity = replacement.Target.Identity;
        JournalWrite written = default;
        var committed = await WriteAsync(WorkloadRoute(identity), identity, async (tx, frameSize) =>
        {
            var key = Key(replacement.Target);
            var facts = new FitzOperationalFacts(tx, key, frameSize);
            var journal = await ReadJournalAsync(tx, facts, key, replacement.Target, ct, known).ConfigureAwait(false);
            var actual = journal.State;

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

            await facts.PutAsync(FitzKvCheckpoints.Key(identity), FitzKvCheckpoints.Encode(
                    nextCheckpoint is null ? EventCursor.Start : new EventCursor(nextCheckpoint)), ct)
                .ConfigureAwait(false);
            await PutBlockTransitionAsync(tx, actual, replacement, ct).ConfigureAwait(false);
            written = await WriteJournalAsync(facts, journal, replacement, ct).ConfigureAwait(false);
            return true;
        }, ct).ConfigureAwait(false);

        if (known is not null && committed)
            _references.TryAdd(replacement, written.References);

        return new OperationalWrite(committed, committed ? written.Bytes : null);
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

    internal static ReadOnlyMemory<byte> Key(OperationalTarget target) => Encoding.UTF8.GetBytes(
        "operations-v1\0" + Encoding.UTF8.GetString(FitzKvCheckpoints.Key(target.Identity).Span)
                          + "\0" + (target.Scope.Tenant is null ? "global" : "tenant:" + target.Scope.Tenant));

    string WorkloadRoute(CheckpointIdentity identity) => FitzKvCheckpoints.WorkloadRoute(_route, identity);

    KvGetBatchRequest StateRequest(OperationalTarget target) => new(WorkloadRoute(target.Identity), Key(target));

    ValueTask<bool> WriteAsync(
        CheckpointIdentity identity,
        Func<IKvTransaction, ValueTask<bool>> write,
        CancellationToken ct
    ) => WriteAsync(WorkloadRoute(identity), identity, (tx, _) => write(tx), ct);

    async ValueTask<bool> WriteAsync(
        string route,
        CheckpointIdentity identity,
        Func<IKvTransaction, int, ValueTask<bool>> write,
        CancellationToken ct,
        bool sharedIndex = false
    )
    {
        var frameSize = _frames.Size;

        try
        {
            try
            {
                return await WriteOnceAsync(route, identity, tx => write(tx, frameSize), sharedIndex, ct)
                    .ConfigureAwait(false);
            }
            catch (Exception exception) when (_frames.TryLower(exception, frameSize, ct))
            {
                return await WriteOnceAsync(route, identity, tx => write(tx, _frames.Size), sharedIndex, ct)
                    .ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (FitzOperationalFrames.IsSizeRefusal(exception))
        {
            throw OperationalJournalSizeException.Refused(exception);
        }
        catch (Exception exception) when (FitzOperationalTransientFailures.IsRecognized(exception))
        {
            throw FitzOperationalTransientFailures.Translate(exception);
        }
    }

    async ValueTask<bool> WriteOnceAsync(
        string route,
        CheckpointIdentity identity,
        Func<IKvTransaction, ValueTask<bool>> write,
        bool sharedIndex,
        CancellationToken ct
    )
    {
        IKvTransaction tx;

        try
        {
            tx = await FitzKvCheckpoints.BeginAsync(_client, route,
                KvMode.ReadWrite, sharedIndex ? "Operational index" : "Operational journal", identity, ct)
                .ConfigureAwait(false);
        }
        catch (ProjectionConcurrencyException exception) when (exception is not OperationalCheckpointConflictException)
        {
            var cause = exception.InnerException ?? exception;
            throw sharedIndex
                ? new OperationalJournalIndexConflictException(exception.Message, cause)
                : new OperationalJournalWorkloadLockException(exception.Message, cause);
        }

        var finalized = false;

        try
        {
            if (!await write(tx).ConfigureAwait(false))
                return false;

            await tx.CommitAsync(KvDurability.Sync, ct).ConfigureAwait(false);
            finalized = true;
            return true;
        }
        catch
        {
            await FitzKvCheckpoints.RollbackAsync(tx).ConfigureAwait(false);
            finalized = true;
            throw;
        }
        finally
        {
            try
            {
                await tx.DisposeAsync().ConfigureAwait(false);
            }
            catch when (finalized)
            {
                // Keep the initiating failure or the committed receipt.
            }
        }
    }
}
