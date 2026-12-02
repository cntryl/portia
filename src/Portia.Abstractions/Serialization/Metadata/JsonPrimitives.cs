using System.Collections.Frozen;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Cntryl.Portia.Generated;

/// <summary>Metadata for every type System.Text.Json serializes natively, their nullable forms and Portia's own values.</summary>
static class JsonPrimitives
{
    static readonly FrozenDictionary<Type, Func<JsonSerializerOptions, JsonTypeInfo>> Known = new Dictionary<Type, Func<JsonSerializerOptions, JsonTypeInfo>>
    {
        [typeof(object)] = static o => Value(o, JsonMetadataServices.ObjectConverter),
        [typeof(string)] = static o => Value(o, JsonMetadataServices.StringConverter),
        [typeof(byte[])] = static o => Value(o, JsonMetadataServices.ByteArrayConverter),
        [typeof(Uri)] = static o => Value(o, JsonMetadataServices.UriConverter),
        [typeof(Version)] = static o => Value(o, JsonMetadataServices.VersionConverter),
        [typeof(JsonElement)] = static o => Value(o, JsonMetadataServices.JsonElementConverter),
        [typeof(JsonElement?)] = static o => Json.Nullable<JsonElement>(o),
        [typeof(JsonDocument)] = static o => Value(o, JsonMetadataServices.JsonDocumentConverter),
        [typeof(JsonNode)] = static o => Value(o, JsonMetadataServices.JsonNodeConverter),
        [typeof(JsonObject)] = static o => Value(o, JsonMetadataServices.JsonObjectConverter),
        [typeof(JsonArray)] = static o => Value(o, JsonMetadataServices.JsonArrayConverter),
        [typeof(JsonValue)] = static o => Value(o, JsonMetadataServices.JsonValueConverter),
        [typeof(Memory<byte>)] = static o => Value(o, JsonMetadataServices.MemoryByteConverter),
        [typeof(ReadOnlyMemory<byte>)] = static o => Value(o, JsonMetadataServices.ReadOnlyMemoryByteConverter),
        [typeof(bool)] = static o => Value(o, JsonMetadataServices.BooleanConverter),
        [typeof(bool?)] = static o => Json.Nullable<bool>(o),
        [typeof(byte)] = static o => Value(o, JsonMetadataServices.ByteConverter),
        [typeof(byte?)] = static o => Json.Nullable<byte>(o),
        [typeof(sbyte)] = static o => Value(o, JsonMetadataServices.SByteConverter),
        [typeof(sbyte?)] = static o => Json.Nullable<sbyte>(o),
        [typeof(char)] = static o => Value(o, JsonMetadataServices.CharConverter),
        [typeof(char?)] = static o => Json.Nullable<char>(o),
        [typeof(short)] = static o => Value(o, JsonMetadataServices.Int16Converter),
        [typeof(short?)] = static o => Json.Nullable<short>(o),
        [typeof(ushort)] = static o => Value(o, JsonMetadataServices.UInt16Converter),
        [typeof(ushort?)] = static o => Json.Nullable<ushort>(o),
        [typeof(int)] = static o => Value(o, JsonMetadataServices.Int32Converter),
        [typeof(int?)] = static o => Json.Nullable<int>(o),
        [typeof(uint)] = static o => Value(o, JsonMetadataServices.UInt32Converter),
        [typeof(uint?)] = static o => Json.Nullable<uint>(o),
        [typeof(long)] = static o => Value(o, JsonMetadataServices.Int64Converter),
        [typeof(long?)] = static o => Json.Nullable<long>(o),
        [typeof(ulong)] = static o => Value(o, JsonMetadataServices.UInt64Converter),
        [typeof(ulong?)] = static o => Json.Nullable<ulong>(o),
        [typeof(Int128)] = static o => Value(o, JsonMetadataServices.Int128Converter),
        [typeof(Int128?)] = static o => Json.Nullable<Int128>(o),
        [typeof(UInt128)] = static o => Value(o, JsonMetadataServices.UInt128Converter),
        [typeof(UInt128?)] = static o => Json.Nullable<UInt128>(o),
        [typeof(Half)] = static o => Value(o, JsonMetadataServices.HalfConverter),
        [typeof(Half?)] = static o => Json.Nullable<Half>(o),
        [typeof(float)] = static o => Value(o, JsonMetadataServices.SingleConverter),
        [typeof(float?)] = static o => Json.Nullable<float>(o),
        [typeof(double)] = static o => Value(o, JsonMetadataServices.DoubleConverter),
        [typeof(double?)] = static o => Json.Nullable<double>(o),
        [typeof(decimal)] = static o => Value(o, JsonMetadataServices.DecimalConverter),
        [typeof(decimal?)] = static o => Json.Nullable<decimal>(o),
        [typeof(Guid)] = static o => Value(o, JsonMetadataServices.GuidConverter),
        [typeof(Guid?)] = static o => Json.Nullable<Guid>(o),
        [typeof(DateTime)] = static o => Value(o, JsonMetadataServices.DateTimeConverter),
        [typeof(DateTime?)] = static o => Json.Nullable<DateTime>(o),
        [typeof(DateTimeOffset)] = static o => Value(o, JsonMetadataServices.DateTimeOffsetConverter),
        [typeof(DateTimeOffset?)] = static o => Json.Nullable<DateTimeOffset>(o),
        [typeof(DateOnly)] = static o => Value(o, JsonMetadataServices.DateOnlyConverter),
        [typeof(DateOnly?)] = static o => Json.Nullable<DateOnly>(o),
        [typeof(TimeOnly)] = static o => Value(o, JsonMetadataServices.TimeOnlyConverter),
        [typeof(TimeOnly?)] = static o => Json.Nullable<TimeOnly>(o),
        [typeof(TimeSpan)] = static o => Value(o, JsonMetadataServices.TimeSpanConverter),
        [typeof(TimeSpan?)] = static o => Json.Nullable<TimeSpan>(o),
        [typeof(DecimalString)] = static o => Json.Converted<DecimalString>(o, static () => new DecimalStringJsonConverter()),
        [typeof(DecimalString?)] = static o => Json.Nullable<DecimalString>(o),
        [typeof(Uuid)] = static o => Json.Converted<Uuid>(o, static () => new UuidJsonConverter()),
        [typeof(Uuid?)] = static o => Json.Nullable<Uuid>(o),
        [typeof(string[])] = static o => Json.Array<string>(o),
        [typeof(Guid[])] = static o => Json.Array<Guid>(o),
        [typeof(int[])] = static o => Json.Array<int>(o),
        [typeof(long[])] = static o => Json.Array<long>(o)
    }.ToFrozenDictionary();

    public static JsonTypeInfo? Get(Type type, JsonSerializerOptions options) =>
        Known.TryGetValue(type, out var factory) ? factory(options) : null;

    static JsonTypeInfo<T> Value<T>(JsonSerializerOptions options, JsonConverter<T> converter) =>
        Json.Custom<T>(options) ?? JsonMetadataServices.CreateValueInfo<T>(options, converter);
}
