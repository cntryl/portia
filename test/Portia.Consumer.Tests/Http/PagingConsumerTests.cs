using System.Text.Json;

namespace Cntryl.Portia.Consumer;

public sealed class PagingConsumerTests
{
    [Fact]
    public async Task ShouldReturnAndDescribePagesGivenPagingMemberOnGet()
    {
        // Arrange
        var assembly = HttpConsumerScenario.Compile(
            """
            public sealed record Binding(string Collection, PageRequest Page) : IRequest<Page<string>>, ICallable, IReadOnlyRequest;
            """,
            "SnapshotPaging.ReadPage(request.Collection, new[] { \"alpha\", \"beta\", \"gamma\" }, request.Page).Value",
            "app.MapPortiaGet<Binding, Page<string>>(\"/items/{collection}\"); app.MapPortiaOpenApi();",
            resultType: "Page<string>");

        // Act
        var (firstStatus, firstBody) = await HttpConsumerScenario.RunAsync(assembly, "/items/current?limit=2&includeTotal=true");
        using var first = JsonDocument.Parse(firstBody);
        var cursor = first.RootElement.GetProperty("nextCursor").GetString();
        var (secondStatus, secondBody) = await HttpConsumerScenario.RunAsync(assembly, "/items/current?limit=2&cursor=" + cursor);
        var (documentStatus, document) = await HttpConsumerScenario.RunAsync(assembly, "/openapi/v1.json");

        // Assert
        Assert.Equal(200, firstStatus);
        Assert.Equal(200, secondStatus);
        Assert.Equal(200, documentStatus);
        Assert.Equal(["alpha", "beta"], first.RootElement.GetProperty("items").EnumerateArray().Select(item => item.GetString()));
        Assert.Equal(3, first.RootElement.GetProperty("total").GetInt64());
        Assert.NotNull(cursor);
        using var second = JsonDocument.Parse(secondBody);
        Assert.Equal("gamma", Assert.Single(second.RootElement.GetProperty("items").EnumerateArray()).GetString());
        Assert.False(second.RootElement.TryGetProperty("nextCursor", out _));
        Assert.False(second.RootElement.TryGetProperty("total", out _));

        using var openApi = JsonDocument.Parse(document);
        var operation = openApi.RootElement.GetProperty("paths").GetProperty("/items/{collection}").GetProperty("get");
        var parameters = operation.GetProperty("parameters").EnumerateArray()
            .Where(item => item.GetProperty("in").GetString() == "query")
            .ToDictionary(item => item.GetProperty("name").GetString()!, StringComparer.Ordinal);
        Assert.Equal(["cursor", "includeTotal", "limit"], parameters.Keys.Order(StringComparer.Ordinal));
        Assert.All(parameters.Values, item => Assert.False(item.TryGetProperty("required", out var required) && required.GetBoolean()));
        var limit = parameters["limit"].GetProperty("schema");
        Assert.Equal(1, limit.GetProperty("minimum").GetInt32());
        Assert.Equal(200, limit.GetProperty("maximum").GetInt32());
        Assert.Equal(50, limit.GetProperty("default").GetInt32());
    }

    [Theory]
    [InlineData("limit=0")]
    [InlineData("limit=201")]
    [InlineData("limit=2&limit=2")]
    [InlineData("limit=bogus")]
    [InlineData("includeTotal=maybe")]
    [InlineData("cursor=")]
    public async Task ShouldRejectBeforeHandlerGivenInvalidPageQuery(string query)
    {
        // Arrange
        var assembly = HttpConsumerScenario.Compile(
            """
            public sealed record Binding(PageRequest Page) : IRequest<string>, ICallable, IReadOnlyRequest
            {
                public static string FailIfDispatched() => throw new InvalidOperationException("The invalid request reached its handler.");
            }
            """,
            "Binding.FailIfDispatched()", "app.MapPortiaGet<Binding, string>(\"/items\");",
            resultType: "string");

        // Act
        var (status, _) = await HttpConsumerScenario.RunAsync(assembly, "/items?" + query);

        // Assert
        Assert.Equal(400, status);
    }
}
