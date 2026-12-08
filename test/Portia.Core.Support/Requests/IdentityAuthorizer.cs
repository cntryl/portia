namespace Cntryl.Portia;

public sealed class IdentityAuthorizer : IRequestAuthorizer<IdentifiedCommand>
{
    public bool Allowed { get; init; } = true;
    public int Calls { get; private set; }
    public Uuid LastRequestId { get; private set; }

    public ValueTask<Result> AuthorizeAsync(IRequestContext<IdentifiedCommand> context, CancellationToken ct)
    {
        Calls++;
        LastRequestId = context.RequestId;
        return ValueTask.FromResult(Allowed
            ? Result.Success
            : Result.Failure(new RequestError(RequestErrorKind.Forbidden, "Denied")));
    }
}
