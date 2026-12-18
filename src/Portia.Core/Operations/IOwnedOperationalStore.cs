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

    ValueTask<bool> CompareExchangeOwnedAsync(
        OperationalProcessorState replacement,
        OperationalProcessorState? expected,
        CancellationToken ct
    );

    ValueTask<bool> CommitOwnedAsync(
        OperationalProcessorState replacement,
        OperationalProcessorState expected,
        Guid attemptId,
        string? expectedCheckpoint,
        string? nextCheckpoint,
        CancellationToken ct
    );
}
