#if !PORTIA_PROBE_COMMAND_STUB
using System.Text;
using Cntryl.Portia.DataProtection;
#endif
using System.Threading;
using System.Threading.Tasks;
using Cntryl.Portia.Features.Orders.Commands;

namespace Cntryl.Portia.Features.Orders.Handlers;

/// <summary>Protects a private reference under its owning order.</summary>
public sealed class ProtectOrderReferenceHandler
#if !PORTIA_PROBE_COMMAND_STUB
    (IPayloadProtector protector)
#endif
    : IRequestHandler<ProtectOrderReference, byte[]>
{
    /// <inheritdoc />
#if PORTIA_PROBE_COMMAND_STUB
    public ValueTask<Result<byte[]>> HandleAsync(IRequestContext<ProtectOrderReference> context, CancellationToken ct) =>
        throw new NotImplementedException();
#else
    public async ValueTask<Result<byte[]>> HandleAsync(IRequestContext<ProtectOrderReference> context, CancellationToken ct)
    {
        var request = context.Request;
        var associatedData = Encoding.UTF8.GetBytes(request.OrderId.ToString());
        return await protector.ProtectAsync(request.Reference, "orders.private-reference", associatedData, ct)
            .ConfigureAwait(false);
    }
#endif
}
