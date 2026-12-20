namespace Cntryl.Portia.Consumer;

[RequestRoute("consumer", "scopes", "delivery", "run")]
[Discriminator("consumer.scopes.scope-request")]
[RequestTransport("callable")]
[RequestTransport("queue")]
public sealed record ScopeRequest(Uuid Id, int Behavior = 0) : IRequest;
