namespace Cntryl.Portia;

/// <summary>
///     Describes when and how a scheduled request fires, independent of which scheduling
///     technology (Fitz, or anything else) carries it.
/// </summary>
/// <param name="Cron">The cron expression describing when the request fires.</param>
public sealed record RequestScheduleSpec(string Cron)
{
    internal static void RequireHandoffTransports(IRequest request, RequestTransportRegistration registration)
    {
        if (!registration.Transports.Contains(RequestTransportId.Schedule))
            throw new InvalidRequestTransportException(request, RequestTransportId.Schedule);

        if (!registration.Transports.Contains(RequestTransportId.Queue))
            throw new InvalidRequestTransportException(request, RequestTransportId.Queue);
    }
}
