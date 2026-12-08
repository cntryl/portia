namespace Cntryl.Portia;

sealed class GeneratedApplicationTopology(
    IEnumerable<RequestHandlerRegistration> requests,
    IEnumerable<WorkloadRegistration> workloads,
    IEnumerable<RequestTransportRegistration> transports) : IApplicationTopology
{
    public ApplicationTopology Describe() => new(
        DescribeRequests(),
        workloads.Select(w =>
        {
            var component = w.ComponentType.FullName ?? w.ComponentType.Name;

            var subscriptions = w.Descriptor switch
            {
                ReactorRegistration reactor => reactor.Subscriptions,
                ProjectorRegistration projector => projector.Subscriptions,
                _ => null
            };

            return new ProcessorTopology(w.Name, component, w.Descriptor.Kind, w.Scope.ToString(),
                subscriptions?.ToArray() ?? [], subscriptions is null
                    ? "unknown: manual dispatch"
                    : "generated dispatch; opaque dependencies unknown");
        }).OrderBy(w => w.Name, StringComparer.Ordinal).ToArray(),
        "selected registrations only; opaque dependencies and remote effects unknown");

    RequestTopology[] DescribeRequests()
    {
        var handlers = requests.ToDictionary(r => r.RequestType, r => r.HandlerType);
        return handlers.Keys.Concat(transports.Select(r => r.RequestType)).Distinct()
            .Select(type => new RequestTopology(type.FullName ?? type.Name,
                handlers.TryGetValue(type, out var handler)
                    ? handler.FullName ?? handler.Name
                    : "unknown: remote or no registered handler"))
            .OrderBy(r => r.Request, StringComparer.Ordinal).ToArray();
    }
}
