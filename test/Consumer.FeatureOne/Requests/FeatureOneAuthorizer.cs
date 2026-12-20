namespace Cntryl.Portia.Consumer;

public sealed class FeatureOneAuthorizer : IRequestAuthorizer<FeatureOneRequest>, IRequestGuard<FeatureOneRequest>
{
    public ValueTask<Result> AuthorizeAsync(IRequestContext<FeatureOneRequest> context, CancellationToken ct)
        => ValueTask.FromResult(context.Request.Value < 0 ? Result.Failure(RequestError.Forbidden("Negative test input.")) : Result.Success);

    public ValueTask<Result> GuardAsync(IRequestContext<FeatureOneRequest> context, CancellationToken ct)
        => ValueTask.FromResult(Result.Success);
}

sealed class FeatureOneGuard : IRequestGuard<FeatureOneRequest>
{
    public ValueTask<Result> GuardAsync(IRequestContext<FeatureOneRequest> context, CancellationToken ct) =>
        ValueTask.FromResult(Result.Success);
}
