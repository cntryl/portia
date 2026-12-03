using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Schema;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Cntryl.Portia;

// Directional copies retain the application's converters and naming while projecting member access
// and schema number handling. The actual wire serializer options remain immutable.
static class PortiaJsonSchemaProjection
{
    static readonly ConditionalWeakTable<JsonSerializerOptions, Projections> Cache = [];

    internal static JsonSerializerOptions For(JsonSerializerOptions source, JsonSerializerOptions facts, bool input) =>
        Cache.GetValue(source, current => new Projections(current, facts)).Get(input);

    internal static JsonSerializerOptions ForExamples(JsonSerializerOptions source, JsonSerializerOptions facts, bool input) =>
        Cache.GetValue(source, current => new Projections(current, facts)).GetExample(input);

    sealed class Projections(JsonSerializerOptions source, JsonSerializerOptions facts)
    {
        readonly Lazy<JsonSerializerOptions> _input = new(() => Create(source, facts, true, true));
        readonly Lazy<JsonSerializerOptions> _output = new(() => Create(source, facts, false, true));
        readonly Lazy<JsonSerializerOptions> _outputExample = new(() => Create(source, facts, false, false));
        internal JsonSerializerOptions Get(bool input) => input ? _input.Value : _output.Value;
        internal JsonSerializerOptions GetExample(bool input) => input ? _input.Value : _outputExample.Value;
    }

    static JsonSerializerOptions Create(JsonSerializerOptions source, JsonSerializerOptions facts, bool input, bool schema)
    {
        var contract = input ? PortiaJsonRequestOptions.Strict(source) : source;
        var options = new JsonSerializerOptions(contract)
        {
            TypeInfoResolver = contract.TypeInfoResolver!.WithAddedModifier(info =>
            {
                if (schema && (info.NumberHandling is not null ||
                               info.Converter.GetType().Assembly == typeof(JsonSerializer).Assembly &&
                               (IsNumber(info.Type) || info.Kind is JsonTypeInfoKind.Enumerable or JsonTypeInfoKind.Dictionary)))
                {
                    info.NumberHandling = ProjectNumberHandling(info.NumberHandling ?? contract.NumberHandling, input);
                }

                if (info.Kind != JsonTypeInfoKind.Object)
                    return;

                for (var index = info.Properties.Count - 1; index >= 0; index--)
                {
                    var property = info.Properties[index];

                    if (schema && property.NumberHandling is { } propertyNumbers)
                        property.NumberHandling = ProjectNumberHandling(propertyNumbers, input);

                    var member = PortiaJsonDescriptions.PropertyMetadata(facts, property);
                    var handling = property.ObjectCreationHandling ?? info.PreferredPropertyObjectCreationHandling ??
                        source.PreferredObjectCreationHandling;
                    var permitted = input
                        ? member?.Input != false &&
                          (property.Set is not null || property.AssociatedParameter is not null ||
                           handling == JsonObjectCreationHandling.Populate)
                        : member?.Output != false && property.Get is not null;

                    if (!permitted)
                    {
                        info.Properties.RemoveAt(index);
                        continue;
                    }


                    if (input)
                    {
                        property.ShouldSerialize = null;
                        property.IsGetNullable = property.IsSetNullable;
                    }
                }
            })
        };
        options.MakeReadOnly();
        return options;
    }

    static JsonNumberHandling ProjectNumberHandling(JsonNumberHandling handling, bool input) =>
        handling & ~(input ? JsonNumberHandling.WriteAsString : JsonNumberHandling.AllowReadingFromString);

    // The serializer's exporter describes both reading and writing for WriteAsString, and its
    // numeric string pattern omits the floating-point constants supported by the serializer.
    internal static JsonNode DirectionalSchema(JsonSchemaExporterContext context, JsonNode schema, bool input)
    {
        var type = Nullable.GetUnderlyingType(context.TypeInfo.Type) ?? context.TypeInfo.Type;

        if (!IsNumber(type))
            return schema;

        if (context.PropertyInfo?.CustomConverter is not null ||
            context.TypeInfo.Converter.GetType().Assembly != typeof(JsonSerializer).Assembly)
        {
            return schema;
        }

        ProjectNumericUnion(schema, input, type);
        return schema;
    }

    static bool IsNumber(Type type)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;
        return !type.IsEnum && (Type.GetTypeCode(type) is TypeCode.Byte or TypeCode.SByte or TypeCode.Int16 or
            TypeCode.UInt16 or TypeCode.Int32 or TypeCode.UInt32 or TypeCode.Int64 or TypeCode.UInt64 or
            TypeCode.Single or TypeCode.Double or TypeCode.Decimal ||
            type == typeof(Half) || type == typeof(Int128) || type == typeof(UInt128));
    }

    static void ProjectNumericUnion(JsonNode schema, bool input, Type type)
    {
        if (schema is not JsonObject obj)
            return;

        if (obj["type"] is JsonArray types && types.Any(type => type?.GetValue<string>() == "string"))
        {
            var numeric = false;

            for (var index = types.Count - 1; index >= 0; index--)
            {
                if (types[index]?.GetValue<string>() is "integer" or "number")
                {
                    numeric = true;

                    if (!input)
                        types.RemoveAt(index);
                }
            }

            if (types.Count == 1)
                obj["type"] = types[0]!.DeepClone();

            if (numeric && obj["pattern"] is JsonValue pattern && pattern.TryGetValue<string>(out var expression))
            {
                var floatingPoint = type == typeof(float) || type == typeof(double) || type == typeof(Half);

                if (input)
                {
                    var real = floatingPoint || type == typeof(decimal);
                    var unsigned = type == typeof(byte) || type == typeof(ushort) || type == typeof(uint) ||
                                   type == typeof(ulong) || type == typeof(UInt128);
                    expression = real
                        ? @"^[+-]?(?:[0-9]+(?:\.[0-9]*)?|\.[0-9]+)(?:[eE][+-]?[0-9]+)?(?![\s\S])"
                        : type == typeof(UInt128) ? @"^[\x09-\x0D ]*(?:\+?[0-9]+|-0+)[\x09-\x0D ]*(?![\s\S])"
                        : type == typeof(Int128) ? @"^[\x09-\x0D ]*[+-]?[0-9]+[\x09-\x0D ]*(?![\s\S])"
                        : unsigned ? @"^[0-9]+(?![\s\S])" : @"^[+-]?[0-9]+(?![\s\S])";
                }
                else
                {
                    expression = expression.Replace("$", @"(?![\s\S])", StringComparison.Ordinal);
                }

                if (floatingPoint)
                    expression = $@"(?:{expression})|^(?:NaN|Infinity|-Infinity)(?![\s\S])";

                obj["pattern"] = expression;
            }
        }


        if (obj["anyOf"] is JsonArray branches)
        {
            foreach (var branch in branches)
            {
                if (branch is not null)
                    ProjectNumericUnion(branch, input, type);
            }
        }
    }
}
