namespace Cntryl.Portia;

[RequestRoute("test", "rpc", "value", "get")]
[Discriminator("test.rpc.get-value")]
[RequestTransport("callable")]
public sealed record RpcGetValue : IRequest<int>;
