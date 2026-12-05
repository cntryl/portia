using Microsoft.Extensions.Hosting;

namespace Cntryl.Portia;

// Fleet coordination (membership, shard leases, owner probes) runs on its own connection when one is
// available, so lease renewals never queue behind processor and request traffic on a busy client.
sealed class FitzApplicationConnection(
    FitzClient client,
    bool owned,
    TimeSpan timeout,
    FitzClient? coordination = null,
    bool ownsCoordination = false)
    : IHostedService, IAsyncDisposable, IFitzClientAccessor
{
    readonly SemaphoreSlim _gate = new(1);
    bool _connected;
    bool _disposed;

    internal FitzClient Client { get; } = client;

    IFitzClient IFitzClientAccessor.Client => Client;

    internal FitzClient Coordination { get; private set; } = coordination ?? client;

    bool OwnsCoordination { get; set; } = ownsCoordination && coordination is not null;

    /// <summary>Uses a caller-owned coordination client in place of an owned or shared one.</summary>
    internal FitzApplicationConnection WithCoordination(FitzClient? borrowed)
    {
        if (borrowed is null)
            return this;

        Coordination = borrowed;
        OwnsCoordination = false;
        return this;
    }

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);

        try
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;

            if (owned)
            {
                await Client.DisposeAsync().ConfigureAwait(false);
            }

            if (OwnsCoordination)
                await Coordination.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            _ = _gate.Release();
        }
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (_connected)
            {
                return;
            }


            if (owned)
            {
                await Client.ConnectWhenReadyAsync(new ConnectWhenReadyOptions(timeout), cancellationToken)
                    .ConfigureAwait(false);
            }

            if (OwnsCoordination)
            {
                await Coordination.ConnectWhenReadyAsync(new ConnectWhenReadyOptions(timeout), cancellationToken)
                    .ConfigureAwait(false);
            }

            _connected = true;
        }
        catch
        {
            if (owned && !_disposed)
            {
                _disposed = true;
                await Client.DisposeAsync().ConfigureAwait(false);

                if (OwnsCoordination)
                    await Coordination.DisposeAsync().ConfigureAwait(false);
            }

            throw;
        }
        finally
        {
            _ = _gate.Release();
        }
    }

    // Disposal follows hosted-service shutdown, including concurrent StopAsync settings.
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
