namespace Cntryl.Portia;

[RequestRoute("test", "shared", "action", "run")]
[Discriminator("test.shared.universal-action")]
[RequestTransport("callable")]
[RequestTransport("queue")]
public sealed record UniversalAction(int Value) : IRequest, INotifiable, ISchedulable;
