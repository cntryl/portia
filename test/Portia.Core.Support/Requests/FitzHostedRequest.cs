namespace Cntryl.Portia;

public sealed record FitzHostedRequest : IRequest, ICallable, IQueuable, INotifiable, ISchedulable;
