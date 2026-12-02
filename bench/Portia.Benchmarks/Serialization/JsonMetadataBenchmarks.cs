using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using BenchmarkDotNet.Attributes;
using Cntryl.Portia.Generated;
using Microsoft.Extensions.DependencyInjection;

namespace Cntryl.Portia;

/// <summary>A representative contract line.</summary>
public sealed record BenchLine(string Sku, int Quantity, DecimalString Price);

/// <summary>A representative contract: identifiers, text, a decimal string, a date, an optional value and a list.</summary>
public sealed record BenchOrder(
    Guid OrderId,
    string Customer,
    DecimalString Total,
    DateTimeOffset PlacedAt,
    BenchLine[] Lines,
    Guid? CouponId = null,
    string? Note = null,
    long? ExpectedRevision = null);

/// <summary>System.Text.Json's generator with its fast-path serializer.</summary>
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(BenchOrder))]
sealed partial class BenchFastJsonContext : JsonSerializerContext;

/// <summary>System.Text.Json's generator in metadata-only mode.</summary>
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
    GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(BenchOrder))]
sealed partial class BenchMetadataJsonContext : JsonSerializerContext;

/// <summary>
///     Compares Portia-generated JSON metadata with System.Text.Json's generated contexts (default and metadata-only)
///     and with reflection, for serialization into a reused writer and deserialization from UTF-8.
/// </summary>
[MemoryDiagnoser]
public class JsonMetadataBenchmarks : IDisposable
{
    readonly ArrayBufferWriter<byte> _buffer = new(4096);
    Utf8JsonWriter _writer = null!;
    BenchOrder _order = null!;
    byte[] _json = null!;
    JsonTypeInfo<BenchOrder> _fast = null!;
    JsonTypeInfo<BenchOrder> _metadata = null!;
    JsonTypeInfo<BenchOrder> _portia = null!;
    JsonTypeInfo<BenchOrder> _reflection = null!;
    JsonTypeInfo<BenchOrder> _portiaContract = null!;
    JsonTypeInfo<BenchOrder> _portiaDefault = null!;
    ServiceProvider _services = null!;

    /// <summary>Builds the contract, the four metadata sources and the input document.</summary>
    [GlobalSetup]
    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "The reflection baseline is measured on purpose.")]
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "The reflection baseline is measured on purpose.")]
    public void Setup()
    {
        _writer = new Utf8JsonWriter(_buffer);
        _order = new BenchOrder(Guid.NewGuid(), "Ada Lovelace", new DecimalString(1234.56m), DateTimeOffset.UnixEpoch,
            [new BenchLine("A-1", 2, new DecimalString(10.5m)), new BenchLine("B-22", 1, new DecimalString(99.99m))],
            Note: "leave at the door", ExpectedRevision: 7);
        _fast = BenchFastJsonContext.Default.BenchOrder;
        _metadata = BenchMetadataJsonContext.Default.BenchOrder;
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web) { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
        _portia = PortiaJson.Options(options).GetTypeInfo<BenchOrder>();
        _reflection = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            TypeInfoResolver = new DefaultJsonTypeInfoResolver()
        }.GetTypeInfo<BenchOrder>();
        _json = JsonSerializer.SerializeToUtf8Bytes(_order, _fast);
        var services = new ServiceCollection();
        _ = services.AddPortia();
        _services = services.BuildServiceProvider();
        _portiaContract = _services.GetRequiredKeyedService<JsonSerializerOptions>(PortiaServiceKeys.Json).GetTypeInfo<BenchOrder>();
        _portiaDefault = PortiaJsonMetadata.For<BenchOrder>();
    }

    /// <summary>Releases the writer.</summary>
    [GlobalCleanup]
    public void Dispose()
    {
        _writer?.Dispose();
        _services?.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <summary>System.Text.Json's fast path.</summary>
    [Benchmark(Baseline = true)]
    [BenchmarkCategory("Serialize")]
    public int SerializeFastPath() => Write(_fast);

    /// <summary>System.Text.Json's metadata-only context.</summary>
    [Benchmark]
    [BenchmarkCategory("Serialize")]
    public int SerializeMetadataContext() => Write(_metadata);

    /// <summary>Portia-generated metadata.</summary>
    [Benchmark]
    [BenchmarkCategory("Serialize")]
    public int SerializePortia() => Write(_portia);

    /// <summary>Portia's contract options (its context, Web defaults and snake_case): generated fast-path writers.</summary>
    [Benchmark]
    [BenchmarkCategory("Serialize")]
    public int SerializePortiaContract() => Write(_portiaContract);

    /// <summary>System.Text.Json's defaults through Portia's default context: generated fast-path writers.</summary>
    [Benchmark]
    [BenchmarkCategory("Serialize")]
    public int SerializePortiaDefault() => Write(_portiaDefault);

    /// <summary>Portia's contract options.</summary>
    [Benchmark]
    [BenchmarkCategory("Deserialize")]
    public BenchOrder? DeserializePortiaContract() => JsonSerializer.Deserialize(_json, _portiaContract);

    /// <summary>Reflection.</summary>
    [Benchmark]
    [BenchmarkCategory("Serialize")]
    public int SerializeReflection() => Write(_reflection);

    /// <summary>System.Text.Json's generated context.</summary>
    [Benchmark]
    [BenchmarkCategory("Deserialize")]
    public BenchOrder? DeserializeFastContext() => JsonSerializer.Deserialize(_json, _fast);

    /// <summary>System.Text.Json's metadata-only context.</summary>
    [Benchmark]
    [BenchmarkCategory("Deserialize")]
    public BenchOrder? DeserializeMetadataContext() => JsonSerializer.Deserialize(_json, _metadata);

    /// <summary>Portia-generated metadata.</summary>
    [Benchmark]
    [BenchmarkCategory("Deserialize")]
    public BenchOrder? DeserializePortia() => JsonSerializer.Deserialize(_json, _portia);

    /// <summary>Reflection.</summary>
    [Benchmark]
    [BenchmarkCategory("Deserialize")]
    public BenchOrder? DeserializeReflection() => JsonSerializer.Deserialize(_json, _reflection);

    int Write(JsonTypeInfo<BenchOrder> info)
    {
        _buffer.ResetWrittenCount();
        _writer.Reset();
        JsonSerializer.Serialize(_writer, _order, info);
        _writer.Flush();
        return _buffer.WrittenCount;
    }
}
