using System.Net.Sockets;
using System.Net.WebSockets;

namespace Cntryl.Portia;

// Fitz serves one connection's requests in order. Fleet coordination runs on its own connection when one is
// available, so lease renewals never wait behind other traffic. Without fleet coordination, event appends
// can have theirs, so reads do not wait behind commits. Portia never opens more than two.
sealed class FitzApplicationConnection(
    FitzClient client,
    bool owned,
    FitzClient? coordination = null,
    bool ownsCoordination = false,
    bool requiresCoordination = false,
    FitzAppendConnection? appends = null) : IAsyncDisposable, IFitzClientAccessor
{
    int _disposed;

    internal FitzClient Client { get; } = client;

    IFitzClient IFitzClientAccessor.Client => Client;

    internal FitzClient Coordination { get; } = coordination ?? client;

    internal FitzAppendConnection? Appends { get; } = appends;

    internal StartupDependencyStatus Status =>
        Client.IsConnected && (!requiresCoordination || Coordination.IsConnected)
            ? StartupDependencyStatus.Ready
            : StartupDependencyStatus.TemporarilyUnavailable;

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

    // The first append asks for the separate connection, so a process that never writes events does not hold
    // one. While the main connection is down, the broker has enough reconnecting clients to serve.
    internal IStreamClient StreamForAppend()
    {
        if (Appends?.Current is { } open)
            return open.Stream;

        if (Client.IsConnected)
            Appends?.Open();

        return Client.Stream;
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
            try
            {
                if (Appends is not null)
                    await Appends.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                if (ownsCoordination)
                    await Coordination.DisposeAsync().ConfigureAwait(false);
            }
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
