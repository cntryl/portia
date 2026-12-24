#pragma warning disable IDE0005 // Shared by the worker and test project.
using System;
using System.Buffers.Binary;
using System.Threading;
using System.Threading.Tasks;
using Cntryl.Fitz;

namespace Cntryl.Portia;

// Fitz 4.7 only forwards connection spans to IFitzTracer. Inspect the Wire 3 message type
// before dispatch so denied and swallowed requests count, including on owned transports.
sealed class RecordingTransport(ITransport inner, Action<int> record, Func<int, bool>? drop = null) : ITransport
{
    public string TransportName => inner.TransportName;
    public Uri Url => inner.Url;
    public Task ConnectAsync(CancellationToken ct = default) => inner.ConnectAsync(ct);
    public Task CloseAsync(CancellationToken ct = default) => inner.CloseAsync(ct);
    public ValueTask<PooledFrame> ReceiveAsync(CancellationToken ct = default) => inner.ReceiveAsync(ct);
    public ValueTask DisposeAsync() => inner.DisposeAsync();

    public Task SendAsync(ReadOnlyMemory<byte> data, CancellationToken ct = default)
    {
        var operation = BinaryPrimitives.ReadUInt16BigEndian(data.Span);

        if (operation >= 100)
            record(operation);

        return drop?.Invoke(operation) == true ? Task.CompletedTask : inner.SendAsync(data, ct);
    }
}
