namespace Cntryl.Portia;

[RequestRoute("*", "http-binding-tests", "guarded-queue", "run")]
[Discriminator("test.http.guarded-queue.run")]
[RequiresPermission("http:guarded-queue")]
[RequestTransport("callable")]
[RequestTransport("queue")]
public sealed record HttpGuardedQueueAction : IRequest;
