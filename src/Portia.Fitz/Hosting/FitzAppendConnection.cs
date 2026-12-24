using Microsoft.Extensions.Logging;

namespace Cntryl.Portia;

// Keeps event commits from holding up reads, and does nothing else. Writes use this connection only while it
// is open and the application's main one the rest of the time, so a broker that refuses it costs no writes.
sealed partial class FitzAppendConnection(Func<FitzClient> create, TimeProvider clock, ILogger? logger) : IAsyncDisposable
{
    internal static readonly TimeSpan InitialRetryDelay = TimeSpan.FromSeconds(1);
    internal static readonly TimeSpan MaximumRetryDelay = TimeSpan.FromMinutes(1);

    readonly CancellationTokenSource _closing = new();
    readonly Lock _gate = new();
    FitzClient? _client;
    bool _closed;
    int _failures;
    Task _opening = Task.CompletedTask;
    long _retryAt;

    internal FitzClient? Current => Volatile.Read(ref _client) is { IsConnected: true } client ? client : null;

    // Starts one attempt in the background and never makes the caller wait for it. Failed attempts are spread
    // out, because many processes can be asking a broker that has no room for them.
    internal void Open()
    {
        lock (_gate)
        {
            if (_closed || !_opening.IsCompleted || (_failures != 0 && clock.GetTimestamp() < _retryAt))
                return;

            // The connection outlives the write that asked for it, so it takes nothing from that write's context.
            using (ExecutionContext.SuppressFlow())
                _opening = Task.Run(OpenAsync);
        }
    }

    async Task OpenAsync()
    {
        try
        {
            // A client that Fitz rejected stays closed for good, so replace it.
            if (_client is not { State: not ConnectionState.Closed } client)
            {
                if (_client is not null)
                    await _client.DisposeAsync().ConfigureAwait(false);

                client = create();
                Volatile.Write(ref _client, client);
            }

            await client.ConnectAsync(_closing.Token).ConfigureAwait(false);
            _failures = 0;
        }
        catch (OperationCanceledException) when (_closing.IsCancellationRequested)
        {
        }
        catch (Exception failure)
        {
            _failures++;
            var delay = RetryBackoff.Delay(InitialRetryDelay, MaximumRetryDelay, _failures);
            _retryAt = clock.GetTimestamp() + (long)(delay.TotalSeconds * clock.TimestampFrequency);

            if (logger is not null)
                LogUnavailable(logger, delay, failure);
        }
    }

    public async ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (_closed)
                return;

            _closed = true;
        }

        await _closing.CancelAsync().ConfigureAwait(false);
        await _opening.ConfigureAwait(false);

        if (_client is not null)
            await _client.DisposeAsync().ConfigureAwait(false);

        _closing.Dispose();
    }

    [LoggerMessage(EventId = 1104, Level = LogLevel.Warning,
        Message = "Fitz did not open the connection for event writes. They use the main connection, and the next attempt waits at least {Delay}")]
    static partial void LogUnavailable(ILogger logger, TimeSpan delay, Exception exception);
}
