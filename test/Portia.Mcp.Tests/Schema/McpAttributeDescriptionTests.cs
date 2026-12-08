using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Json.Schema;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Server;

namespace Cntryl.Portia.Tests;

public sealed class McpAttributeDescriptionTests
{
    [Fact]
    public void ShouldDescribeOnlySuppliedEndpointsGivenOneSidedDecimalRanges()
    {
        // Arrange
        var services = new ServiceCollection();
        _ = services.AddPortia().AddRequestHandler<DecimalRangeToolHandler>().AddMcpTool<DecimalRangeTool>();
        using var provider = services.BuildServiceProvider();

        // Act
        var input = provider.GetServices<McpServerTool>().Single().ProtocolTool.InputSchema;

        // Assert
        var properties = input.GetProperty("properties");
        var floor = properties.GetProperty("floor").GetProperty("x-range");
        Assert.Equal("0", floor.GetProperty("minimum").GetString());
        Assert.True(floor.GetProperty("minimumIsExclusive").GetBoolean());
        Assert.False(floor.TryGetProperty("maximum", out _));
        Assert.False(floor.TryGetProperty("maximumIsExclusive", out _));
        var cap = properties.GetProperty("cap").GetProperty("x-range");
        Assert.Equal("1.0000000000000000000000000001", cap.GetProperty("maximum").GetString());
        Assert.False(cap.GetProperty("maximumIsExclusive").GetBoolean());
        Assert.False(cap.TryGetProperty("minimum", out _));
        Assert.False(cap.TryGetProperty("minimumIsExclusive", out _));
    }

    [Theory]
    [InlineData("1", true)]
    [InlineData("01", true)]
    [InlineData("+1", false)]
    [InlineData("-0", false)]
    public void ShouldMatchUnsignedInputGivenReadFromString(string value, bool valid)
    {
        // Arrange
        var services = new ServiceCollection();
        _ = services.AddPortia().ConfigureJson(options => options.NumberHandling = JsonNumberHandling.AllowReadingFromString)
            .AddRequestHandler<UnsignedNumberToolHandler>().AddMcpTool<UnsignedNumberTool>();
        using var provider = services.BuildServiceProvider();
        using var payload = JsonDocument.Parse("{\"value\":" + JsonSerializer.Serialize(value) + "}");

        // Act
        var tool = provider.GetServices<McpServerTool>().Single().ProtocolTool;

        // Assert
        var input = JsonSchema.Build(tool.InputSchema, new BuildOptions { Dialect = Dialect.Draft202012 });
        Assert.Equal(valid, input.Evaluate(payload.RootElement).IsValid);
    }

    [Theory]
    [InlineData(" \t+42\r\n")]
    [InlineData("-0")]
    public void ShouldAcceptParsedValuesGivenReadable128BitIntegers(string value)
    {
        // Arrange
        var services = new ServiceCollection();
        _ = services.AddPortia().ConfigureJson(options => options.NumberHandling = JsonNumberHandling.AllowReadingFromString)
            .AddRequestHandler<WideIntegerToolHandler>().AddMcpTool<WideIntegerTool>();
        using var provider = services.BuildServiceProvider();
        var json = provider.GetRequiredKeyedService<JsonSerializerOptions>(PortiaServiceKeys.Json);
        var encoded = JsonSerializer.Serialize(value);
        using var payload = JsonDocument.Parse("{\"first\":" + encoded + ",\"second\":" + encoded + "}");
        var bound = JsonSerializer.Deserialize(payload.RootElement, json.GetTypeInfo<WideIntegerTool>());

        // Act
        var tool = provider.GetServices<McpServerTool>().Single().ProtocolTool;

        // Assert
        Assert.NotNull(bound);
        var input = JsonSchema.Build(tool.InputSchema, new BuildOptions { Dialect = Dialect.Draft202012 });
        Assert.True(input.Evaluate(payload.RootElement).IsValid);
    }

    [Theory]
    [InlineData("1\n")]
    [InlineData("١")]
    [InlineData("1e")]
    [InlineData("+")]
    public void ShouldRejectInvalidIntegerStringsGivenReadFromString(string value)
    {
        // Arrange
        var services = new ServiceCollection();
        _ = services.AddPortia().ConfigureJson(options => options.NumberHandling = JsonNumberHandling.AllowReadingFromString)
            .AddRequestHandler<NumberToolHandler>().AddMcpTool<NumberTool>();
        using var provider = services.BuildServiceProvider();
        using var payload = JsonDocument.Parse("{\"value\":" + JsonSerializer.Serialize(value) + "}");

        // Act
        var tool = provider.GetServices<McpServerTool>().Single().ProtocolTool;

        // Assert
        var input = JsonSchema.Build(tool.InputSchema, new BuildOptions { Dialect = Dialect.Draft202012 });
        Assert.False(input.Evaluate(payload.RootElement).IsValid);
    }

    [Theory]
    [InlineData("+1.2")]
    [InlineData("01.2")]
    [InlineData(".5")]
    [InlineData("1.")]
    [InlineData("1e+2")]
    public void ShouldAcceptReadableDecimalStringsGivenReadFromString(string value)
    {
        // Arrange
        var services = new ServiceCollection();
        _ = services.AddPortia().AddRequestHandler<DecimalReadToolHandler>().AddMcpTool<DecimalReadTool>();
        using var provider = services.BuildServiceProvider();
        var json = provider.GetRequiredKeyedService<JsonSerializerOptions>(PortiaServiceKeys.Json);
        using var payload = JsonDocument.Parse("{\"value\":\"" + value + "\"}");
        var bound = JsonSerializer.Deserialize(payload.RootElement, json.GetTypeInfo<DecimalReadTool>());

        // Act
        var tool = provider.GetServices<McpServerTool>().Single().ProtocolTool;

        // Assert
        Assert.NotNull(bound);
        var input = JsonSchema.Build(tool.InputSchema, new BuildOptions { Dialect = Dialect.Draft202012 });
        Assert.True(input.Evaluate(payload.RootElement).IsValid);
    }

    [Theory]
    [InlineData("+1")]
    [InlineData("01")]
    [InlineData("0002")]
    public void ShouldAcceptReadableIntegerStringsGivenReadFromString(string value)
    {
        // Arrange
        var services = new ServiceCollection();
        _ = services.AddPortia().ConfigureJson(options => options.NumberHandling = JsonNumberHandling.AllowReadingFromString)
            .AddRequestHandler<NumberToolHandler>().AddMcpTool<NumberTool>();
        using var provider = services.BuildServiceProvider();
        var json = provider.GetRequiredKeyedService<JsonSerializerOptions>(PortiaServiceKeys.Json);
        using var payload = JsonDocument.Parse("{\"value\":\"" + value + "\"}");
        var bound = JsonSerializer.Deserialize(payload.RootElement, json.GetTypeInfo<NumberTool>());

        // Act
        var tool = provider.GetServices<McpServerTool>().Single().ProtocolTool;

        // Assert
        Assert.NotNull(bound);
        var input = JsonSchema.Build(tool.InputSchema, new BuildOptions { Dialect = Dialect.Draft202012 });
        Assert.True(input.Evaluate(payload.RootElement).IsValid);
    }

    [Theory]
    [InlineData("+1.2")]
    [InlineData("01.2")]
    [InlineData(".5")]
    [InlineData("1.")]
    [InlineData("1e+2")]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    [InlineData("-Infinity")]
    public void ShouldAcceptReadableFloatingPointConstantsGivenReadFromString(string value)
    {
        // Arrange
        var services = new ServiceCollection();
        _ = services.AddPortia().AddRequestHandler<FloatReadToolHandler>().AddMcpTool<FloatReadTool>();
        using var provider = services.BuildServiceProvider();
        var json = provider.GetRequiredKeyedService<JsonSerializerOptions>(PortiaServiceKeys.Json);
        using var payload = JsonDocument.Parse("{\"value\":\"" + value + "\"}");
        var bound = JsonSerializer.Deserialize(payload.RootElement, json.GetTypeInfo<FloatReadTool>());

        // Act
        var tool = provider.GetServices<McpServerTool>().Single().ProtocolTool;

        // Assert
        Assert.NotNull(bound);
        var input = JsonSchema.Build(tool.InputSchema, new BuildOptions { Dialect = Dialect.Draft202012 });
        Assert.True(input.Evaluate(payload.RootElement).IsValid);
    }

    [Fact]
    public void ShouldMatchNullableOutputGivenUnderlyingTypeNumberOverride()
    {
        // Arrange
        var services = new ServiceCollection();
        _ = services.AddPortia().ConfigureJson(options => options.TypeInfoResolver =
                new DefaultJsonTypeInfoResolver
                {
                    Modifiers = { info => { if (info.Type == typeof(int)) info.NumberHandling = JsonNumberHandling.WriteAsString; } }
                })
            .AddRequestHandler<NullableNumberToolHandler>().AddMcpTool<NullableNumberTool>();
        using var provider = services.BuildServiceProvider();
        var json = provider.GetRequiredKeyedService<JsonSerializerOptions>(PortiaServiceKeys.Json);
        var payload = JsonSerializer.SerializeToElement(new NullableNumberReply(5), json.GetTypeInfo<NullableNumberReply>());

        // Act
        var tool = provider.GetServices<McpServerTool>().Single().ProtocolTool;

        // Assert
        var result = tool.OutputSchema!.Value.GetProperty("properties").GetProperty("result");
        var schema = JsonSchema.Build(result, new BuildOptions { Dialect = Dialect.Draft202012 });
        Assert.True(schema.Evaluate(payload).IsValid);
        using var opposite = JsonDocument.Parse(payload.GetProperty("value").ValueKind == JsonValueKind.String
            ? "{\"value\":5}"
            : "{\"value\":\"5\"}");
        Assert.False(schema.Evaluate(opposite.RootElement).IsValid);
    }

    [Theory]
    [InlineData(false, "{\"result\":{\"count\":5,\"missing\":null}}", true)]
    [InlineData(false, "{\"result\":{\"count\":\"5\"}}", false)]
    [InlineData(true, "{\"result\":{\"count\":\"5\",\"missing\":null}}", true)]
    [InlineData(true, "{\"result\":{\"count\":5}}", false)]
    public void ShouldDescribeDictionaryValuesGivenGlobalWriteHandling(bool writeStrings, string instance, bool valid)
    {
        // Arrange
        var services = new ServiceCollection();
        _ = services.AddPortia().ConfigureJson(options => options.NumberHandling =
                JsonNumberHandling.AllowReadingFromString |
                (writeStrings ? JsonNumberHandling.WriteAsString : JsonNumberHandling.Strict))
            .AddRequestHandler<DictionaryToolHandler>().AddMcpTool<DictionaryTool>();
        using var provider = services.BuildServiceProvider();

        // Act
        var tool = provider.GetServices<McpServerTool>().Single().ProtocolTool;

        // Assert
        var output = JsonSchema.Build(tool.OutputSchema!.Value, new BuildOptions { Dialect = Dialect.Draft202012 });
        using var document = JsonDocument.Parse(instance);
        Assert.Equal(valid, output.Evaluate(document.RootElement).IsValid);
    }

    [Fact]
    public void ShouldProduceValidInputExampleGivenWriteAsStringWithoutStringReads()
    {
        // Arrange
        var services = new ServiceCollection();
        _ = services.AddPortia().ConfigureJson(options => options.NumberHandling = JsonNumberHandling.WriteAsString)
            .AddExample("number", new NumberTool(1), use: PortiaContractUse.Input)
            .AddRequestHandler<NumberToolHandler>().AddMcpTool<NumberTool>();
        using var provider = services.BuildServiceProvider();

        // Act
        var tool = provider.GetServices<McpServerTool>().Single().ProtocolTool;

        // Assert
        var example = tool.InputSchema.GetProperty("examples")[0];
        var input = JsonSchema.Build(tool.InputSchema, new BuildOptions { Dialect = Dialect.Draft202012 });
        Assert.True(input.Evaluate(example).IsValid);
        Assert.Equal(1, example.GetProperty("value").GetInt32());
    }

    [Theory]
    [InlineData(double.NaN, "NaN")]
    [InlineData(double.PositiveInfinity, "Infinity")]
    [InlineData(double.NegativeInfinity, "-Infinity")]
    public void ShouldAcceptSerializedFloatingPointConstantsGivenWriteAsString(double value, string expected)
    {
        // Arrange
        var services = new ServiceCollection();
        _ = services.AddPortia().AddRequestHandler<FloatWriteToolHandler>().AddMcpTool<FloatWriteTool>();
        using var provider = services.BuildServiceProvider();
        var json = provider.GetRequiredKeyedService<JsonSerializerOptions>(PortiaServiceKeys.Json);
        var payload = JsonSerializer.SerializeToElement(new FloatWriteReply(value), json.GetTypeInfo<FloatWriteReply>());

        // Act
        var tool = provider.GetServices<McpServerTool>().Single().ProtocolTool;

        // Assert
        Assert.Equal(expected, payload.GetProperty("value").GetString());
        var result = tool.OutputSchema!.Value.GetProperty("properties").GetProperty("result");
        var schema = JsonSchema.Build(result, new BuildOptions { Dialect = Dialect.Draft202012 });
        Assert.True(schema.Evaluate(payload).IsValid);
    }

    [Theory]
    [InlineData("\"1.5\"", true)]
    [InlineData("\"NaN\"", true)]
    [InlineData("null", true)]
    [InlineData("1.5", false)]
    [InlineData("\"invalid\"", false)]
    public void ShouldMatchFloatingPointOutputGivenQuotedNamedAndNullableValues(string value, bool valid)
    {
        // Arrange
        var services = new ServiceCollection();
        _ = services.AddPortia().AddRequestHandler<FloatToolHandler>().AddMcpTool<FloatTool>();
        using var provider = services.BuildServiceProvider();

        // Act
        var tool = provider.GetServices<McpServerTool>().Single().ProtocolTool;

        // Assert
        var output = JsonSchema.Build(tool.OutputSchema!.Value, new BuildOptions { Dialect = Dialect.Draft202012 });
        using var instance = JsonDocument.Parse("{\"result\":{\"value\":" + value + "}}");
        Assert.Equal(valid, output.Evaluate(instance.RootElement).IsValid);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void ShouldMatchNumericWireDirectionGivenGlobalNumberHandling(bool readStrings, bool writeStrings)
    {
        // Arrange
        var services = new ServiceCollection();
        _ = services.AddPortia().ConfigureJson(options => options.NumberHandling =
                (readStrings ? JsonNumberHandling.AllowReadingFromString : JsonNumberHandling.Strict) |
                (writeStrings ? JsonNumberHandling.WriteAsString : JsonNumberHandling.Strict))
            .AddRequestHandler<NumberToolHandler>().AddMcpTool<NumberTool>();
        using var provider = services.BuildServiceProvider();

        // Act
        var tool = provider.GetServices<McpServerTool>().Single().ProtocolTool;

        // Assert
        var input = JsonSchema.Build(tool.InputSchema, new BuildOptions { Dialect = Dialect.Draft202012 });
        var output = JsonSchema.Build(tool.OutputSchema!.Value, new BuildOptions { Dialect = Dialect.Draft202012 });
        using var numericInput = JsonDocument.Parse("""{"value":1}""");
        using var stringInput = JsonDocument.Parse("""{"value":"1"}""");
        using var numericOutput = JsonDocument.Parse("""{"result":{"value":1,"quoted":"2"}}""");
        using var stringOutput = JsonDocument.Parse("""{"result":{"value":"1","quoted":"2"}}""");
        Assert.True(input.Evaluate(numericInput.RootElement).IsValid);
        Assert.Equal(readStrings, input.Evaluate(stringInput.RootElement).IsValid);
        Assert.Equal(!writeStrings, output.Evaluate(numericOutput.RootElement).IsValid);
        Assert.Equal(writeStrings, output.Evaluate(stringOutput.RootElement).IsValid);
    }

    [Fact]
    public void ShouldPreserveSerializerOptionsGivenCustomOutputExampleConverter()
    {
        // Arrange
        var services = new ServiceCollection();
        _ = services.AddPortia().ConfigureJson(options =>
                options.NumberHandling = JsonNumberHandling.AllowReadingFromString)
            .AddExample("options", new OptionsSensitiveReply(), use: PortiaContractUse.Output)
            .AddRequestHandler<OptionsSensitiveToolHandler>().AddMcpTool<OptionsSensitiveTool>();
        using var provider = services.BuildServiceProvider();

        // Act
        var tool = provider.GetServices<McpServerTool>().Single().ProtocolTool;

        // Assert
        var example = tool.OutputSchema!.Value.GetProperty("properties").GetProperty("result").GetProperty("examples")[0];
        Assert.Equal("configured", example.GetString());
    }

    [Fact]
    public void ShouldDescribeNumberDirectionGivenReadAndWriteHandling()
    {
        // Arrange
        var services = new ServiceCollection();
        _ = services.AddPortia().ConfigureJson(options =>
                options.NumberHandling = JsonNumberHandling.AllowReadingFromString)
            .AddRequestHandler<NumberToolHandler>().AddMcpTool<NumberTool>();
        using var provider = services.BuildServiceProvider();

        // Act
        var tool = provider.GetServices<McpServerTool>().Single().ProtocolTool;

        // Assert
        var input = tool.InputSchema.GetProperty("properties").GetProperty("value").GetProperty("type");
        Assert.Equal(["integer", "string"], input.EnumerateArray().Select(type => type.GetString())
            .Order(StringComparer.Ordinal));
        var output = tool.OutputSchema!.Value.GetProperty("properties").GetProperty("result").GetProperty("properties");
        Assert.Equal("integer", output.GetProperty("value").GetProperty("type").GetString());
        Assert.Equal("string", output.GetProperty("quoted").GetProperty("type").GetString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ShouldDescribeBothSchemasGivenStandardModelAttributes(bool overrides)
    {
        // Arrange
        var services = new ServiceCollection();
        _ = services.AddPortia().ConfigureJson(options => options.TypeInfoResolver =
                McpAttributeJsonContext.Default.WithAddedModifier(info =>
                {
                    if (info.Type == typeof(AnnotatedTool))
                        info.Properties.Single(property => property.Name == "user_name").Name = "resolver_name";
                }))
            .AddRequestHandler<AnnotatedToolHandler>().AddMcpTool<AnnotatedTool>(options =>
            {
                if (overrides)
                {
                    _ = options.DescribedAs("Application tool.")
                        .DescribeProperty(nameof(AnnotatedTool.UserName), "Application name.", "resolver_name");
                }
            });
        using var provider = services.BuildServiceProvider();

        // Act
        var tool = Assert.Single(provider.GetServices<McpServerTool>()).ProtocolTool;

        // Assert
        Assert.Equal(overrides ? "Application tool." : "Attributed tool.", tool.Description);
        var input = tool.InputSchema.GetProperty("properties");
        Assert.Equal(overrides ? "Application name." : "Attributed user name.",
            input.GetProperty("resolver_name").GetProperty("description").GetString());
        Assert.Equal("Optional details.", input.GetProperty("details").GetProperty("description").GetString());
        var output = tool.OutputSchema!.Value.GetProperty("properties").GetProperty("result");
        Assert.Equal("Attributed payload.", output.GetProperty("description").GetString());
        Assert.Equal("Attributed value.", output.GetProperty("properties").GetProperty("wire-value")
            .GetProperty("description").GetString());
    }

    [Fact]
    public void ShouldUseFriendlyToolTitleGivenDisplayNameAttribute()
    {
        // Arrange
        var services = new ServiceCollection();
        _ = services.AddPortia().AddRequestHandler<AnnotatedToolHandler>().AddMcpTool<AnnotatedTool>();
        using var provider = services.BuildServiceProvider();

        // Act
        var tool = Assert.Single(provider.GetServices<McpServerTool>()).ProtocolTool;

        // Assert
        Assert.Equal("Friendly tool title", tool.Title);
        Assert.Equal("Friendly tool title", tool.InputSchema.GetProperty("title").GetString());
    }

    [Fact]
    public void ShouldKeepTypeTitleGivenOpaqueConverterSchema()
    {
        // Arrange
        var services = new ServiceCollection();
        _ = services.AddPortia().AddRequestHandler<OpaqueToolHandler>().AddMcpTool<OpaqueTool>();
        using var provider = services.BuildServiceProvider();

        // Act
        var tool = Assert.Single(provider.GetServices<McpServerTool>()).ProtocolTool;

        // Assert
        Assert.Equal("Opaque payload",
            tool.OutputSchema!.Value.GetProperty("properties").GetProperty("result").GetProperty("title").GetString());
    }

    [Fact]
    public void ShouldExposePopulatedMembersGivenReadOnlyCollectionInput()
    {
        // Arrange
        var services = new ServiceCollection();
        _ = services.AddPortia().AddRequestHandler<PopulatedToolHandler>().AddMcpTool<PopulatedTool>();
        using var provider = services.BuildServiceProvider();
        var json = provider.GetRequiredKeyedService<JsonSerializerOptions>(PortiaServiceKeys.Json);

        // Act
        var tool = Assert.Single(provider.GetServices<McpServerTool>()).ProtocolTool;
        var bound = JsonSerializer.Deserialize("{\"values\":[1,2]}", json.GetTypeInfo<PopulatedPayload>());

        // Assert
        Assert.Equal([1, 2], bound!.Values);
        Assert.True(tool.InputSchema.GetProperty("properties").GetProperty("payload").GetProperty("properties")
            .TryGetProperty("values", out _));
    }

    [Fact]
    public void ShouldAcceptActualOutputGivenConditionalPropertyOmission()
    {
        // Arrange
        var services = new ServiceCollection();
        _ = services.AddPortia().AddRequestHandler<ConditionalToolHandler>().AddMcpTool<ConditionalTool>();
        using var provider = services.BuildServiceProvider();
        var json = provider.GetRequiredKeyedService<JsonSerializerOptions>(PortiaServiceKeys.Json);

        // Act
        var tool = Assert.Single(provider.GetServices<McpServerTool>()).ProtocolTool;
        using var actual = JsonDocument.Parse("{\"result\":" +
                                              JsonSerializer.Serialize(new ConditionalReply(0),
                                                  json.GetTypeInfo<ConditionalReply>()) + "}");

        // Assert
        Assert.False(actual.RootElement.GetProperty("result").TryGetProperty("count", out _));
        var schema = JsonSchema.Build(tool.OutputSchema!.Value,
            new BuildOptions { Dialect = Dialect.Draft202012, SchemaRegistry = new() });
        Assert.True(schema.Evaluate(actual.RootElement).IsValid);
    }

    [Fact]
    public void ShouldPreserveReferenceDataGivenSharedOutputExample()
    {
        // Arrange
        var services = new ServiceCollection();
        _ = services.AddPortia().AddExample("reference", new ReferencePayload("#/data"), use: PortiaContractUse.Output)
            .AddRequestHandler<ReferenceToolHandler>().AddMcpTool<ReferenceTool>();
        using var provider = services.BuildServiceProvider();

        // Act
        var tool = Assert.Single(provider.GetServices<McpServerTool>()).ProtocolTool;

        // Assert
        var example =
            tool.OutputSchema!.Value.GetProperty("properties").GetProperty("result").GetProperty("examples")[0];
        Assert.Equal("#/data", example.GetProperty("$ref").GetString());
    }

    [Fact]
    public void ShouldSerializeDirectionalExamplesGivenWriteOnlyMember()
    {
        // Arrange
        var services = new ServiceCollection();
        var value = new DirectionalTool("secret", "visible");
        _ = services.AddPortia().AddExample("direction", value).AddRequestHandler<DirectionalToolHandler>()
            .AddMcpTool<DirectionalTool>();
        using var provider = services.BuildServiceProvider();

        // Act
        var tool = Assert.Single(provider.GetServices<McpServerTool>()).ProtocolTool;

        // Assert
        var input = tool.InputSchema.GetProperty("examples")[0];
        var output = tool.OutputSchema!.Value.GetProperty("properties").GetProperty("result")
            .GetProperty("examples")[0];
        Assert.Equal("secret", input.GetProperty("secret").GetString());
        Assert.False(output.TryGetProperty("secret", out _));
        Assert.Equal("visible", output.GetProperty("public_value").GetString());
    }

    [Discriminator("contract.nullable-number")]
    public sealed record NullableNumberTool : IRequest<NullableNumberReply>, ICallable;

    public sealed record NullableNumberReply(int? Value);

    public sealed class NullableNumberToolHandler : IRequestHandler<NullableNumberTool, NullableNumberReply>
    {
        public ValueTask<Result<NullableNumberReply>> HandleAsync(
            IRequestContext<NullableNumberTool> context,
            CancellationToken ct
        ) => ValueTask.FromResult(Result<NullableNumberReply>.Success(new(5)));
    }

    [Discriminator("contract.dictionary")]
    public sealed record DictionaryTool : IRequest<Dictionary<string, int?>>, ICallable;

    public sealed class DictionaryToolHandler : IRequestHandler<DictionaryTool, Dictionary<string, int?>>
    {
        public ValueTask<Result<Dictionary<string, int?>>> HandleAsync(
            IRequestContext<DictionaryTool> context,
            CancellationToken ct
        ) =>
            ValueTask.FromResult(Result<Dictionary<string, int?>>.Success(new() { ["count"] = 5 }));
    }

    [Discriminator("contract.unsigned-number")]
    public sealed record UnsignedNumberTool(ulong Value) : IRequest, ICallable;

    public sealed class UnsignedNumberToolHandler : IRequestHandler<UnsignedNumberTool>
    {
        public ValueTask<Result> HandleAsync(IRequestContext<UnsignedNumberTool> context, CancellationToken ct) =>
            ValueTask.FromResult(Result.Success);
    }

    [Discriminator("contract.wide-integer")]
    public sealed record WideIntegerTool(Int128 First, UInt128 Second) : IRequest, ICallable;

    public sealed class WideIntegerToolHandler : IRequestHandler<WideIntegerTool>
    {
        public ValueTask<Result> HandleAsync(IRequestContext<WideIntegerTool> context, CancellationToken ct) =>
            ValueTask.FromResult(Result.Success);
    }

    [Discriminator("contract.decimal-read")]
    public sealed record DecimalReadTool(
        [property: JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)] decimal Value) : IRequest, ICallable;

    public sealed class DecimalReadToolHandler : IRequestHandler<DecimalReadTool>
    {
        public ValueTask<Result> HandleAsync(IRequestContext<DecimalReadTool> context, CancellationToken ct) =>
            ValueTask.FromResult(Result.Success);
    }

    [Discriminator("contract.decimal-range")]
    public sealed record DecimalRangeTool(
        [property: DecimalStringRange("0", MinimumIsExclusive = true)] DecimalString Floor,
        [property: DecimalStringRange(maximum: "1.0000000000000000000000000001")] DecimalString? Cap
    ) : IRequest, ICallable;

    public sealed class DecimalRangeToolHandler : IRequestHandler<DecimalRangeTool>
    {
        public ValueTask<Result> HandleAsync(IRequestContext<DecimalRangeTool> context, CancellationToken ct) =>
            ValueTask.FromResult(Result.Success);
    }

    [Discriminator("contract.float-read")]
    public sealed record FloatReadTool(
        [property: JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)] double Value) : IRequest, ICallable;

    public sealed class FloatReadToolHandler : IRequestHandler<FloatReadTool>
    {
        public ValueTask<Result> HandleAsync(IRequestContext<FloatReadTool> context, CancellationToken ct) =>
            ValueTask.FromResult(Result.Success);
    }

    [Discriminator("contract.float-write")]
    public sealed record FloatWriteTool : IRequest<FloatWriteReply>, ICallable;

    public sealed record FloatWriteReply([property: JsonNumberHandling(JsonNumberHandling.WriteAsString)] double Value);

    public sealed class FloatWriteToolHandler : IRequestHandler<FloatWriteTool, FloatWriteReply>
    {
        public ValueTask<Result<FloatWriteReply>> HandleAsync(IRequestContext<FloatWriteTool> context, CancellationToken ct) =>
            ValueTask.FromResult(Result<FloatWriteReply>.Success(new(1.5)));
    }

    [Discriminator("contract.float")]
    public sealed record FloatTool : IRequest<FloatReply>, ICallable;

    public sealed record FloatReply(
        [property: JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowNamedFloatingPointLiterals)]
        double? Value);

    public sealed class FloatToolHandler : IRequestHandler<FloatTool, FloatReply>
    {
        public ValueTask<Result<FloatReply>> HandleAsync(IRequestContext<FloatTool> context, CancellationToken ct) =>
            ValueTask.FromResult(Result<FloatReply>.Success(new(1.5)));
    }

    [Discriminator("contract.options")]
    public sealed record OptionsSensitiveTool : IRequest<OptionsSensitiveReply>, ICallable;

    [JsonConverter(typeof(OptionsSensitiveReplyConverter))]
    public sealed record OptionsSensitiveReply;

    public sealed class OptionsSensitiveReplyConverter : JsonConverter<OptionsSensitiveReply>
    {
        public override OptionsSensitiveReply Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => new();

        public override void Write(Utf8JsonWriter writer, OptionsSensitiveReply value, JsonSerializerOptions options) =>
            writer.WriteStringValue(options.NumberHandling.HasFlag(JsonNumberHandling.AllowReadingFromString)
                ? "configured" : "changed");
    }

    public sealed class OptionsSensitiveToolHandler : IRequestHandler<OptionsSensitiveTool, OptionsSensitiveReply>
    {
        public ValueTask<Result<OptionsSensitiveReply>> HandleAsync(IRequestContext<OptionsSensitiveTool> context, CancellationToken ct) =>
            ValueTask.FromResult(Result<OptionsSensitiveReply>.Success(new()));
    }

    [Discriminator("contract.numbers")]
    public sealed record NumberTool(int Value) : IRequest<NumberReply>, ICallable;

    public sealed record NumberReply(int Value,
        [property: JsonNumberHandling(JsonNumberHandling.WriteAsString)] int Quoted);

    public sealed class NumberToolHandler : IRequestHandler<NumberTool, NumberReply>
    {
        public ValueTask<Result<NumberReply>> HandleAsync(IRequestContext<NumberTool> context, CancellationToken ct) =>
            ValueTask.FromResult(Result<NumberReply>.Success(new(context.Request.Value, 2)));
    }

    [Discriminator("contract.reference")]
    public sealed record ReferenceTool : IRequest<ReferencePayload>, ICallable;

    public sealed record ReferencePayload([property: JsonPropertyName("$ref")] string Reference);

    public sealed class ReferenceToolHandler : IRequestHandler<ReferenceTool, ReferencePayload>
    {
        public ValueTask<Result<ReferencePayload>> HandleAsync(
            IRequestContext<ReferenceTool> context,
            CancellationToken ct
        ) =>
            ValueTask.FromResult(Result<ReferencePayload>.Success(new("#/data")));
    }

    [Discriminator("contract.direction")]
    public sealed record DirectionalTool(
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWriting)]
        string Secret,
        string PublicValue) : IRequest<DirectionalTool>, ICallable;

    public sealed class DirectionalToolHandler : IRequestHandler<DirectionalTool, DirectionalTool>
    {
        public ValueTask<Result<DirectionalTool>> HandleAsync(
            IRequestContext<DirectionalTool> context,
            CancellationToken ct
        ) =>
            ValueTask.FromResult(Result<DirectionalTool>.Success(context.Request));
    }

    [Discriminator("contract.populated")]
    public sealed record PopulatedTool(PopulatedPayload Payload) : IRequest<PopulatedPayload>, ICallable;

    public sealed class PopulatedPayload
    {
        [JsonObjectCreationHandling(JsonObjectCreationHandling.Populate)]
        public ICollection<int> Values { get; } = [];
    }

    public sealed class PopulatedToolHandler : IRequestHandler<PopulatedTool, PopulatedPayload>
    {
        public ValueTask<Result<PopulatedPayload>> HandleAsync(
            IRequestContext<PopulatedTool> context,
            CancellationToken ct
        ) =>
            ValueTask.FromResult(Result<PopulatedPayload>.Success(context.Request.Payload));
    }

    [Discriminator("contract.conditional")]
    public sealed record ConditionalTool : IRequest<ConditionalReply>, ICallable;

    public sealed record ConditionalReply(
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        int Count);

    public sealed class ConditionalToolHandler : IRequestHandler<ConditionalTool, ConditionalReply>
    {
        public ValueTask<Result<ConditionalReply>> HandleAsync(
            IRequestContext<ConditionalTool> context,
            CancellationToken ct
        ) =>
            ValueTask.FromResult(Result<ConditionalReply>.Success(new(0)));
    }

    [Discriminator("contract.opaque")]
    public sealed record OpaqueTool : IRequest<OpaquePayload>, ICallable;

    [DisplayName("Opaque payload"), JsonConverter(typeof(OpaquePayloadConverter))]
    public sealed record OpaquePayload(string Value);

    public sealed class OpaquePayloadConverter : JsonConverter<OpaquePayload>
    {
        public override OpaquePayload
            Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            new(reader.GetString()!);

        public override void Write(Utf8JsonWriter writer, OpaquePayload value, JsonSerializerOptions options) =>
            writer.WriteStringValue(value.Value);
    }

    public sealed class OpaqueToolHandler : IRequestHandler<OpaqueTool, OpaquePayload>
    {
        public ValueTask<Result<OpaquePayload>>
            HandleAsync(IRequestContext<OpaqueTool> context, CancellationToken ct) =>
            ValueTask.FromResult(Result<OpaquePayload>.Success(new("value")));
    }

    [DisplayName("Friendly tool title")]
    [Description("Attributed tool.")]
    [Discriminator("attributes.describe")]
    public sealed record AnnotatedTool(
        [property: Description("Attributed user name.")]
        string UserName,
        [property: System.ComponentModel.DataAnnotations.Display(Description = "Optional details.")]
        AnnotatedPayload? Details = null) : IRequest<AnnotatedPayload>, ICallable;

    [Description("Attributed payload.")]
    public sealed record AnnotatedPayload(
        [property: Description("Attributed value."), JsonPropertyName("wire-value")]
        string Value);

    public sealed class AnnotatedToolHandler : IRequestHandler<AnnotatedTool, AnnotatedPayload>
    {
        public ValueTask<Result<AnnotatedPayload>> HandleAsync(
            IRequestContext<AnnotatedTool> context,
            CancellationToken ct
        ) =>
            ValueTask.FromResult(Result<AnnotatedPayload>.Success(new AnnotatedPayload(context.Request.UserName)));
    }
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(McpAttributeDescriptionTests.ReferenceTool))]
[JsonSerializable(typeof(McpAttributeDescriptionTests.ReferencePayload))]
[JsonSerializable(typeof(McpAttributeDescriptionTests.DirectionalTool))]
[JsonSerializable(typeof(McpAttributeDescriptionTests.PopulatedTool))]
[JsonSerializable(typeof(McpAttributeDescriptionTests.PopulatedPayload))]
[JsonSerializable(typeof(McpAttributeDescriptionTests.ConditionalTool))]
[JsonSerializable(typeof(McpAttributeDescriptionTests.ConditionalReply))]
[JsonSerializable(typeof(McpAttributeDescriptionTests.OpaqueTool))]
[JsonSerializable(typeof(McpAttributeDescriptionTests.OpaquePayload))]
[JsonSerializable(typeof(McpAttributeDescriptionTests.AnnotatedTool))]
[JsonSerializable(typeof(McpAttributeDescriptionTests.AnnotatedPayload))]
sealed partial class McpAttributeJsonContext : JsonSerializerContext;
