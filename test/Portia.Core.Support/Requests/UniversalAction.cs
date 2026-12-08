namespace Cntryl.Portia;

[RequestRoute("test", "shared", "action", "run")]
[Discriminator("test.shared.universal-action")]
public sealed record UniversalAction(int Value) : IRequest, ICallable, IQueuable, INotifiable, ISchedulable;
