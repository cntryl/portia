namespace Cntryl.Portia;

interface IRequestScheduleDeclaration
{
    bool EnqueueOnFiring { get; }
    void Validate(RequestTransportCatalog catalog);
    ValueTask<string> EnsureAsync(IRequestScheduler scheduler, CancellationToken ct);
}
