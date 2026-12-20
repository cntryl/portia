namespace Cntryl.Portia.Consumer;

[RequestRoute("consumer", "modules", "one", "get")]
[Discriminator("consumer.modules.feature-one")]
[RequestTransport("callable")]
[RequestTransport("queue")]
public sealed record FeatureOneRequest(int Value) : IRequest<int>;
