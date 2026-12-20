namespace Cntryl.Portia.Consumer;

public sealed class FeatureOneHandler : IRequestHandler<FeatureOneRequest, int>
{
    public ValueTask<Result<int>> HandleAsync(IRequestContext<FeatureOneRequest> context, CancellationToken ct)
        => ValueTask.FromResult(Result<int>.Success(context.Request.Value + 1));
}

public static class FeatureOnePortiaExtensions
{
    public static PortiaBuilder AddFeatureOneRequests(this PortiaBuilder builder) =>
        builder.AddRequestFeature(static feature => feature
            .AddRequestHandler<FeatureOneHandler>()
            .AddRequestHandler<FeatureOneExtraHandler>()
            .AddRequestAuthorizer<FeatureOneAuthorizer>(AuthorizationStage.Principal)
            .AddRequestGuard<FeatureOneGuard>()
            .AddRequestPipelineBehavior<FeatureOneBehavior>(-20));
}

public sealed record FeatureOneExtraRequest : IRequest<int>;

sealed class FeatureOneExtraHandler : IRequestHandler<FeatureOneExtraRequest, int>
{
    public ValueTask<Result<int>> HandleAsync(IRequestContext<FeatureOneExtraRequest> context, CancellationToken ct) =>
        ValueTask.FromResult(Result<int>.Success(100));
}

public sealed class FeatureOneBehavior : IRequestPipelineBehavior<FeatureOneRequest, int>
{
    public async ValueTask<Result<int>> HandleAsync(
        IRequestContext<FeatureOneRequest> context,
        RequestPipelineNext<int> continuation,
        CancellationToken ct
    ) => (await continuation(ct)).Map(static value => value + 10);
}
