namespace Cntryl.Portia;

[RequestRoute("*", "routing", "probe", "run")]
[Discriminator("test.routing.probe")]
[RequestTransport("callable")]
public sealed record RoutingProbe : IRequest;
