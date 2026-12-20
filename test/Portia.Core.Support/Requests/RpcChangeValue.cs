namespace Cntryl.Portia;

[RequestRoute("test", "rpc", "value", "change")]
[Discriminator("test.rpc.change-value")]
[RequestTransport("callable")]
public sealed record RpcChangeValue(int Value) : IRequest;
