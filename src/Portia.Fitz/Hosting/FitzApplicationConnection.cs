using System.Net.Sockets;
using System.Net.WebSockets;

namespace Cntryl.Portia;

// Fleet coordination runs on its own connection when one is available.
sealed class FitzApplicationConnection(
    FitzClient client,
    bool owned,
    FitzClient? coordination = null,
    bool ownsCoordination = false,
    bool requiresCoordination = false) : IAsyncDisposable, IFitzClientAccessor
{
    int _disposed;

    internal FitzClient Client { get; } = client;

    IFitzClient IFitzClientAccessor.Client => Client;

    internal FitzClient Coordination { get; } = coordination ?? client;

    internal StartupDependencyStatus Status
    {
        get
        {
            if (Client.State == ConnectionState.Closed ||
                (requiresCoordination && Coordination.State == ConnectionState.Closed))
            {
                return StartupDependencyStatus.PermanentlyFailed;
            }

            return Client.IsConnected && (!requiresCoordination || Coordination.IsConnected)
                ? StartupDependencyStatus.Ready
                : StartupDependencyStatus.TemporarilyUnavailable;
        }
    }

    internal async ValueTask<StartupDependencyStatus> ConnectAsync(CancellationToken ct)
    {
        if (owned && !Client.IsConnected)
        {
            var primary = await ConnectOnceAsync(Client, ct).ConfigureAwait(false);

            if (primary != StartupDependencyStatus.Ready)
                return primary;
        }

        if (requiresCoordination && ownsCoordination && !Coordination.IsConnected)
            return await ConnectOnceAsync(Coordination, ct).ConfigureAwait(false);

        return StartupDependencyStatus.Ready;
    }

    static async ValueTask<StartupDependencyStatus> ConnectOnceAsync(FitzClient client, CancellationToken ct)
    {
        try
        {
            await client.ConnectAsync(ct).ConfigureAwait(false);
            return StartupDependencyStatus.Ready;
        }
        catch (AuthenticationException)
        {
            return StartupDependencyStatus.PermanentlyFailed;
        }
        catch (ConnectionException) when (client.State == ConnectionState.Closed)
        {
            return StartupDependencyStatus.PermanentlyFailed;
        }
        catch (Exception ex) when (ex is ConnectionException or TimeoutException or IOException or SocketException or WebSocketException)
        {
            return StartupDependencyStatus.TemporarilyUnavailable;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        try
        {
            if (owned)
                await Client.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            if (ownsCoordination)
                await Coordination.DisposeAsync().ConfigureAwait(false);
        }
    }
}

sealed class FitzStartupDependency(FitzApplicationConnection connection) : IStartupDependency
{
    public ValueTask<StartupDependencyStatus> CheckAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return ValueTask.FromResult(connection.Status);
    }
}
