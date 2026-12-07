namespace Cntryl.Portia.Consumer;

public sealed class FeatureOneAuthorizer : IRequestAuthorizer<FeatureOneRequest>, IRequestGuard<FeatureOneRequest>
{
    public ValueTask<Result> AuthorizeAsync(IRequestContext<FeatureOneRequest> context, CancellationToken ct)
        => ValueTask.FromResult(Result.Success);

    public ValueTask<Result> GuardAsync(IRequestContext<FeatureOneRequest> context, CancellationToken ct)
        => ValueTask.FromResult(Result.Success);
}
