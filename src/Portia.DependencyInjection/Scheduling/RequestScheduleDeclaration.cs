namespace Cntryl.Portia;

sealed class RequestScheduleDeclaration<TRequest>(TRequest request, RequestScheduleOptions options) : IRequestScheduleDeclaration
    where TRequest : IRequest, ISchedulable
{
    public bool EnqueueOnFiring => options.Spec.EnqueueOnFiring;

    public void Validate(RequestTransportCatalog catalog)
    {
        if (!options.TryGetSystemIdentity(out _))
        {
            throw new InvalidOperationException(
                $"Startup schedule for '{typeof(TRequest)}' requires one explicit Portia system actor with an issued subject.");
        }

        if (EnqueueOnFiring)
            RequestScheduleSpec.RequireHandoffTransports(request, catalog.Get(request.GetType()));
    }

    public ValueTask<string> EnsureAsync(IRequestScheduler scheduler, CancellationToken ct) =>
        scheduler.EnsureAsync(request, options, ct);
}
