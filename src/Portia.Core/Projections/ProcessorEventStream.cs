namespace Cntryl.Portia;

// Own the enumerator outside the pass's catch boundary so source cleanup cannot replace a handler failure.
sealed class ProcessorEventStream : IAsyncDisposable
{
    internal const int MaxBatchPayloadBytes = 1024 * 1024;

    readonly IAsyncEnumerator<DomainEventRecord>? _source;
    readonly IAsyncEnumerator<ProcessorReplayRecord>? _sizedSource;
    readonly CheckpointIdentity _identity;

    public ProcessorEventStream(
        IDomainEventReader reader,
        CheckpointIdentity identity,
        ProjectionCheckpoint checkpoint,
        CancellationToken ct
    )
    {
        _identity = identity;
        Checkpoint = checkpoint;

        try
        {
            if (reader is IProcessorReplaySource sized)
                _sizedSource = sized.ReadReplayAsync(identity.Pattern, checkpoint.Cursor, ct).GetAsyncEnumerator(ct);
            else
                _source = reader.ReadAsync(identity.Pattern, checkpoint.Cursor, ct).GetAsyncEnumerator(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new ProcessorFailureException(identity, checkpoint, ProcessorFailureStage.Reading,
                innerException: ex);
        }
    }

    public DomainEventRecord Current => _sizedSource?.Current.Record ?? _source!.Current;
    public int PayloadBytes => _sizedSource?.Current.PayloadBytes ?? 0;
    public ProjectionCheckpoint Checkpoint { get; set; }
    public Exception? Failure { get; set; }
    public ValueTask<bool> MoveNextAsync() => _sizedSource?.MoveNextAsync() ?? _source!.MoveNextAsync();

    public async ValueTask DisposeAsync()
    {
        try
        {
            var dispose = _sizedSource?.DisposeAsync() ?? _source!.DisposeAsync();
            await dispose.ConfigureAwait(false);
        }
        catch (Exception cleanup) when (Failure is not null)
        {
            ProcessorFailureException.RecordCleanup(Failure, cleanup);
        }
        catch (Exception cleanup)
        {
            throw new ProcessorFailureException(_identity, Checkpoint, ProcessorFailureStage.Disposing,
                innerException: cleanup);
        }
    }
}
