namespace Cntryl.Portia;

public sealed record FitzHostedRequest : IRequest, IQueuable, INotifiable, ISchedulable;
