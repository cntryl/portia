namespace Cntryl.Portia;

interface IRequestScheduleDeclaration
{
    bool EnqueueOnFiring { get; }
    void Validate();
    ValueTask<string> EnsureAsync(IRequestScheduler scheduler, CancellationToken ct);
}
