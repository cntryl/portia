namespace Cntryl.Portia.Consumer;

public static class FeatureTwoPortiaExtensions
{
    public static PortiaBuilder AddFeatureTwoRequests(this PortiaBuilder builder) =>
        builder.AddRequestFeature(static feature => feature.AddRequestHandler<FeatureTwoHandler>());
}

public sealed class FeatureTwoHandler : IRequestHandler<FeatureTwoRequest, int>
{
    public ValueTask<Result<int>> HandleAsync(IRequestContext<FeatureTwoRequest> context, CancellationToken ct)
        => ValueTask.FromResult(Result<int>.Success(context.Request.Value + 2));
}
