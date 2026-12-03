using System.Globalization;
using System.Text;

namespace Cntryl.Portia.JsonCorpus;

/// <summary>How a corpus declares its JSON metadata.</summary>
enum CorpusMode
{
    /// <summary>
    /// The System.Text.Json baseline: one hand-written context per feature, rooting every contract and element array.
    /// Portia's generator still runs, so this measures both side by side.
    /// </summary>
    Contexts,

    /// <summary>No JSON contexts; Portia generates the metadata.</summary>
    Portia
}

/// <summary>
/// Writes a synthetic Shop contracts project shaped like a large application: mostly positional records,
/// required event members, nullable identifiers, a converter-factory collection, a decimal string value,
/// <c>$rev</c> property names and conditional ignores. Output is deterministic for a given size.
/// </summary>
static class CorpusWriter
{
    const int Features = 36;

    static readonly string[] Scalars =
    [
        "Guid", "Guid", "Guid", "Guid?", "Guid?", "Guid?", "Guid?", "string", "string", "string", "string?", "string?",
        "DecimalString", "DecimalString?", "int", "long?", "DateTimeOffset", "DateTimeOffset?", "bool", "DateOnly"
    ];

    public static void Write(string directory, int types, CorpusMode mode, string repository)
    {
        _ = Directory.CreateDirectory(directory);

        foreach (var stale in Directory.EnumerateFiles(directory, "*.cs", SearchOption.AllDirectories))
            File.Delete(stale);


        File.WriteAllText(Path.Combine(directory, "Shop.Contracts.csproj"), Project(repository));
        File.WriteAllText(Path.Combine(directory, ".editorconfig"), EditorConfig);
        File.WriteAllText(Path.Combine(directory, "Common.cs"), Common);

        var random = new Random(20261201);
        var perFeature = Math.Max(4, (types - 8) / Features);

        for (var feature = 0; feature < Features; feature++)
            WriteFeature(directory, feature, perFeature, mode, random);
    }

    static void WriteFeature(string directory, int feature, int count, CorpusMode mode, Random random)
    {
        var name = "F" + feature.ToString("00", CultureInfo.InvariantCulture);
        var source = new StringBuilder();
        _ = source.Append("namespace Shop.Features.").Append(name).AppendLine(";").AppendLine();

        var values = new List<string>();
        var roots = new List<string>();
        var elements = new SortedSet<string>(StringComparer.Ordinal) { "Shop.Common.Address" };
        var views = new List<string>();

        for (var index = 0; index < count; index++)
        {
            var slot = index % 20;
            var members = Members(random, values, elements);

            if (slot < 6)
            {
                var type = "Value" + index.ToString(CultureInfo.InvariantCulture);
                _ = source.Append("public sealed record ").Append(type).Append('(').Append(string.Join(", ", members.Select(m => m.Type + " " + m.Name))).AppendLine(");");
                values.Add(type);
            }
            else if (slot < 13)
            {
                var type = "Event" + index.ToString(CultureInfo.InvariantCulture);
                _ = source.Append("[Discriminator(\"shop.").Append(name.ToLowerInvariant()).Append(".event-").Append(index).AppendLine("\")]")
                    .Append("public sealed record ").Append(type).Append("([property: JsonRequired] Guid Id")
                    .Append(string.Concat(members.Select(m => ", [property: JsonRequired] " + m.Type + " " + m.Name)))
                    .AppendLine(") : DomainEvent;");
                roots.Add(type);
            }
            else if (slot < 16)
            {
                var type = "Request" + index.ToString(CultureInfo.InvariantCulture);
                var output = views.Count > 0 && index % 2 == 0 ? "IRequest<" + views[^1] + ">" : "IRequest";
                _ = source.Append("[Discriminator(\"shop.").Append(name.ToLowerInvariant()).Append(".request-").Append(index).AppendLine("\")]")
                    .Append("public sealed record ").Append(type).Append("(Guid Id")
                    .Append(string.Concat(members.Where(m => !m.Type.EndsWith('?')).Select(m => ", " + m.Type + " " + m.Name)))
                    .Append(string.Concat(members.Where(m => m.Type.EndsWith('?')).Select(m => ", " + m.Type + " " + m.Name + " = null")))
                    .Append(index % 3 == 0 ? ", [property: JsonPropertyName(\"$rev\")] long? ExpectedRevision = null" : "")
                    .Append(") : ").Append(output).AppendLine(";");
                roots.Add(type);
            }
            else
            {
                var type = "View" + index.ToString(CultureInfo.InvariantCulture);
                _ = source.Append("public sealed record ").Append(type).Append('(').Append(string.Join(", ", members.Select(m => m.Type + " " + m.Name))).AppendLine(")")
                    .AppendLine("{")
                    .AppendLine("    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]")
                    .AppendLine("    public string? Note { get; init; }")
                    .AppendLine("}");
                roots.Add(type);
                views.Add(type);
            }

            _ = source.AppendLine();
        }

        if (mode == CorpusMode.Contexts)
        {
            _ = source.AppendLine("[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,")
                .AppendLine("    RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true)]");

            foreach (var root in roots)
                _ = source.Append("[JsonSerializable(typeof(").Append(root).AppendLine("))]");

            foreach (var element in elements)
                _ = source.Append("[JsonSerializable(typeof(").Append(element).AppendLine("[]))]");

            _ = source.Append("internal sealed partial class ").Append(name).AppendLine("JsonContext : JsonSerializerContext;");
        }

        File.WriteAllText(Path.Combine(directory, name + ".cs"), source.ToString());
    }

    static List<(string Type, string Name)> Members(Random random, List<string> values, SortedSet<string> elements)
    {
        var members = new List<(string, string)>();
        var count = random.Next(4, 13);

        for (var index = 0; index < count; index++)
        {
            var roll = random.Next(100);
            string type;

            if (roll < 6 && values.Count > 0)
            {
                var element = values[random.Next(values.Count)];
                _ = elements.Add(element);
                type = "ValueList<" + element + ">";
            }
            else if (roll < 12 && values.Count > 0)
            {
                type = values[random.Next(values.Count)];
            }
            else if (roll < 15)
            {
                type = "Shop.Common.Address?";
            }
            else
            {
                type = Scalars[random.Next(Scalars.Length)];
            }

            members.Add((type, "Member" + index.ToString(CultureInfo.InvariantCulture)));
        }

        return members;
    }

    static string Project(string repository) => $"""
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup>
            <TargetFramework>net11.0</TargetFramework>
            <Nullable>enable</Nullable>
            <ImplicitUsings>enable</ImplicitUsings>
            <GenerateDocumentationFile>true</GenerateDocumentationFile>
            <NoWarn>$(NoWarn);CS1591</NoWarn>
            <AnalysisLevel>latest-recommended</AnalysisLevel>
            <EnforceCodeStyleInBuild>true</EnforceCodeStyleInBuild>
            <IsAotCompatible>true</IsAotCompatible>
            <InterceptorsNamespaces>$(InterceptorsNamespaces);Cntryl.Portia.Generated</InterceptorsNamespaces>
          </PropertyGroup>
          <ItemGroup>
            <Using Include="Cntryl.Portia"/>
            <Using Include="Shop.Common"/>
            <Using Include="System.Text.Json"/>
            <Using Include="System.Text.Json.Serialization"/>
            <ProjectReference Include="{repository}/src/Portia.Abstractions/Portia.Abstractions.csproj"/>
            <ProjectReference Include="{repository}/src/Portia.Generators/Portia.Generators.csproj" OutputItemType="Analyzer" ReferenceOutputAssembly="false"/>
          </ItemGroup>
        </Project>
        """;

    const string EditorConfig = """
        root = true

        [*.cs]
        dotnet_diagnostic.IDE0005.severity = warning
        """;

    const string Common = """
        using System.Diagnostics.CodeAnalysis;

        namespace Shop.Common;

        public sealed record Address(string Line1, string? Line2, string City, string Region, string PostalCode);

        /// <summary>An immutable list serialized as a plain JSON array.</summary>
        [JsonConverter(typeof(ValueListJsonConverterFactory))]
        [SuppressMessage("Naming", "CA1711", Justification = "Corpus shape")]
        public sealed class ValueList<T>(T[] items) : IEquatable<ValueList<T>>
        {
            public T[] Items { get; } = items;
            public bool Equals(ValueList<T>? other) => other is not null && Items.AsSpan().SequenceEqual(other.Items);
            public override bool Equals(object? obj) => Equals(obj as ValueList<T>);
            public override int GetHashCode() => Items.Length;
        }

        public sealed class ValueListJsonConverter<T> : JsonConverter<ValueList<T>>
        {
            public override ValueList<T> Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
                new(JsonSerializer.Deserialize(ref reader, options.GetTypeInfo<T[]>())!);

            public override void Write(Utf8JsonWriter writer, ValueList<T> value, JsonSerializerOptions options) =>
                JsonSerializer.Serialize(writer, value.Items, options.GetTypeInfo<T[]>());
        }

        public sealed class ValueListJsonConverterFactory : JsonConverterFactory
        {
            public override bool CanConvert(Type typeToConvert) =>
                typeToConvert.IsGenericType && typeToConvert.GetGenericTypeDefinition() == typeof(ValueList<>);

            [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Corpus shape")]
            [UnconditionalSuppressMessage("Trimming", "IL2055", Justification = "Corpus shape")]
            [UnconditionalSuppressMessage("Trimming", "IL2070", Justification = "Corpus shape")]
            public override JsonConverter CreateConverter(Type typeToConvert, JsonSerializerOptions options) =>
                (JsonConverter)Activator.CreateInstance(typeof(ValueListJsonConverter<>).MakeGenericType(typeToConvert.GetGenericArguments()[0]))!;
        }
        """;
}
