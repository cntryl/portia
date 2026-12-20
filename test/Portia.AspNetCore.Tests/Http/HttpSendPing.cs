namespace Cntryl.Portia;

[RequestRoute("*", "http-binding-tests", "ping", "ping")]
[Discriminator("test.http.ping")]
[RequestTransport("callable")]
[RequestTransport("queue")]
sealed record HttpSendPing : IRequest;
