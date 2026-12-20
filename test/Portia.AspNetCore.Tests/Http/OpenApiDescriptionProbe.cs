using System.Text.Json.Serialization;

namespace Cntryl.Portia;

sealed record OpenApiDescribedNode(
    [property: JsonPropertyName("wire-name")]
    string Name,
    OpenApiDescribedNode? Next = null);

[Discriminator("test.openapi.descriptions")]
[RequestRoute("test", "openapi", "descriptions", "echo")]
[RequestTransport("callable")]
sealed record OpenApiDescribedRequest(int Limit, OpenApiDescribedNode Payload)
    : IRequest<OpenApiDescribedNode>;

sealed class OpenApiDescribedHandler : IRequestHandler<OpenApiDescribedRequest, OpenApiDescribedNode>
{
    public ValueTask<Result<OpenApiDescribedNode>> HandleAsync(
        IRequestContext<OpenApiDescribedRequest> context,
        CancellationToken ct
    ) => ValueTask.FromResult(Result<OpenApiDescribedNode>.Success(context.Request.Payload));
}

[Discriminator("test.openapi.descriptions.other")]
[RequestRoute("test", "openapi", "descriptions", "other")]
[RequestTransport("callable")]
sealed record OpenApiOtherDescribedRequest(int Limit, OpenApiDescribedNode Payload)
    : IRequest<OpenApiDescribedNode>;

sealed class OpenApiOtherDescribedHandler : IRequestHandler<OpenApiOtherDescribedRequest, OpenApiDescribedNode>
{
    public ValueTask<Result<OpenApiDescribedNode>> HandleAsync(
        IRequestContext<OpenApiOtherDescribedRequest> context,
        CancellationToken ct
    ) => ValueTask.FromResult(Result<OpenApiDescribedNode>.Success(context.Request.Payload));
}

[System.ComponentModel.Description("Attributed node.")]
sealed record OpenApiAnnotatedNode(
    [property: System.ComponentModel.Description("Attributed name."), JsonPropertyName("wire-name")]
    string Name,
    [property: System.ComponentModel.DataAnnotations.Display(Description = "Attributed next.")]
    OpenApiAnnotatedNode? Next = null);

[System.ComponentModel.Description("Attributed request.")]
[Discriminator("test.openapi.annotated")]
[RequestRoute("test", "openapi", "annotated", "echo")]
[RequestTransport("callable")]
sealed record OpenApiAnnotatedRequest(
    [property: System.ComponentModel.Description("Attributed limit.")]
    int Limit,
    OpenApiAnnotatedNode Payload) : IRequest<OpenApiAnnotatedNode>;

sealed class OpenApiAnnotatedHandler : IRequestHandler<OpenApiAnnotatedRequest, OpenApiAnnotatedNode>
{
    public ValueTask<Result<OpenApiAnnotatedNode>> HandleAsync(
        IRequestContext<OpenApiAnnotatedRequest> context,
        CancellationToken ct
    ) => ValueTask.FromResult(Result<OpenApiAnnotatedNode>.Success(context.Request.Payload));
}

[System.ComponentModel.DisplayName("A titled view")]
sealed record OpenApiTitleView(
    [property: System.ComponentModel.DataAnnotations.Display(Name = "Display label"),
               System.ComponentModel.Description("Visible label.")]
    string Label)
{
    [Obsolete("Use Label.")] public string? LegacyLabel { get; init; }
}

[Discriminator("test.openapi.titles")]
[RequestRoute("test", "openapi", "titles", "get")]
[RequestTransport("callable")]
sealed record OpenApiTitleRequest : IRequest<OpenApiTitleView>, IReadOnlyRequest;

sealed class OpenApiTitleHandler : IRequestHandler<OpenApiTitleRequest, OpenApiTitleView>
{
    public ValueTask<Result<OpenApiTitleView>> HandleAsync(
        IRequestContext<OpenApiTitleRequest> context,
        CancellationToken ct
    ) => ValueTask.FromResult(Result<OpenApiTitleView>.Success(new OpenApiTitleView("label")));
}
