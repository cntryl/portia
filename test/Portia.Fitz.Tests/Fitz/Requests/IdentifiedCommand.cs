namespace Cntryl.Portia;

[Discriminator("test.identity.command", 1)]
[RequestRoute("test", "identity", "command", "apply")]
sealed record IdentifiedCommand(Uuid CommandId) : IRequest, IIdentifiedRequest, ICallable, IQueuable,
    ISchedulable, INotifiable
{
    Uuid IIdentifiedRequest.RequestId => CommandId;
}
