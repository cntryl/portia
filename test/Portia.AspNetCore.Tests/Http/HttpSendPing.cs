namespace Cntryl.Portia;

[RequestRoute("*", "http-binding-tests", "ping", "ping")]
[Discriminator("test.http.ping")]
[RequestTransport("callable")]
sealed record HttpSendPing : IRequest, IQueuable;
