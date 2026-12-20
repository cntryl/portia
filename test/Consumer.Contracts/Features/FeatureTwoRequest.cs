namespace Cntryl.Portia.Consumer;

[RequestRoute("consumer", "modules", "two", "get")]
[Discriminator("consumer.modules.feature-two")]
[RequestTransport("callable")]
[RequestTransport("queue")]
public sealed record FeatureTwoRequest(int Value) : IRequest<int>;
