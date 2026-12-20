namespace Cntryl.Portia.Consumer;

[RequestRoute("consumer", "modules", "two", "get")]
[Discriminator("consumer.modules.feature-two")]
[RequestTransport("callable")]
public sealed record FeatureTwoRequest(int Value) : IRequest<int>, IQueuable;
