using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Sockets;

namespace Cntryl.Portia.Testing.Xunit;

// A stable loopback endpoint survives Docker assigning a new published port on restart.
sealed class TestPortForwarder : IAsyncDisposable
{
    readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    readonly CancellationTokenSource _stop = new();
    readonly ConcurrentDictionary<long, Task> _connections = new();
    readonly Task _accept;
    readonly Lock _disposeGate = new();
    Task? _disposal;
    long _nextId;
    int _targetPort;

    internal TestPortForwarder(int targetPort)
    {
        _targetPort = targetPort;
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _accept = AcceptAsync();
    }

    internal int Port { get; }

    internal void Retarget(int port) => Volatile.Write(ref _targetPort, port);

    async Task AcceptAsync()
    {
        try
        {
            while (true)
            {
                TcpClient client;

                try
                {
                    client = await _listener.AcceptTcpClientAsync(_stop.Token).ConfigureAwait(false);
                }
                catch (SocketException) when (!_stop.IsCancellationRequested)
                {
                    // An aborted or refused accept affects one connection; keep the endpoint serving.
                    await Task.Delay(TimeSpan.FromMilliseconds(10), _stop.Token).ConfigureAwait(false);
                    continue;
                }

                var id = Interlocked.Increment(ref _nextId);
                var connection = RelayAsync(client, _stop.Token);
                _connections[id] = connection;
                _ = connection.ContinueWith(completed =>
                {
                    _ = completed.Exception;
                    _ = _connections.TryRemove(id, out _);
                }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested)
        {
        }
        catch (ObjectDisposedException) when (_stop.IsCancellationRequested)
        {
        }
        catch (SocketException) when (_stop.IsCancellationRequested)
        {
        }
    }

    async Task RelayAsync(TcpClient incoming, CancellationToken ct)
    {
        using (incoming)
        using (var outgoing = new TcpClient())
        {
            try
            {
                await outgoing.ConnectAsync(IPAddress.Loopback, Volatile.Read(ref _targetPort), ct).ConfigureAwait(false);
                var clientStream = incoming.GetStream();
                var serverStream = outgoing.GetStream();
                await Task.WhenAll(CopyAsync(clientStream, serverStream, outgoing.Client, ct),
                    CopyAsync(serverStream, clientStream, incoming.Client, ct)).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
            }
            catch (IOException)
            {
            }
            catch (SocketException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    static async Task CopyAsync(Stream source, Stream destination, Socket destinationSocket, CancellationToken ct)
    {
        try
        {
            await source.CopyToAsync(destination, ct).ConfigureAwait(false);
        }
        finally
        {
            try
            {
                destinationSocket.Shutdown(SocketShutdown.Send);
            }
            catch (SocketException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_disposeGate)
            return new ValueTask(_disposal ??= DisposeCoreAsync());
    }

    async Task DisposeCoreAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        _listener.Stop();
        await _accept.ConfigureAwait(false);
        await Task.WhenAll(_connections.Values).ConfigureAwait(false);
        _stop.Dispose();
    }
}
