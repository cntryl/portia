namespace Cntryl.Portia;

[RequestRoute("*", "routing", "probe", "run")]
[Discriminator("test.routing.probe")]
public sealed record RoutingProbe : IRequest, ICallable;
