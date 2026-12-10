namespace Cntryl.Portia.Consumer;

[RequestGroupMember<FeatureOneRequests>(RequestComponentRole.Handler)]
public sealed class FeatureOneHandler : IRequestHandler<FeatureOneRequest, int>
{
    public ValueTask<Result<int>> HandleAsync(IRequestContext<FeatureOneRequest> context, CancellationToken ct)
        => ValueTask.FromResult(Result<int>.Success(context.Request.Value + 1));
}

public sealed class FeatureOneRequests;

public sealed record FeatureOneExtraRequest : IRequest<int>;

[RequestGroupMember<FeatureOneRequests>(RequestComponentRole.Handler)]
sealed class FeatureOneExtraHandler : IRequestHandler<FeatureOneExtraRequest, int>
{
    public ValueTask<Result<int>> HandleAsync(IRequestContext<FeatureOneExtraRequest> context, CancellationToken ct) =>
        ValueTask.FromResult(Result<int>.Success(100));
}

[RequestGroupMember<FeatureOneRequests>(RequestComponentRole.Behavior, Order = -20)]
public sealed class FeatureOneBehavior : IRequestPipelineBehavior<FeatureOneRequest, int>
{
    public async ValueTask<Result<int>> HandleAsync(
        IRequestContext<FeatureOneRequest> context,
        RequestPipelineNext<int> continuation,
        CancellationToken ct
    ) => (await continuation(ct)).Map(static value => value + 10);
}
