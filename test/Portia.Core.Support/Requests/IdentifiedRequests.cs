namespace Cntryl.Portia;

[Discriminator("test.identity.query", 1)]
public sealed record IdentifiedQuery(Uuid CommandId) : IRequest<Uuid>, IIdentifiedRequest
{
    Uuid IIdentifiedRequest.RequestId => CommandId;
}

[Discriminator("test.identity.command", 1)]
[RequestRoute("test", "identity", "command", "apply")]
[RequestTransport("callable")]
[RequestTransport("queue")]
[RequestTransport("notice")]
[RequestTransport("schedule")]
public sealed record IdentifiedCommand(Uuid CommandId) : IRequest, IIdentifiedRequest
{
    Uuid IIdentifiedRequest.RequestId => CommandId;
}

public sealed class IdentifiedQueryHandler : IRequestHandler<IdentifiedQuery, Uuid>
{
    public List<Uuid> Executions { get; } = [];

    public ValueTask<Result<Uuid>> HandleAsync(IRequestContext<IdentifiedQuery> context, CancellationToken ct)
    {
        Executions.Add(context.ExecutionId);
        return ValueTask.FromResult(Result<Uuid>.Success(context.RequestId));
    }
}

public sealed class IdentifiedCommandHandler : IRequestHandler<IdentifiedCommand>
{
    public List<IRequestContext<IdentifiedCommand>> Contexts { get; } = [];

    public ValueTask<Result> HandleAsync(IRequestContext<IdentifiedCommand> context, CancellationToken ct)
    {
        Contexts.Add(context);
        return ValueTask.FromResult(Result.Success);
    }
}
