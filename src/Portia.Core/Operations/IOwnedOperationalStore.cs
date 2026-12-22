namespace Cntryl.Portia;

// Internal worker path. A provider can reuse facts from a known revision after rechecking
// the durable head. Public operations and other providers retain the full-document contract.
interface IOwnedOperationalStore
{
    ValueTask<OperationalProcessorState?> ReadCurrentAsync(
        OperationalTarget target,
        OperationalProcessorState? known,
        CancellationToken ct
    );

    ValueTask<OperationalWrite> CompareExchangeOwnedAsync(
        OperationalProcessorState replacement,
        OperationalProcessorState? expected,
        CancellationToken ct
    );

    ValueTask<OperationalWrite> CommitOwnedAsync(
        OperationalProcessorState replacement,
        OperationalProcessorState expected,
        Guid attemptId,
        string? expectedCheckpoint,
        string? nextCheckpoint,
        CancellationToken ct
    );
}

// Bytes counts the journal content this write stored. It is null when nothing was stored or the
// store does not report it.
readonly record struct OperationalWrite(bool Accepted, long? Bytes = null);
