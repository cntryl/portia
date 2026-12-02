using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Cntryl.Portia.Generated;

namespace Cntryl.Portia;

/// <summary>Generated metadata produces exactly what reflection-based System.Text.Json produces with the same options.</summary>
public sealed class GeneratedJsonMetadataTests
{
    static readonly MetadataOrder Order = new(
        Guid.Parse("8d1f3c2a-0000-4000-8000-000000000001"), "Desk", new MetadataMoney(12.5m), MetadataStatus.Closed,
        Rev: 3, Lines: [new MetadataLine("A-1", 2)], Discount: new DecimalString(0.25m))
    { Extra = "x" };

    /// <summary>The option profiles every parity test runs under.</summary>
    public static TheoryData<string> Profiles => ["default", "web", "cents"];

    /// <summary>Every option profile serializes byte for byte like reflection.</summary>
    [Theory]
    [MemberData(nameof(Profiles))]
    public void ShouldSerializeLikeReflectionGivenOptionProfile(string profile)
    {
        // Arrange
        GeneratedJsonMetadataModel.Ensure();
        var options = Options(profile);
        var expected = JsonSerializer.Serialize(Order, Reflection(options));

        // Act
        var actual = JsonSerializer.Serialize(Order, PortiaJson.Info<MetadataOrder>(options));

        // Assert
        Assert.Equal(expected, actual);
    }

    /// <summary>Constructor values, defaults and init-only members outside the constructor all round-trip.</summary>
    [Theory]
    [MemberData(nameof(Profiles))]
    public void ShouldRoundTripLikeReflectionGivenOptionProfile(string profile)
    {
        // Arrange
        GeneratedJsonMetadataModel.Ensure();
        var options = Options(profile);
        var json = JsonSerializer.Serialize(Order, Reflection(options));
        var expected = JsonSerializer.Deserialize(json, Reflection(options).GetTypeInfo<MetadataOrder>())!;

        // Act
        var actual = JsonSerializer.Deserialize(json, PortiaJson.Info<MetadataOrder>(options))!;

        // Assert
        Assert.Equal(expected with { Lines = null }, actual with { Lines = null });
        Assert.Equal(expected.Lines!, actual.Lines!);
        Assert.Equal("x", actual.Extra);
    }

    /// <summary>Validation failures carry the same exception and message as reflection.</summary>
    [Theory]
    [InlineData("default", "{\"Name\":\"Desk\",\"Total\":\"1.00\",\"Status\":\"Open\"}")]
    [InlineData("web", "{\"id\":\"8d1f3c2a-0000-4000-8000-000000000001\",\"name\":null,\"total\":\"1.00\",\"status\":\"Open\"}")]
    [InlineData("web", "{\"id\":\"8d1f3c2a-0000-4000-8000-000000000001\",\"total\":\"1.00\",\"status\":\"Open\"}")]
    [InlineData("web", "{\"id\":\"8d1f3c2a-0000-4000-8000-000000000001\",\"name\":\"Desk\",\"total\":\"1.00\",\"status\":\"Missing\"}")]
    public void ShouldRejectLikeReflectionGivenInvalidOrder(string profile, string json)
    {
        // Arrange
        GeneratedJsonMetadataModel.Ensure();
        var options = Options(profile);
        var expected = Record.Exception(() => JsonSerializer.Deserialize(json, Reflection(options).GetTypeInfo<MetadataOrder>()));

        // Act
        var actual = Record.Exception(() => JsonSerializer.Deserialize(json, PortiaJson.Info<MetadataOrder>(options)));

        // Assert
        Assert.NotNull(expected);
        Assert.Equal(expected.GetType(), actual?.GetType());
        Assert.Equal(expected.Message, actual!.Message);
    }

    /// <summary>A type marked to disallow unmapped members rejects them like reflection.</summary>
    [Fact]
    public void ShouldRejectUnmappedMemberLikeReflectionGivenStrictType()
    {
        // Arrange
        GeneratedJsonMetadataModel.Ensure();
        const string json = "{\"A\":1,\"B\":2}";
        var expected = Record.Exception(() => JsonSerializer.Deserialize(json, Reflection(null).GetTypeInfo<MetadataStrict>()));

        // Act
        var actual = Record.Exception(() => JsonSerializer.Deserialize(json, PortiaJson.Info<MetadataStrict>(null)));

        // Assert
        Assert.NotNull(expected);
        Assert.Equal(expected.Message, actual?.Message);
    }

    /// <summary>A class with a parameterless constructor, settable members, a plain enum and a list round-trips.</summary>
    [Fact]
    public void ShouldRoundTripLikeReflectionGivenSettableClass()
    {
        // Arrange
        GeneratedJsonMetadataModel.Ensure();
        var settings = new MetadataSettings { Name = "n", Priority = MetadataPriority.High, Tags = ["a", "b"], At = DateTimeOffset.UnixEpoch };
        var expected = JsonSerializer.Serialize(settings, Reflection(null));

        // Act
        var json = JsonSerializer.Serialize(settings, PortiaJson.Info<MetadataSettings>(null));
        var back = JsonSerializer.Deserialize(json, PortiaJson.Info<MetadataSettings>(null))!;

        // Assert
        Assert.Equal(expected, json);
        Assert.Equal(["a", "b"], back.Tags!);
        Assert.Equal(MetadataPriority.High, back.Priority);
        Assert.Equal(DateTimeOffset.UnixEpoch, back.At);
    }

    /// <summary>Like System.Text.Json, first use locks the options; the metadata is cached on them.</summary>
    [Fact]
    public void ShouldLockOptionsAndReuseMetadataGivenSameOptions()
    {
        // Arrange
        GeneratedJsonMetadataModel.Ensure();
        var options = Options("web");

        // Act
        var first = PortiaJson.Info<MetadataOrder>(options);
        var second = PortiaJson.Info<MetadataOrder>(options);

        // Assert
        Assert.Same(first, second);
        Assert.True(options.IsReadOnly);
        Assert.Contains(PortiaJson.Resolver, options.TypeInfoResolverChain);
    }

    /// <summary>Options a context owns are never modified; generated metadata is added to a copy.</summary>
    [Fact]
    public void ShouldResolveThroughCopyGivenOptionsOwnedByContext()
    {
        // Arrange
        GeneratedJsonMetadataModel.Ensure();
        var context = new MetadataLineJsonContext(new JsonSerializerOptions());
        var owned = context.Options;

        // Act
        var json = JsonSerializer.Serialize(Order, PortiaJson.Info<MetadataOrder>(owned));

        // Assert
        Assert.Contains("\"Name\":\"Desk\"", json, StringComparison.Ordinal);
        Assert.Same(context, owned.TypeInfoResolver);
    }

    /// <summary>
    /// Like System.Text.Json, a resolver the caller chose is never replaced: the caller's options keep it, and generated
    /// metadata is served from a composed copy.
    /// </summary>
    [Fact]
    public void ShouldKeepCallerResolverGivenOptionsWithExplicitResolver()
    {
        // Arrange
        GeneratedJsonMetadataModel.Ensure();
        var resolver = new DefaultJsonTypeInfoResolver();
        var options = new JsonSerializerOptions { TypeInfoResolver = resolver };

        // Act
        var json = JsonSerializer.Serialize(Order, PortiaJson.Info<MetadataOrder>(options));

        // Assert
        Assert.Same(resolver, options.TypeInfoResolver);
        Assert.True(options.IsReadOnly);
        Assert.Equal(JsonSerializer.Serialize(Order, Reflection(null)), json);
    }

    static JsonSerializerOptions Options(string profile) => profile switch
    {
        "default" => new JsonSerializerOptions(),
        "web" => new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            RespectNullableAnnotations = true,
            RespectRequiredConstructorParameters = true
        },
        "cents" => new JsonSerializerOptions { Converters = { new MetadataCentsConverter() } },
        _ => throw new ArgumentOutOfRangeException(nameof(profile))
    };

    static JsonSerializerOptions Reflection(JsonSerializerOptions? options) =>
        new(options ?? new JsonSerializerOptions()) { TypeInfoResolver = new DefaultJsonTypeInfoResolver() };
}
