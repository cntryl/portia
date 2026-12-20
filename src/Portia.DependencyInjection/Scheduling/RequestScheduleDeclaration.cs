namespace Cntryl.Portia;

sealed class RequestScheduleDeclaration<TRequest>(TRequest request, RequestScheduleOptions options) : IRequestScheduleDeclaration
    where TRequest : IRequest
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
        else
            _ = catalog.Require(request.GetType(), RequestTransportId.Schedule);
    }

    public ValueTask<string> EnsureAsync(IRequestScheduler scheduler, CancellationToken ct) =>
        scheduler.EnsureAsync(request, options, ct);
}
