namespace Cntryl.Portia;

interface IRequestScheduleDeclaration
{
    void Validate(RequestTransportCatalog catalog);
    ValueTask<string> EnsureAsync(IRequestScheduler scheduler, CancellationToken ct);
}
