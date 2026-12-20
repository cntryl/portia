namespace Acme.Accounts.Core.Features.Accounts.Execution;

/// <summary>Applies the balance directory's policy to an optional exact threshold.</summary>
public sealed class ListAccountBalancesGuard : IRequestGuard<ListAccountBalances>
{
    /// <inheritdoc />
    public ValueTask<Result> GuardAsync(IRequestContext<ListAccountBalances> context, CancellationToken ct) =>
        ValueTask.FromResult(context.Request.MinimumBalanceCents is { Value: < 0 }
            ? Result.Failure(RequestError.Validation("The minimum balance must be zero or greater."))
            : Result.Success);
}
