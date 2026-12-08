namespace Cntryl.Portia;

[RequestRoute("*", "http-binding-tests", "guarded", "run")]
[Discriminator("test.http.guarded.run")]
[RequiresPermission("http:guarded")]
public sealed record HttpGuardedAction : IRequest, ICallable;
