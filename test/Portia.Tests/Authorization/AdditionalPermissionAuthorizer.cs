namespace Cntryl.Portia;

sealed class AdditionalPermissionAuthorizer(List<string> calls) : IRequestAuthorizer<IAccountRequest>
{
    public ValueTask<Result> AuthorizeAsync(IRequestContext<IAccountRequest> context, CancellationToken ct)
    {
        calls.Add("additional-permission");
        return ValueTask.FromResult(Result.Success);
    }
}
