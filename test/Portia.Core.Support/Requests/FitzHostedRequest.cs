namespace Cntryl.Portia;

[RequestTransport("notice")]
[RequestTransport("schedule")]
public sealed record FitzHostedRequest : IRequest;
