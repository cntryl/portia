namespace Cntryl.Portia;

[RequestRoute("*", "http-binding-tests", "stalling-stream", "read")]
[Discriminator("test.http.stalling-stream")]
[RequestTransport("callable")]
sealed record HttpStallingStream : IStreamRequest<string>, IReadOnlyRequest;
