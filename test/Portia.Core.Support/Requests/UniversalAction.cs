namespace Cntryl.Portia;

[RequestRoute("test", "shared", "action", "run")]
[Discriminator("test.shared.universal-action")]
[RequestTransport("callable")]
[RequestTransport("queue")]
[RequestTransport("notice")]
[RequestTransport("schedule")]
public sealed record UniversalAction(int Value) : IRequest;
