using System.Text.Json;

namespace Cntryl.Portia.Consumer;

public sealed class DecimalStringConsumerTests
{
    [Fact]
    public async Task ShouldEnforceAndDescribeAppPolicyGivenAnOptionalExactDecimalString()
    {
        // Arrange
        var assembly = HttpConsumerScenario.Compile(
            """
            public sealed record Binding(
                [property: System.ComponentModel.Description("Optional exact decimal. When supplied, it must be greater than 1.0000000000000000000000000001.")]
                DecimalString? Amount = null) : IRequest<string>;

            public sealed class AmountGuard : IRequestGuard<Binding>
            {
                public ValueTask<Result> GuardAsync(IRequestContext<Binding> context, CancellationToken ct) =>
                    ValueTask.FromResult(context.Request.Amount is { Value: <= 1.0000000000000000000000000001m }
                        ? Result.Failure(RequestError.Validation("Amount must be above the exact threshold."))
                        : Result.Success);
            }
            """,
            "request.Amount?.ToString() ?? \"none\"",
            "app.MapPortiaPost<Binding, string>(\"/quotes\"); app.MapPortiaOpenApi();",
            configuration: "builder.Services.AddPortia().AddRequestGuard<AmountGuard>();");

        // Act
        var (status, document) = await HttpConsumerScenario.RunAsync(assembly, "/openapi/v1.json");
        var (number, _) = await HttpConsumerScenario.RunAsync(assembly, "/quotes", """{"amount":1.25}""");
        var (boundary, _) = await HttpConsumerScenario.RunAsync(assembly, "/quotes",
            """{"amount":"1.0000000000000000000000000001"}""");
        var (accepted, body) = await HttpConsumerScenario.RunAsync(assembly, "/quotes",
            """{"amount":"1.0000000000000000000000000002"}""");
        var (omitted, defaultBody) = await HttpConsumerScenario.RunAsync(assembly, "/quotes", "{}");

        // Assert
        Assert.Equal(200, status);
        Assert.Equal(400, number);
        Assert.Equal(400, boundary);
        Assert.Equal(200, accepted);
        Assert.Equal("\"1.0000000000000000000000000002\"", body);
        Assert.Equal(200, omitted);
        Assert.Equal("\"none\"", defaultBody);
        using var openApi = JsonDocument.Parse(document);
        var root = openApi.RootElement;
        var schema = root.GetProperty("paths").GetProperty("/quotes").GetProperty("post")
            .GetProperty("requestBody").GetProperty("content").GetProperty("application/json").GetProperty("schema");

        if (schema.TryGetProperty("$ref", out var reference))
        {
            schema = root.GetProperty("components").GetProperty("schemas")
                .GetProperty(reference.GetString()!.Split('/')[^1]);
        }

        var amount = schema.GetProperty("properties").GetProperty("amount");
        Assert.Equal(["string", "null"], amount.GetProperty("type").EnumerateArray().Select(type => type.GetString())
            .OrderDescending(StringComparer.Ordinal));
        Assert.NotEmpty(amount.GetProperty("pattern").GetString()!);
        Assert.Contains("greater than 1.0000000000000000000000000001", amount.GetProperty("description").GetString(),
            StringComparison.Ordinal);
        Assert.False(amount.TryGetProperty("x-range", out _));
    }
}
