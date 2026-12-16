using System.Text.Json;
using System.Text.Json.Serialization;

namespace Cntryl.Portia.Testing;

/// <summary>Broker-free operational journal and checkpoint store for workload tests.</summary>
public sealed class InMemoryOperationalStore : IOperationalStore, IOperationalReactionCheckpointStore
{
    readonly object _gate = new();
    readonly Dictionary<OperationalTarget, byte[]> _documents = [];
    readonly Dictionary<CheckpointIdentity, ProjectionCheckpoint> _checkpoints = [];
    readonly Queue<(OperationalBlockNotice Notice, OperationalBlockClearance? Clearance)> _notifications = [];

    /// <inheritdoc />
    public ValueTask<OperationalProcessorState?> ReadAsync(OperationalTarget target, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            return ValueTask.FromResult(_documents.TryGetValue(target, out var bytes) ? Decode(bytes) : null);
        }
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<OperationalProcessorState>> ListAsync(
        OperationalScope scope,
        CancellationToken ct = default
    )
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            return ValueTask.FromResult<IReadOnlyList<OperationalProcessorState>>(_documents
                .Where(pair => pair.Key.Scope == scope).Select(pair => Decode(pair.Value)!).ToArray());
        }
    }

    /// <inheritdoc />
    public ValueTask<bool> CompareExchangeAsync(
        OperationalProcessorState replacement,
        long expectedRevision,
        Guid expectedOwner,
        CancellationToken ct = default
    )
    {
        ct.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(replacement);
        ValidateRevision(replacement, expectedRevision);

        lock (_gate)
        {
            var current = _documents.TryGetValue(replacement.Target, out var bytes) ? Decode(bytes) : null;
            var exchanged = Exchange(replacement, expectedRevision, expectedOwner);

            if (exchanged)
            {
                EnqueueBlockTransition(current, replacement);
            }

            return ValueTask.FromResult(exchanged);
        }
    }

    /// <summary>Delivers pending block lifecycle notices and removes each only after observer success.</summary>
    public async ValueTask DispatchBlockNotificationsAsync(IOperationalBlockObserver observer, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(observer);

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            (OperationalBlockNotice Notice, OperationalBlockClearance? Clearance) item;

            lock (_gate)
            {
                if (_notifications.Count == 0)
                {
                    return;
                }

                item = _notifications.Peek();
            }

            if (item.Clearance is { } clearance)
            {
                await observer.BlockClearedAsync(item.Notice, clearance, ct).ConfigureAwait(false);
            }
            else
            {
                await observer.BlockRecordedAsync(item.Notice, ct).ConfigureAwait(false);
            }

            lock (_gate)
            {
                if (_notifications.Count != 0 && _notifications.Peek() == item)
                {
                    _notifications.Dequeue();
                }
            }
        }
    }

    /// <inheritdoc />
    public ValueTask<ProjectionCheckpoint> LoadAsync(CheckpointIdentity identity, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            return ValueTask.FromResult(_checkpoints.GetValueOrDefault(identity));
        }
    }

    /// <inheritdoc />
    public ValueTask SaveAsync(
        CheckpointIdentity identity,
        ProjectionCheckpoint checkpoint,
        CancellationToken ct = default
    )
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            _checkpoints[identity] = checkpoint;
        }
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask<bool> CommitAsync(
        OperationalProcessorState replacement,
        long expectedRevision,
        Guid ownerSession,
        Guid attemptId,
        string? expectedCheckpoint,
        string? nextCheckpoint,
        CancellationToken ct = default
    )
    {
        ct.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(replacement);
        ValidateRevision(replacement, expectedRevision);

        lock (_gate)
        {
            var identity = replacement.Target.Identity;
            var checkpoint = _checkpoints.GetValueOrDefault(identity);
            var state = _documents.TryGetValue(replacement.Target, out var bytes) ? Decode(bytes) : null;
            var attempt = state?.Attempts.SingleOrDefault(a => a.Id == attemptId);

            if ((state?.Revision ?? 0) != expectedRevision || (state?.OwnerSession ?? Guid.Empty) != ownerSession ||
                attempt is not { Outcome: OperationalAttemptOutcomes.Running } ||
                attempt.OwnerSession != ownerSession || attempt.ExpectedCheckpoint != expectedCheckpoint)
            {
                return ValueTask.FromResult(false);
            }

            if (checkpoint.Cursor.Value != expectedCheckpoint)
            {
                throw new OperationalCheckpointConflictException();
            }

            var receipt = replacement.Attempts.Single(a => a.Id == attemptId);

            if (replacement.OwnerSession != ownerSession || replacement.Checkpoint != nextCheckpoint ||
                receipt.Outcome != OperationalAttemptOutcomes.Committed || receipt.NextCheckpoint != nextCheckpoint ||
                receipt.OwnerSession != ownerSession || receipt.StartedAt != attempt.StartedAt ||
                attempt.NextCheckpoint != nextCheckpoint || receipt.ExpectedCheckpoint != expectedCheckpoint ||
                !receipt.Sources.SequenceEqual(attempt.Sources) || replacement.Settings != state!.Settings)
            {
                throw new ArgumentException("A reactor commit requires its matching completion receipt.", nameof(replacement));
            }

            if (!Exchange(replacement, expectedRevision, ownerSession))
            {
                return ValueTask.FromResult(false);
            }

            _checkpoints[identity] = new ProjectionCheckpoint(nextCheckpoint is null
                ? EventCursor.Start : new EventCursor(nextCheckpoint));
            EnqueueBlockTransition(state, replacement);
            return ValueTask.FromResult(true);
        }
    }

    bool Exchange(OperationalProcessorState replacement, long expectedRevision, Guid expectedOwner)
    {
        var actual = _documents.TryGetValue(replacement.Target, out var bytes) ? Decode(bytes) : null;

        if ((actual?.Revision ?? 0) != expectedRevision || (actual?.OwnerSession ?? Guid.Empty) != expectedOwner)
        {
            return false;
        }

        _documents[replacement.Target] = JsonSerializer.SerializeToUtf8Bytes(replacement,
            InMemoryOperationalJsonContext.Default.OperationalProcessorState);
        return true;
    }

    static void ValidateRevision(OperationalProcessorState replacement, long expectedRevision)
    {
        if (replacement.Revision != checked(expectedRevision + 1))
        {
            throw new ArgumentException("An operational transition must advance the revision exactly once.",
                nameof(replacement));
        }
    }

    static OperationalProcessorState? Decode(byte[] bytes) => JsonSerializer.Deserialize(bytes,
        InMemoryOperationalJsonContext.Default.OperationalProcessorState);

    static OperationalBlockNotice Notice(OperationalProcessorState state, OperationalBlock block)
    {
        var attempt = state.Attempts.SingleOrDefault(a => a.Id == block.AttemptId);
        return new OperationalBlockNotice(state.Target, state.Kind, block.AttemptId, block.FailureRevision,
            attempt?.CompletedAt ?? state.RetainedSince, attempt?.FailureStage, attempt?.FailureKind,
            attempt?.FailureDetail);
    }

    void EnqueueBlockTransition(OperationalProcessorState? before, OperationalProcessorState after)
    {
        if (before?.Block == after.Block)
            return;

        if (after.Block is { } newBlock)
        {
            _notifications.Enqueue((Notice(after, newBlock), null));
        }
        else if (before?.Block is { } oldBlock)
        {
            var clearance = after.BlockClearance ??
                            new OperationalBlockClearance(OperationalBlockClearanceReason.Superseded);
            _notifications.Enqueue((Notice(before, oldBlock), clearance));
        }
    }
}

[JsonSerializable(typeof(OperationalProcessorState))]
partial class InMemoryOperationalJsonContext : JsonSerializerContext;
