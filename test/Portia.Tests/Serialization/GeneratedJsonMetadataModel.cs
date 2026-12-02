using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Cntryl.Portia.Generated;

namespace Cntryl.Portia;

[JsonConverter(typeof(MetadataMoneyConverter))]
readonly record struct MetadataMoney(decimal Amount);

sealed class MetadataMoneyConverter : JsonConverter<MetadataMoney>
{
    public override MetadataMoney Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        new(decimal.Parse(reader.GetString()!, CultureInfo.InvariantCulture));

    public override void Write(Utf8JsonWriter writer, MetadataMoney value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.Amount.ToString("0.00", CultureInfo.InvariantCulture));
}

/// <summary>An options-level converter that overrides the type's own converter.</summary>
sealed class MetadataCentsConverter : JsonConverter<MetadataMoney>
{
    public override MetadataMoney Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        new(reader.GetInt64() / 100m);

    public override void Write(Utf8JsonWriter writer, MetadataMoney value, JsonSerializerOptions options) =>
        writer.WriteNumberValue((long)(value.Amount * 100));
}

[JsonConverter(typeof(JsonStringEnumConverter<MetadataStatus>))]
enum MetadataStatus
{
    Open,
    Closed
}

enum MetadataPriority
{
    Low,
    High
}

sealed record MetadataLine(string Sku, int Quantity);

/// <summary>An application-owned context, which binds its own options.</summary>
[JsonSerializable(typeof(MetadataLine))]
sealed partial class MetadataLineJsonContext : JsonSerializerContext;

sealed record MetadataOrder(
    [property: JsonRequired] Guid Id,
    string Name,
    MetadataMoney Total,
    MetadataStatus Status,
    string? Note = null,
    [property: JsonPropertyName("$rev")] long? Rev = null,
    MetadataLine[]? Lines = null,
    DecimalString? Discount = null,
    int Count = 7)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Extra { get; init; }

    [JsonIgnore]
    public int Computed => Count * 2;
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
sealed record MetadataStrict(int A);

sealed class MetadataSettings
{
    public string Name { get; set; } = "";

    public MetadataPriority Priority { get; set; }

    public List<string>? Tags { get; set; }

    public DateTimeOffset? At { get; set; }
}

/// <summary>The metadata the Portia generator emits for the model above, written out by hand.</summary>
static class GeneratedJsonMetadataModel
{
    static readonly bool Registered = Register();

    public static void Ensure() => Assert.True(Registered);

    static bool Register()
    {
        Json.Register(o => Json.Converted<MetadataMoney>(o, () => new MetadataMoneyConverter()));
        Json.Register(o => Json.Converted<MetadataStatus>(o, () => new JsonStringEnumConverter<MetadataStatus>()));
        Json.Register(o => Json.Enum<MetadataPriority>(o));
        Json.Register(o => Json.Shape(o, a => new MetadataLine((string)a[0], (int)a[1]), m => m
            .Add("Sku", x => x.Sku, JsonMember.Ctor | JsonMember.NotNull)
            .Add("Quantity", x => x.Quantity, JsonMember.Ctor)));
        Json.Register(o => Json.Array<MetadataLine>(o));
        Json.Register(o => Json.Shape(o,
            a => new MetadataOrder((Guid)a[0], (string)a[1], (MetadataMoney)a[2], (MetadataStatus)a[3], (string?)a[4], (long?)a[5],
                (MetadataLine[]?)a[6], (DecimalString?)a[7], (int)a[8]),
            m => m
                .Add("Id", x => x.Id, JsonMember.Ctor | JsonMember.Required)
                .Add("Name", x => x.Name, JsonMember.Ctor | JsonMember.NotNull)
                .Add("Total", x => x.Total, JsonMember.Ctor)
                .Add("Status", x => x.Status, JsonMember.Ctor)
                .Add("Note", x => x.Note, JsonMember.Ctor | JsonMember.Optional)
                .Add("Rev", x => x.Rev, JsonMember.Ctor | JsonMember.Optional, jsonName: "$rev")
                .Add("Lines", x => x.Lines, JsonMember.Ctor | JsonMember.Optional)
                .Add("Discount", x => x.Discount, JsonMember.Ctor | JsonMember.Optional)
                .Add("Count", x => x.Count, JsonMember.Ctor | JsonMember.Optional, defaultValue: 7)
                .Add("Extra", x => x.Extra, set: SetExtra, ignore: JsonIgnoreCondition.WhenWritingNull)));
        Json.Register(o => Json.Shape(o, a => new MetadataStrict((int)a[0]), m => m
            .Add("A", x => x.A, JsonMember.Ctor), configure: t => t.UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow));
        Json.Register(o => Json.Shape<MetadataSettings>(o, null, m => m
            .Add("Name", x => x.Name, JsonMember.NotNull, set: (x, v) => x.Name = v)
            .Add("Priority", x => x.Priority, set: (x, v) => x.Priority = v)
            .Add("Tags", x => x.Tags, set: (x, v) => x.Tags = v)
            .Add("At", x => x.At, set: (x, v) => x.At = v), () => new MetadataSettings()));
        Json.Register(o => Json.List<string>(o));
        return true;
    }

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_Extra")]
    static extern void SetExtra(MetadataOrder order, string? value);
}
