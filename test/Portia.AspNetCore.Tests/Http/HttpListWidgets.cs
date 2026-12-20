namespace Cntryl.Portia;

[RequestRoute("*", "http-binding-tests", "widgets", "list")]
[RequestTransport("callable")]
sealed record HttpListWidgets : IStreamRequest<string>, IReadOnlyRequest;
