namespace Cntryl.Portia.ReflectionDisabled;

[RequestRoute("public", "greetings", "messages", "create")]
[Discriminator("greetings.create")]
[RequestTransport("callable")]
public sealed record CreateGreeting(string Name) : IRequest<string>;
