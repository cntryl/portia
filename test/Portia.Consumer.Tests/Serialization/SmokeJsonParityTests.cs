using System.Runtime.CompilerServices;
using System.Text.Json;
using App_A;
using Cntryl.Portia.Generated;
using PortiaSmoke.Contracts;

namespace Cntryl.Portia.Consumer;

/// <summary>Compares emitted Portia metadata to native System.Text.Json metadata for packed smoke contracts.</summary>
public sealed class SmokeJsonParityTests
{
    /// <summary>The external contract roots share the tested wire behavior under both metadata providers.</summary>
    [Theory]
    [InlineData(typeof(FirstPayload), """{"value":"example"}""")]
    [InlineData(typeof(global::App.SecondPayload), """{"value":25}""")]
    [InlineData(typeof(global::App.SecondPayload), """{}""")]
    [InlineData(typeof(SmokeExternalRequest), """{}""")]
    public void ShouldMatchNativeGeneratedMetadataGivenSmokeContract(Type contract, string json)
    {
        // Arrange
        RuntimeHelpers.RunModuleConstructor(contract.Module.ModuleHandle);
        var portia = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            TypeInfoResolver = PortiaJson.Resolver,
            RespectNullableAnnotations = true,
            RespectRequiredConstructorParameters = true
        };
        var native = new SmokeNativeJsonContext(new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            RespectNullableAnnotations = true,
            RespectRequiredConstructorParameters = true
        });

        // Act
        var portiaRoundTrip = RoundTrip(json, portia.GetTypeInfo(contract));
        var nativeRoundTrip = RoundTrip(json, native.GetTypeInfo(contract)!);

        // Assert
        Assert.Equal(nativeRoundTrip, portiaRoundTrip);
    }

    static string RoundTrip(string json, System.Text.Json.Serialization.Metadata.JsonTypeInfo info) =>
        JsonSerializer.Serialize(JsonSerializer.Deserialize(json, info), info);
}
