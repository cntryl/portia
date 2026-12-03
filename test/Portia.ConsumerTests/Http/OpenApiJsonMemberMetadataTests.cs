using System.Reflection;
using System.Text.Json;

namespace Cntryl.Portia.Consumer;

public sealed class OpenApiJsonMemberMetadataTests
{
    [Fact]
    public async Task ShouldDescribeFormInputGivenJsonMemberNumberOverride()
    {
        // Arrange
        var assembly = HttpConsumerScenario.Compile(
            """
            public sealed record Binding([property: JsonNumberHandling(JsonNumberHandling.Strict)] int Count)
                : IRequest<string>, ICallable;
            """,
            "request.Count.ToString(CultureInfo.InvariantCulture)",
            """
            app.MapPortiaPost<Binding, string>("/binding").DisableAntiforgery();
            app.MapPortiaOpenApi();
            """,
            """
            builder.Services.AddPortia().ConfigureJson(options => options.NumberHandling =
                JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString);
            """);

        // Act
        var (status, body) = await HttpConsumerScenario.RunAsync(assembly, "/openapi/v1.json");

        // Assert
        Assert.Equal(200, status);
        using var document = JsonDocument.Parse(body);
        var content = document.RootElement.GetProperty("paths").GetProperty("/binding").GetProperty("post")
            .GetProperty("requestBody").GetProperty("content");
        var formTypes = content.GetProperty("application/x-www-form-urlencoded").GetProperty("schema")
            .GetProperty("properties").GetProperty("count").GetProperty("type");
        Assert.Equal(["integer", "string"], formTypes.EnumerateArray().Select(type => type.GetString())
            .Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task ShouldDescribeNamedFloatingPointOutputGivenWriteAsString()
    {
        // Arrange
        var assembly = HttpConsumerScenario.Compile(
            """
            public sealed record Binding : IRequest<Page>, ICallable;
            public sealed record Page([property: JsonNumberHandling(JsonNumberHandling.WriteAsString)] double Value);
            """,
            "new Page(double.NaN)",
            """
            app.MapPortiaGet<Binding, Page>("/page");
            app.MapPortiaOpenApi();
            """,
            resultType: "Page");

        // Act
        var (status, body) = await HttpConsumerScenario.RunAsync(assembly, "/openapi/v1.json");

        // Assert
        Assert.Equal(200, status);
        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;
        var schema = root.GetProperty("paths").GetProperty("/page").GetProperty("get")
            .GetProperty("responses").GetProperty("200").GetProperty("content")
            .GetProperty("application/json").GetProperty("schema");

        if (schema.TryGetProperty("$ref", out var reference))
        {
            schema = root.GetProperty("components").GetProperty("schemas")
                .GetProperty(reference.GetString()!.Split('/')[^1]);
        }

        var value = schema.GetProperty("properties").GetProperty("value");
        Assert.Equal("string", value.GetProperty("type").GetString());
        Assert.Matches(value.GetProperty("pattern").GetString()!, "NaN");
        Assert.Matches(value.GetProperty("pattern").GetString()!, "-Infinity");
        Assert.DoesNotMatch(value.GetProperty("pattern").GetString()!, "invalid");
    }

    [Fact]
    public async Task ShouldDescribeQueryParameterGivenReadFromString()
    {
        // Arrange
        var assembly = HttpConsumerScenario.Compile(
            "public sealed record Binding(int Count) : IRequest<string>, ICallable;",
            "request.Count.ToString(CultureInfo.InvariantCulture)",
            """
            app.MapPortiaGet<Binding, string>("/binding");
            app.MapPortiaOpenApi();
            """,
            "builder.Services.AddPortia().ConfigureJson(options => options.NumberHandling = JsonNumberHandling.AllowReadingFromString);");

        // Act
        var (status, body) = await HttpConsumerScenario.RunAsync(assembly, "/openapi/v1.json");

        // Assert
        Assert.Equal(200, status);
        using var document = JsonDocument.Parse(body);
        var parameters = document.RootElement.GetProperty("paths").GetProperty("/binding").GetProperty("get")
            .GetProperty("parameters");
        var count = Assert.Single(parameters.EnumerateArray(), parameter => parameter.GetProperty("name").GetString() == "count");
        Assert.Equal(["integer", "string"], count.GetProperty("schema").GetProperty("type")
            .EnumerateArray().Select(type => type.GetString()).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task ShouldSeparateRequestAndResponseGivenTypeAndPropertyOverrides()
    {
        // Arrange
        var assembly = HttpConsumerScenario.Compile(
            """
            public sealed record Binding(Page Payload) : IRequest<Page>, ICallable;
            [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)]
            public sealed record Page(int Total, [property: JsonNumberHandling(JsonNumberHandling.Strict)] int Version);
            """,
            "request.Payload",
            """
            app.MapPortiaPost<Binding, Page>("/binding");
            app.MapPortiaOpenApi();
            """,
            """
            builder.Services.AddPortia().ConfigureJson(options =>
            {
                options.TypeInfoResolver = PortiaJsonMetadata.Resolver;
                options.NumberHandling = JsonNumberHandling.Strict;
            });
            """,
            "Page");

        // Act
        var (status, body) = await HttpConsumerScenario.RunAsync(assembly, "/openapi/v1.json");

        // Assert
        Assert.Equal(200, status);
        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;
        var operation = root.GetProperty("paths").GetProperty("/binding").GetProperty("post");
        var input = operation.GetProperty("requestBody").GetProperty("content").GetProperty("application/json")
            .GetProperty("schema").GetProperty("properties").GetProperty("payload");
        var output = operation.GetProperty("responses").GetProperty("200").GetProperty("content")
            .GetProperty("application/json").GetProperty("schema");

        if (input.TryGetProperty("$ref", out var inputReference))
        {
            input = root.GetProperty("components").GetProperty("schemas")
                .GetProperty(inputReference.GetString()!.Split('/')[^1]);
        }

        if (output.TryGetProperty("$ref", out var outputReference))
        {
            output = root.GetProperty("components").GetProperty("schemas")
                .GetProperty(outputReference.GetString()!.Split('/')[^1]);
        }

        var inputProperties = input.GetProperty("properties");
        var outputProperties = output.GetProperty("properties");
        Assert.Equal(["integer", "string"], inputProperties.GetProperty("total").GetProperty("type")
            .EnumerateArray().Select(type => type.GetString()).Order(StringComparer.Ordinal));
        Assert.Equal("integer", inputProperties.GetProperty("version").GetProperty("type").GetString());
        Assert.Equal("string", outputProperties.GetProperty("total").GetProperty("type").GetString());
        Assert.Equal("integer", outputProperties.GetProperty("version").GetProperty("type").GetString());
    }

    [Fact]
    public async Task ShouldHonorResolverOptionsGivenResponseNumberHandling()
    {
        // Arrange
        var assembly = HttpConsumerScenario.Compile(
            """
            public sealed record Binding : IRequest<Page>, ICallable;
            public sealed record Page(int Total);
            """,
            "new Page(42)",
            """
            app.MapPortiaGet<Binding, Page>("/page");
            app.MapPortiaOpenApi();
            """,
            """
            builder.Services.AddPortia().ConfigureJson(options =>
            {
                options.NumberHandling = JsonNumberHandling.AllowReadingFromString;
                options.TypeInfoResolver = new DefaultJsonTypeInfoResolver
                {
                    Modifiers = { info =>
                    {
                        if (info.Type == typeof(Page) && info.Options.NumberHandling == JsonNumberHandling.AllowReadingFromString)
                            info.Properties[0].Name = "configured_total";
                    } }
                };
            });
            """,
            "Page");

        // Act
        var (status, body) = await HttpConsumerScenario.RunAsync(assembly, "/openapi/v1.json");

        // Assert
        Assert.Equal(200, status);
        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;
        var schema = root.GetProperty("paths").GetProperty("/page").GetProperty("get")
            .GetProperty("responses").GetProperty("200").GetProperty("content")
            .GetProperty("application/json").GetProperty("schema");

        if (schema.TryGetProperty("$ref", out var reference))
        {
            schema = root.GetProperty("components").GetProperty("schemas")
                .GetProperty(reference.GetString()!.Split('/')[^1]);
        }

        Assert.Equal("integer", schema.GetProperty("properties").GetProperty("configured_total").GetProperty("type").GetString());
    }

    [Fact]
    public async Task ShouldDescribeRequestNumberAsNumberGivenWriteAsStringOnly()
    {
        // Arrange
        var assembly = HttpConsumerScenario.Compile(
            """
            public sealed record Binding(
                [property: JsonNumberHandling(JsonNumberHandling.WriteAsString)] int Value) : IRequest<string>, ICallable;
            """,
            "request.Value.ToString(CultureInfo.InvariantCulture)",
            """
            app.MapPortiaPost<Binding, string>("/binding");
            app.MapPortiaOpenApi();
            """,
            "builder.Services.AddPortia().ConfigureJson(options => options.NumberHandling = JsonNumberHandling.AllowReadingFromString);");

        // Act
        var (status, body) = await HttpConsumerScenario.RunAsync(assembly, "/openapi/v1.json");

        // Assert
        Assert.Equal(200, status);
        using var document = JsonDocument.Parse(body);
        var schema = document.RootElement.GetProperty("paths").GetProperty("/binding").GetProperty("post")
            .GetProperty("requestBody").GetProperty("content").GetProperty("application/json").GetProperty("schema");
        Assert.Equal("integer", schema.GetProperty("properties").GetProperty("value").GetProperty("type").GetString());
    }

    [Fact]
    public async Task ShouldDescribeResponseNumbersAsNumbersGivenReadFromString()
    {
        // Arrange
        var assembly = HttpConsumerScenario.Compile(
            """
            public sealed record Binding : IRequest<Page>, ICallable;
            public sealed record Page(int TotalCount);
            """,
            "new Page(42)",
            """
            app.MapPortiaGet<Binding, Page>("/page");
            app.MapPortiaOpenApi();
            """,
            """
            builder.Services.AddPortia().ConfigureJson(options =>
            {
                options.TypeInfoResolver = PortiaJsonMetadata.Resolver;
                options.NumberHandling = JsonNumberHandling.AllowReadingFromString;
            });
            """,
            "Page");

        // Act
        var (status, body) = await HttpConsumerScenario.RunAsync(assembly, "/openapi/v1.json", snake: true);

        // Assert
        Assert.Equal(200, status);
        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;
        var schema = root.GetProperty("paths").GetProperty("/page").GetProperty("get")
            .GetProperty("responses").GetProperty("200").GetProperty("content")
            .GetProperty("application/json").GetProperty("schema");

        if (schema.TryGetProperty("$ref", out var reference))
        {
            schema = root.GetProperty("components").GetProperty("schemas")
                .GetProperty(reference.GetString()!.Split('/')[^1]);
        }

        var count = schema.GetProperty("properties").GetProperty("total_count");
        Assert.Equal("integer", count.GetProperty("type").GetString());
        Assert.False(count.TryGetProperty("pattern", out _));
    }

    [Fact]
    public async Task ShouldDescribeResponseNumbersGivenPropertyWriteHandling()
    {
        // Arrange
        var assembly = HttpConsumerScenario.Compile(
            """
            public sealed record Binding : IRequest<Page>, ICallable;
            public sealed record Page(
                [property: JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)] int Number,
                [property: JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)] int Quoted,
                [property: JsonNumberHandling(JsonNumberHandling.Strict)] int Strict);
            """,
            "new Page(1, 2, 3)",
            """
            app.MapPortiaGet<Binding, Page>("/page");
            app.MapPortiaOpenApi();
            """,
            """
            builder.Services.AddPortia().ConfigureJson(options =>
            {
                options.TypeInfoResolver = PortiaJsonMetadata.Resolver;
                options.NumberHandling = JsonNumberHandling.AllowReadingFromString;
            });
            """,
            "Page");

        // Act
        var (status, body) = await HttpConsumerScenario.RunAsync(assembly, "/openapi/v1.json");

        // Assert
        Assert.Equal(200, status);
        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;
        var schema = root.GetProperty("paths").GetProperty("/page").GetProperty("get")
            .GetProperty("responses").GetProperty("200").GetProperty("content")
            .GetProperty("application/json").GetProperty("schema");

        if (schema.TryGetProperty("$ref", out var reference))
        {
            schema = root.GetProperty("components").GetProperty("schemas")
                .GetProperty(reference.GetString()!.Split('/')[^1]);
        }

        var properties = schema.GetProperty("properties");
        Assert.Equal("integer", properties.GetProperty("number").GetProperty("type").GetString());
        Assert.Equal("\"string\"", properties.GetProperty("quoted").GetProperty("type").GetRawText());
        Assert.Equal("integer", properties.GetProperty("strict").GetProperty("type").GetString());
    }

    [Fact]
    public async Task ShouldWriteResponseNumbersGivenPropertyWriteHandling()
    {
        // Arrange
        var assembly = HttpConsumerScenario.Compile(
            """
            public sealed record Binding : IRequest<Page>, ICallable;
            public sealed record Page(
                [property: JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)] int Number,
                [property: JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)] int Quoted);
            """,
            "new Page(1, 2)",
            "app.MapPortiaGet<Binding, Page>(\"/page\");",
            """
            builder.Services.AddPortia().ConfigureJson(options =>
            {
                options.TypeInfoResolver = PortiaJsonMetadata.Resolver;
                options.NumberHandling = JsonNumberHandling.AllowReadingFromString;
            });
            """,
            "Page");

        // Act
        var (status, body) = await HttpConsumerScenario.RunAsync(assembly, "/page");

        // Assert
        Assert.Equal(200, status);
        using var document = JsonDocument.Parse(body);
        Assert.Equal(JsonValueKind.Number, document.RootElement.GetProperty("number").ValueKind);
        Assert.Equal("2", document.RootElement.GetProperty("quoted").GetString());
    }

    [Fact]
    public async Task ShouldDescribeNestedResponseNumbersGivenCollectionWriteHandling()
    {
        // Arrange
        var assembly = HttpConsumerScenario.Compile(
            """
            public sealed record Binding : IRequest<Page>, ICallable;
            public sealed record Page(
                int? Total,
                [property: JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)] int[] Quoted,
                Detail Nested,
                [property: JsonNumberHandling(JsonNumberHandling.WriteAsString)] int? Optional = null);
            public sealed record Detail([property: JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)] int Count);
            """,
            "new Page(1, new[] { 2 }, new Detail(3))",
            """
            app.MapPortiaGet<Binding, Page>("/page");
            app.MapPortiaOpenApi();
            """,
            """
            builder.Services.AddPortia().ConfigureJson(options =>
            {
                options.TypeInfoResolver = PortiaJsonMetadata.Resolver;
                options.NumberHandling = JsonNumberHandling.AllowReadingFromString;
            });
            """,
            "Page");

        // Act
        var (status, body) = await HttpConsumerScenario.RunAsync(assembly, "/openapi/v1.json");

        // Assert
        Assert.Equal(200, status);
        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;
        var schema = root.GetProperty("paths").GetProperty("/page").GetProperty("get")
            .GetProperty("responses").GetProperty("200").GetProperty("content")
            .GetProperty("application/json").GetProperty("schema");

        if (schema.TryGetProperty("$ref", out var reference))
        {
            schema = root.GetProperty("components").GetProperty("schemas")
                .GetProperty(reference.GetString()!.Split('/')[^1]);
        }

        var properties = schema.GetProperty("properties");
        Assert.Equal(["integer", "null"], properties.GetProperty("total").GetProperty("type")
            .EnumerateArray().Select(type => type.GetString()).Order(StringComparer.Ordinal));
        Assert.Equal("string", properties.GetProperty("quoted").GetProperty("items").GetProperty("type").GetString());
        Assert.Equal("integer", properties.GetProperty("nested").GetProperty("properties")
            .GetProperty("count").GetProperty("type").GetString());
        Assert.Equal(["null", "string"], properties.GetProperty("optional").GetProperty("type")
            .EnumerateArray().Select(type => type.GetString()).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task ShouldBindQuotedNumbersGivenGeneratedNestedContracts()
    {
        // Arrange
        var assembly = CompileGeneratedNumberHandlingScenario();
        const string json = """{"top":"5","page":{"total_count":"6","item":{"count":"7"}}}""";

        // Act
        var (status, body) = await HttpConsumerScenario.RunAsync(assembly, "/binding", json, snake: true);

        // Assert
        Assert.Equal(200, status);
        Assert.Equal("\"18\"", body);
    }

    [Fact]
    public async Task ShouldDescribeQuotedNumbersGivenGeneratedNestedContracts()
    {
        // Arrange
        var assembly = CompileGeneratedNumberHandlingScenario();

        // Act
        var (status, body) = await HttpConsumerScenario.RunAsync(assembly, "/openapi/v1.json", snake: true);

        // Assert
        Assert.Equal(200, status);
        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;
        var properties = root.GetProperty("paths").GetProperty("/binding").GetProperty("post")
            .GetProperty("requestBody").GetProperty("content").GetProperty("application/json").GetProperty("schema")
            .GetProperty("properties");
        var pageReference = properties.GetProperty("page").GetProperty("$ref").GetString()!.Split('/')[^1];
        var page = root.GetProperty("components").GetProperty("schemas").GetProperty(pageReference).GetProperty("properties");
        var count = page.GetProperty("item").GetProperty("properties").GetProperty("count");

        foreach (var member in new[] { properties.GetProperty("top"), page.GetProperty("total_count"), count })
        {
            var types = member.GetProperty("type");
            Assert.Equal(JsonValueKind.Array, types.ValueKind);
            Assert.Equal(["integer", "string"], types.EnumerateArray().Select(type => type.GetString()));
            Assert.Matches(member.GetProperty("pattern").GetString()!, "+01");
            Assert.DoesNotMatch(member.GetProperty("pattern").GetString()!, "1\n");
        }
    }

    static Assembly CompileGeneratedNumberHandlingScenario() =>
        HttpConsumerScenario.Compile(
            """
            public sealed record Binding(int Top, Page<Child> Page) : IRequest<string>, ICallable;
            public sealed record Page<T>(int TotalCount, T Item);
            public sealed record Child(int Count);
            """,
            "(request.Top + request.Page.TotalCount + request.Page.Item.Count).ToString(CultureInfo.InvariantCulture)",
            """
            app.MapPortiaPost<Binding, string>("/binding");
            app.MapPortiaOpenApi();
            """,
            """
            builder.Services.AddPortia().ConfigureJson(options =>
            {
                options.TypeInfoResolver = PortiaJsonMetadata.Resolver;
                options.NumberHandling = JsonNumberHandling.AllowReadingFromString;
            });
            """);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldDocumentResolvedJsonMemberNameGivenApplicationMetadataRename(bool acceptsForm)
    {
        // Arrange
        var assembly = HttpConsumerScenario.Compile(
            "public sealed record Binding(int Value) : IRequest<string>, ICallable;",
            "request.Value.ToString(CultureInfo.InvariantCulture)",
            $$"""
              app.MapPortiaPost<Binding, string>("/binding"){{(acceptsForm ? ".DisableAntiforgery()" : "")}};
              app.MapPortiaOpenApi();
              """,
            """
            builder.Services.AddPortia().ConfigureJson(options => options.TypeInfoResolver =
                new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver
                {
                    Modifiers = { info => { if (info.Type == typeof(Binding)) info.Properties[0].Name = "custom"; } }
                });
            """);

        // Act
        var (runtimeStatus, runtimeBody) = await HttpConsumerScenario.RunAsync(assembly, "/binding", "{\"custom\":16}");

        // Assert
        Assert.Equal(200, runtimeStatus);
        Assert.Equal("\"16\"", runtimeBody);

        var (status, body) = await HttpConsumerScenario.RunAsync(assembly, "/openapi/v1.json");

        Assert.Equal(200, status);
        using var document = JsonDocument.Parse(body);
        var schema = document.RootElement.GetProperty("paths").GetProperty("/binding").GetProperty("post")
            .GetProperty("requestBody").GetProperty("content").GetProperty("application/json").GetProperty("schema");
        Assert.True(schema.GetProperty("properties").TryGetProperty("custom", out _));
        Assert.DoesNotContain("value",
            schema.GetProperty("required").EnumerateArray().Select(value => value.GetString()));

        if (acceptsForm)
        {
            var formSchema = document.RootElement.GetProperty("paths").GetProperty("/binding").GetProperty("post")
                .GetProperty("requestBody").GetProperty("content").GetProperty("application/x-www-form-urlencoded")
                .GetProperty("schema");
            Assert.True(formSchema.GetProperty("properties").TryGetProperty("value", out _));
            Assert.False(formSchema.GetProperty("properties").TryGetProperty("custom", out _));
        }
    }

    [Fact]
    public async Task ShouldKeepDescriptionsLocalGivenDifferentJsonAndFormWireNames()
    {
        // Arrange
        var assembly = HttpConsumerScenario.Compile(
            "public sealed record Binding(int Value) : IRequest<string>, ICallable;",
            "request.Value.ToString(CultureInfo.InvariantCulture)",
            """
            app.MapPortiaPost<Binding, string>("/binding").DisableAntiforgery();
            app.MapPortiaOpenApi();
            """,
            """
            builder.Services.AddPortia().ConfigureJson(options => options.TypeInfoResolver =
                new DefaultJsonTypeInfoResolver
                {
                    Modifiers = { info => { if (info.Type == typeof(Binding)) info.Properties[0].Name = "custom"; } }
                }).AddHttp(options =>
                {
                    options.OpenApi.DescribeMember("custom", "JSON value.");
                    options.OpenApi.DescribeMember("value", "Form value.");
                });
            """);

        // Act
        var (status, body) = await HttpConsumerScenario.RunAsync(assembly, "/openapi/v1.json");

        // Assert
        Assert.Equal(200, status);
        using var document = JsonDocument.Parse(body);
        var content = document.RootElement.GetProperty("paths").GetProperty("/binding").GetProperty("post")
            .GetProperty("requestBody").GetProperty("content");
        Assert.Equal("JSON value.", content.GetProperty("application/json").GetProperty("schema")
            .GetProperty("properties").GetProperty("custom").GetProperty("description").GetString());
        Assert.Equal("Form value.", content.GetProperty("application/x-www-form-urlencoded").GetProperty("schema")
            .GetProperty("properties").GetProperty("value").GetProperty("description").GetString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldResolveDescriptionIdentityGivenApplicationMetadataRename(bool parameterless)
    {
        // Arrange
        var assembly = HttpConsumerScenario.Compile(
            parameterless
                ? "public sealed record Binding : IRequest<string>, ICallable { public int Value { get; init; } }"
                : "public sealed record Binding(int Value) : IRequest<string>, ICallable;",
            "request.Value.ToString(CultureInfo.InvariantCulture)",
            """
                app.MapPortiaPost<Binding, string>("/binding", c => c
                    .Accepts<Binding>("application/json").OnBind(_ => new Binding {{VALUE}})).WithSummary("Bind input.");
                app.MapPortiaOpenApi();
                """.Replace("{{VALUE}}", parameterless ? "{ Value = 1 }" : "(1)"),
            """
            builder.Services.AddPortia().ConfigureJson(options => options.TypeInfoResolver =
                new DefaultJsonTypeInfoResolver
                {
                    Modifiers = { info => { if (info.Type == typeof(Binding)) info.Properties[0].Name = "custom"; } }
                }).AddHttp(options =>
                {
                    options.OpenApi.RequireDescriptions = true;
                    options.OpenApi.DescribeSchema<Binding>("Input.", d => d.Property(x => x.Value, "Declared value."));
                });
            """);

        // Act
        var (status, body) = await HttpConsumerScenario.RunAsync(assembly, "/openapi/v1.json");

        // Assert
        Assert.Equal(200, status);
        using var document = JsonDocument.Parse(body);
        var schemas = document.RootElement.GetProperty("components").GetProperty("schemas");
        var schema = Assert.Single(schemas.EnumerateObject(),
            item => item.Name.StartsWith("Portia_", StringComparison.Ordinal)).Value;
        Assert.Equal("Input.", schema.GetProperty("description").GetString());
        Assert.Equal("Declared value.",
            schema.GetProperty("properties").GetProperty("custom").GetProperty("description").GetString());
    }

    [Fact]
    public async Task ShouldRejectPropertyDescriptionGivenIgnoredJsonMember()
    {
        // Arrange
        var assembly = HttpConsumerScenario.Compile(
            "public sealed record Binding([property: JsonIgnore] int Value) : IRequest<string>, ICallable;",
            "request.Value.ToString(CultureInfo.InvariantCulture)",
            """
            app.MapPortiaPost<Binding, string>("/binding", c => c
                .Accepts<Binding>("application/json").OnBind(_ => new Binding(1)));
            app.MapPortiaOpenApi();
            """,
            """
            builder.Services.AddPortia().AddHttp(options => options.OpenApi
                .DescribeSchema<Binding>("Input.", d => d.Property(x => x.Value, "Ignored value.")));
            """);

        // Act
        var exception = await Record.ExceptionAsync(() => HttpConsumerScenario.RunAsync(assembly, "/openapi/v1.json"));

        // Assert
        var failure = Assert.IsType<InvalidOperationException>(exception);
        Assert.True(failure.Message.Contains("not present in its JSON contract", StringComparison.Ordinal),
            failure.ToString());
    }

    [Fact]
    public async Task ShouldDocumentMemberNumberHandlingGivenDifferentScalarContracts()
    {
        // Arrange
        var assembly = HttpConsumerScenario.Compile(
            """
            public sealed record Binding(
                [property: JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)] int First,
                int Second) : IRequest<string>, ICallable;
            """,
            "request.First.ToString(CultureInfo.InvariantCulture) + \",\" + request.Second.ToString(CultureInfo.InvariantCulture)",
            """
            app.MapPortiaPost<Binding, string>("/binding");
            app.MapPortiaOpenApi();
            """,
            "builder.Services.AddPortia().ConfigureJson(options => options.NumberHandling = JsonNumberHandling.Strict);");

        // Act
        var (runtimeStatus, runtimeBody) = await HttpConsumerScenario.RunAsync(assembly, "/binding",
            "{\"first\":\"16\",\"second\":32}");

        // Assert
        Assert.Equal(200, runtimeStatus);
        Assert.Equal("\"16,32\"", runtimeBody);

        var (status, body) = await HttpConsumerScenario.RunAsync(assembly, "/openapi/v1.json");

        Assert.Equal(200, status);
        using var document = JsonDocument.Parse(body);
        var properties = document.RootElement.GetProperty("paths").GetProperty("/binding").GetProperty("post")
            .GetProperty("requestBody").GetProperty("content").GetProperty("application/json").GetProperty("schema")
            .GetProperty("properties");
        Assert.Contains("\"string\"", properties.GetProperty("first").GetProperty("type").GetRawText(),
            StringComparison.Ordinal);
        Assert.Equal("integer", properties.GetProperty("second").GetProperty("type").GetString());
    }
}
