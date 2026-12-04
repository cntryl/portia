using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Cntryl.Portia.Generated;
using Microsoft.CodeAnalysis;

namespace Cntryl.Portia.Consumer;

/// <summary>Generated JSON metadata needs no context and behaves exactly like reflection-based System.Text.Json.</summary>
public sealed class PortiaJsonMetadataGeneratorTests
{
    const string Shop = """
                        using System;
                        using System.Collections.Generic;
                        using System.Text.Json.Serialization;
                        using Cntryl.Portia;

                        namespace Shop.Orders;

                        [JsonConverter(typeof(JsonStringEnumConverter<OrderStatus>))]
                        public enum OrderStatus { Open, Closed }

                        public enum Priority { Low, High }

                        public sealed record Address(string Line1, string? Line2, string City);

                        public sealed record Line(string Sku, int Quantity, DecimalString Price);

                        [Discriminator("shop.orders.placed")]
                        public sealed record OrderPlaced(
                            [property: JsonRequired] Guid OrderId,
                            [property: JsonRequired] string Customer,
                            [property: JsonRequired] Line[] Lines,
                            [property: JsonRequired] OrderStatus Status,
                            [property: JsonRequired] Address? ShipTo) : DomainEvent;

                        [Discriminator("shop.orders.place")]
                        public sealed record PlaceOrder(
                            Guid OrderId,
                            string Customer,
                            List<Line> Lines,
                            Priority Priority = Priority.Low,
                            Guid? CouponId = null,
                            int Attempts = 3,
                            [property: JsonPropertyName("$rev")] long? ExpectedRevision = null) : IRequest<OrderView>;

                        public sealed record OrderView(Guid OrderId, string Customer, IReadOnlyList<Line> Lines, DateTimeOffset? ShippedAt)
                        {
                            [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
                            public string? Note { get; init; }

                            [JsonIgnore]
                            public int Count => Lines.Count;
                        }

                        [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
                        public sealed record Strict(int A);

                        public sealed class Settings
                        {
                            public string Name { get; set; } = "";

                            public required int Retries { get; init; }

                            public Dictionary<string, int>? Limits { get; set; }
                        }

                        [JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
                        [JsonDerivedType(typeof(Cat), "cat")]
                        [JsonDerivedType(typeof(Dog), "dog")]
                        public abstract record Pet(string Name);

                        public sealed record Cat(string Name, bool Indoor) : Pet(Name);

                        public sealed record Dog(string Name, int Barks) : Pet(Name);

                        public sealed record Household(Pet[] Pets);

                        public sealed class Tuned
                        {
                            [JsonPropertyOrder(2)]
                            public string First { get; set; } = "";

                            [JsonPropertyOrder(1)]
                            public string Second { get; set; } = "";

                            [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)]
                            public int Count { get; set; }

                            [JsonObjectCreationHandling(JsonObjectCreationHandling.Populate)]
                            public List<string> Tags { get; } = ["seed"];

                            [JsonExtensionData]
                            public Dictionary<string, System.Text.Json.JsonElement>? Extra { get; set; }
                        }

                        public sealed class UpperConverter : JsonConverter<string>
                        {
                            public override string Read(ref System.Text.Json.Utf8JsonReader reader, Type typeToConvert, System.Text.Json.JsonSerializerOptions options) => reader.GetString()!.ToLowerInvariant();
                            public override void Write(System.Text.Json.Utf8JsonWriter writer, string value, System.Text.Json.JsonSerializerOptions options) => writer.WriteStringValue(value.ToUpperInvariant());
                        }

                        public sealed record Shout([property: JsonConverter(typeof(UpperConverter))] string Word, string Plain);

                        public struct Point
                        {
                            public int X { get; set; }
                            public int Y { get; init; }
                        }

                        public sealed record Placed(Point At);

                        public sealed class Hidden
                        {
                            [JsonInclude]
                            private string Secret { get; set; } = "s";

                            [JsonInclude]
                            internal int Count { get; private set; }

                            [JsonInclude]
                            public string Field = "f";

                            public string Visible => Secret + Count;
                        }

                        public sealed record Kept([property: JsonIgnore] int Secret, string Name);

                        public sealed class Fields
                        {
                            public int Width;
                            public string? Label;
                        }

                        public sealed record Holder(Hidden Hidden, Fields Fields);

                        public record Based
                        {
                            public string Inherited { get; init; } = "base";
                        }

                        public sealed record Derived(
                            [param: System.Diagnostics.CodeAnalysis.DisallowNull] string? Restricted = "",
                            ICollection<int>? Values = null,
                            IList<string>? Names = null,
                            ISet<int>? Unique = null,
                            IDictionary<string, int>? Counts = null) : Based;

                        public readonly record struct Spot(int X, decimal? Y);

                        [JsonNumberHandling(JsonNumberHandling.Strict)]
                        public sealed record StrictNumber(int Count);

                        public sealed record NumberCollections(int[] Values, Dictionary<string, int> Counts, StrictNumber Child);

                        public sealed class Everything
                        {
                            [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public int Zero { get; set; }
                            [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public decimal Amount { get; set; }
                            [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public long? Maybe { get; set; }
                            [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public Guid? MaybeId { get; set; }
                            public bool Flag { get; set; }
                            public DateTime At { get; set; }
                            public DateTimeOffset When { get; set; }
                            public Guid Id { get; set; }
                            public string? Text { get; set; }
                            public string[]? Words { get; set; }
                            public List<int?>? Numbers { get; set; }
                            public IReadOnlyList<Line>? Lines { get; set; }
                            public HashSet<string>? Tags { get; set; }
                            public IEnumerable<Spot>? Spots { get; set; }
                            public Spot Here { get; set; }
                            public Spot? There { get; set; }
                            public object? Anything { get; set; }
                            public Pet? Pet { get; set; }
                            public Dictionary<string, Line?>? Map { get; set; }

                            [JsonInclude]
                            public int Counter;
                        }
                        """;

    public static TheoryData<string, string> Documents => new()
    {
        { "Shop.Orders.OrderPlaced", """{"order_id":"8d1f3c2a-0000-4000-8000-000000000001","customer":"Ada","lines":[{"sku":"A-1","quantity":2,"price":"1.50"}],"status":"Closed","ship_to":{"line1":"1 Main","line2":null,"city":"X"}}""" },
        { "Shop.Orders.OrderPlaced", """{"order_id":"8d1f3c2a-0000-4000-8000-000000000001","customer":"Ada","lines":[],"status":"Open"}""" },
        { "Shop.Orders.OrderPlaced", """{"order_id":"8d1f3c2a-0000-4000-8000-000000000001","customer":null,"lines":[],"status":"Open","ship_to":null}""" },
        { "Shop.Orders.PlaceOrder", """{"order_id":"8d1f3c2a-0000-4000-8000-000000000001","customer":"Ada","lines":[{"sku":"A-1","quantity":2,"price":"1.50"}],"$rev":4}""" },
        { "Shop.Orders.PlaceOrder", """{"order_id":"8d1f3c2a-0000-4000-8000-000000000001","lines":[]}""" },
        { "Shop.Orders.PlaceOrder", """{"order_id":"8d1f3c2a-0000-4000-8000-000000000001","customer":"Ada","lines":[],"priority":1,"coupon_id":null,"attempts":5}""" },
        { "Shop.Orders.OrderView", """{"order_id":"8d1f3c2a-0000-4000-8000-000000000001","customer":"Ada","lines":[],"shipped_at":"2026-01-01T00:00:00+00:00","note":"n"}""" },
        { "Shop.Orders.Strict", """{"a":1,"b":2}""" },
        { "Shop.Orders.Settings", """{"name":"n","retries":2,"limits":{"x":1}}""" },
        { "Shop.Orders.Settings", """{"name":"n"}""" },
        { "Shop.Orders.Household", """{"pets":[{"kind":"cat","name":"Tom","indoor":true},{"kind":"dog","name":"Rex","barks":3}]}""" },
        { "Shop.Orders.Household", """{"pets":[{"kind":"fish","name":"Nemo"}]}""" },
        { "Shop.Orders.Tuned", """{"first":"a","second":"b","count":"7","tags":["x"],"unknown":{"deep":[1,2]}}""" },
        { "Shop.Orders.Shout", """{"word":"Hey","plain":"Hey"}""" },
        { "Shop.Orders.Placed", """{"at":{"x":3,"y":4}}""" },
        { "Shop.Orders.Hidden", """{"secret":"x","count":5,"field":"g"}""" },
        { "Shop.Orders.Kept", """{"secret":9,"name":"n"}""" },
        { "Shop.Orders.Fields", """{"width":3,"label":"l"}""" },
        { "Shop.Orders.Derived", """{"inherited":"custom","restricted":"r","values":[1,2],"names":["a"],"unique":[3],"counts":{"x":1}}""" },
        { "Shop.Orders.Derived", """{"restricted":null}""" },
        { "Shop.Orders.Everything", """{"zero":0,"amount":0.0,"maybe":null,"maybe_id":null,"flag":true,"at":"2026-01-02T03:04:05Z","when":"2026-01-02T03:04:05+02:00","id":"8d1f3c2a-0000-4000-8000-000000000001","text":null,"words":["a",null],"numbers":[1,null],"lines":[{"sku":"A","quantity":1,"price":"1.5"}],"tags":["x"],"spots":[{"x":1,"y":null}],"here":{"x":2,"y":2.5},"there":null,"anything":3,"pet":{"kind":"dog","name":"Rex","barks":1},"map":{"k":null},"counter":4}""" },
        { "Shop.Orders.Everything", """{"zero":5,"amount":1.25,"maybe":7,"maybe_id":"8d1f3c2a-0000-4000-8000-000000000001","words":null,"numbers":null,"lines":null,"tags":null,"spots":null,"there":{"x":3,"y":null}}""" }
    };

    /// <summary>Public fields follow the runtime IncludeFields option exactly like reflection.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ShouldFollowIncludeFieldsLikeReflectionGivenPublicFields(bool includeFields)
    {
        // Arrange
        var target = Load().GetType("Shop.Orders.Fields", throwOnError: true)!;
        var options = new JsonSerializerOptions(Web()) { IncludeFields = includeFields };
        var reflection = new JsonSerializerOptions(options) { TypeInfoResolver = new DefaultJsonTypeInfoResolver() };
        const string json = """{"width":3,"label":"l"}""";
        var expected = RoundTrip(json, reflection.GetTypeInfo(target));

        // Act
        var actual = RoundTrip(json, PortiaOnly(options).GetTypeInfo(target));

        // Assert
        Assert.Equal(expected, actual);
    }

    /// <summary>Generated metadata reads, writes and rejects each document exactly like reflection.</summary>
    [Theory]
    [MemberData(nameof(Documents))]
    public void ShouldBehaveLikeReflectionGivenGeneratedMetadata(string type, string json)
    {
        // Arrange
        var assembly = Load();
        var target = assembly.GetType(type, throwOnError: true)!;
        var options = Web();
        var reflection = new JsonSerializerOptions(options) { TypeInfoResolver = new DefaultJsonTypeInfoResolver() };
        var expected = RoundTrip(json, reflection.GetTypeInfo(target));

        // Act
        var actual = RoundTrip(json, PortiaOnly(options).GetTypeInfo(target));

        // Assert
        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData("QuoteView", """{"status":"draft","version":"v1"}""")]
    [InlineData("ViewPage", """{"value":{"item":"draft","version":"v1"}}""")]
    public void ShouldPopulateRequiredMemberGivenParameterizedConstructor(string type, string json)
    {
        // Arrange
        var target = RequiredMemberType(type);
        var options = Web();
        var reflection = new JsonSerializerOptions(options) { TypeInfoResolver = new DefaultJsonTypeInfoResolver() };
        var expected = RoundTrip(json, reflection.GetTypeInfo(target));
        var metadata = PortiaOnly(options).GetTypeInfo(target);

        // Act
        var value = JsonSerializer.Deserialize(json, metadata);

        // Assert
        Assert.Equal(expected, JsonSerializer.Serialize(value, metadata));
    }

    [Theory]
    [InlineData("QuoteView", """{"status":"draft"}""")]
    [InlineData("ViewPage", """{"value":{"item":"draft"}}""")]
    public void ShouldRejectMissingRequiredMemberGivenParameterizedConstructor(string type, string json)
    {
        // Arrange
        var target = RequiredMemberType(type);
        var metadata = PortiaOnly(Web()).GetTypeInfo(target);

        // Act
        var failure = Record.Exception(() => JsonSerializer.Deserialize(json, metadata));

        // Assert
        var error = Assert.IsType<JsonException>(failure);
        Assert.Contains("version", error.Message, StringComparison.Ordinal);
    }

    static Type RequiredMemberType(string type)
    {
        const string source = """
                              namespace Shop.Quotes;
                              public sealed record QuoteView(string Status)
                              {
                                  public required string Version { get; init; }
                              }
                              public abstract record Versioned<T> where T : class
                              {
                                  public required T Version { get; init; }
                              }
                              public sealed record Page<T>(T Item) : Versioned<T> where T : class;
                              public sealed record ViewPage(Page<string> Value);
                              """;
        var assembly = GeneratorCompilation.Compile(source, new PortiaJsonMetadataGenerator());
        RuntimeHelpers.RunModuleConstructor(assembly.ManifestModule.ModuleHandle);
        return assembly.GetType("Shop.Quotes." + type, throwOnError: true)!;
    }

    /// <summary>
    /// Reflection-based serializer calls on a closed type are redirected to generated metadata: a plain class that no
    /// contract reaches gets metadata because a call serializes it, and the JSON matches each API's default options.
    /// </summary>
    [Fact]
    public void ShouldInterceptSerializerCallsGivenClosedTypes()
    {
        // Arrange
        const string source = """
                              using System.Text.Json;
                              namespace Shop.Notes;
                              public sealed class Note(string text, int pages)
                              {
                                  public string Text { get; } = text;
                                  public int Pages { get; } = pages;
                              }
                              public static class Scenario
                              {
                                  public static string Run()
                                  {
                                      var json = JsonSerializer.Serialize(new Note("hi", 2));
                                      var back = JsonSerializer.Deserialize<Note>(json)!;
                                      using var document = JsonDocument.Parse(json);
                                      var element = document.RootElement.Deserialize<Note>()!;
                                      var anonymous = JsonSerializer.Serialize(new { back.Text });
                                      return json + "|" + back.Text + back.Pages + "|" + element.Pages + "|" + anonymous;
                                  }
                              }
                              """;
        var assembly = GeneratorCompilation.Compile(source, new PortiaJsonMetadataGenerator());
        RuntimeHelpers.RunModuleConstructor(assembly.ManifestModule.ModuleHandle);
        var note = assembly.GetType("Shop.Notes.Note", throwOnError: true)!;

        // Act
        var result = (string)assembly.GetType("Shop.Notes.Scenario", throwOnError: true)!.GetMethod("Run")!.Invoke(null, null)!;

        // Assert
        Assert.Equal("""{"Text":"hi","Pages":2}|hi2|2|{"Text":"hi"}""", result);
        Assert.NotNull(PortiaJson.Resolver.GetTypeInfo(note, new JsonSerializerOptions()));
        var generated = GeneratorCompilation.GeneratedSource(source, new PortiaJsonMetadataGenerator());
        Assert.Equal(3, System.Text.RegularExpressions.Regex.Count(generated, "InterceptsLocation\\(\\d"));
    }

    [Fact]
    public void ShouldHonorOriginalOptionsGivenAnInterceptedCallWithABoundContext()
    {
        // Arrange
        const string source = """
                              using System;
                              using System.Text.Json;
                              using System.Text.Json.Serialization;
                              using System.Text.Json.Serialization.Metadata;

                              public sealed class BoundContext(JsonSerializerOptions options) : JsonSerializerContext(options)
                              {
                                  protected override JsonSerializerOptions? GeneratedSerializerOptions => null;

                                  public override JsonTypeInfo? GetTypeInfo(Type type) => type == typeof(int)
                                      ? JsonMetadataServices.CreateValueInfo<int>(Options, JsonMetadataServices.Int32Converter)
                                      : null;
                              }

                              public static class Scenario
                              {
                                  public static int Run()
                                  {
                                      var options = new JsonSerializerOptions { NumberHandling = JsonNumberHandling.AllowReadingFromString };
                                      var context = new BoundContext(options);
                                      return JsonSerializer.Deserialize<int>("\"7\"", context.Options);
                                  }
                              }
                              """;
        var assembly = GeneratorCompilation.Compile(source, new PortiaJsonMetadataGenerator());
        var run = assembly.GetType("Scenario", throwOnError: true)!.GetMethod("Run")!.CreateDelegate<Func<int>>();

        // Act
        var result = run();

        // Assert
        Assert.Equal(7, result);
    }

    /// <summary>Streaming APIs are intercepted too, including serializing an async sequence as it is produced.</summary>
    [Fact]
    public async Task ShouldStreamWithGeneratedMetadataGivenStreamingSerializerCalls()
    {
        // Arrange
        const string source = """
                              using System.Collections.Generic;
                              using System.IO;
                              using System.Text;
                              using System.Text.Json;
                              using System.Threading.Tasks;
                              namespace Shop.Feed;
                              public sealed record Entry(string Sku, int Count);
                              public static class Scenario
                              {
                                  public static async Task<string> Run()
                                  {
                                      using var one = new MemoryStream();
                                      await JsonSerializer.SerializeAsync(one, new Entry("a", 1));
                                      one.Position = 0;
                                      var back = await JsonSerializer.DeserializeAsync<Entry>(one);
                                      using var many = new MemoryStream(Encoding.UTF8.GetBytes("[{\"Sku\":\"b\",\"Count\":2},{\"Sku\":\"c\",\"Count\":3}]"));
                                      var total = 0;
                                      await foreach (var entry in JsonSerializer.DeserializeAsyncEnumerable<Entry>(many))
                                          total += entry!.Count;
                                      using var produced = new MemoryStream();
                                      await JsonSerializer.SerializeAsync(produced, Produce());
                                      return back!.Sku + total + "|" + Encoding.UTF8.GetString(produced.ToArray());
                                  }

                                  static async IAsyncEnumerable<Entry> Produce()
                                  {
                                      yield return new Entry("x", 1);
                                      await Task.Yield();
                                      yield return new Entry("y", 2);
                                  }
                              }
                              """;
        var assembly = GeneratorCompilation.Compile(source, new PortiaJsonMetadataGenerator());
        RuntimeHelpers.RunModuleConstructor(assembly.ManifestModule.ModuleHandle);
        var run = assembly.GetType("Shop.Feed.Scenario", throwOnError: true)!.GetMethod("Run")!;
        var sequence = typeof(IAsyncEnumerable<>).MakeGenericType(assembly.GetType("Shop.Feed.Entry", throwOnError: true)!);

        // Act
        var result = await (Task<string>)run.Invoke(null, null)!;

        // Assert
        Assert.Equal("""a5|[{"Sku":"x","Count":1},{"Sku":"y","Count":2}]""", result);
        Assert.NotNull(PortiaJson.Resolver.GetTypeInfo(sequence, new JsonSerializerOptions()));
        var generated = GeneratorCompilation.GeneratedSource(source, new PortiaJsonMetadataGenerator());
        Assert.True(System.Text.RegularExpressions.Regex.Count(generated, "InterceptsLocation\\(\\d") == 4, generated);
    }

    /// <summary>HTTP JSON helpers keep their Web defaults (camelCase) when intercepted, with or without null options.</summary>
    [Fact]
    public async Task ShouldKeepWebDefaultsGivenInterceptedHttpJsonCalls()
    {
        // Arrange
        const string source = """
                              using System.Net.Http;
                              using System.Net.Http.Json;
                              using System.Threading.Tasks;
                              namespace Shop.Notes;
                              public sealed class Memo(string memoText)
                              {
                                  public string MemoText { get; } = memoText;
                              }
                              public static class Scenario
                              {
                                  public static async Task<string> Run()
                                  {
                                      using var content = JsonContent.Create(new Memo("hi"));
                                      using var explicitNull = JsonContent.Create(new Memo("yo"), options: null);
                                      var written = await content.ReadAsStringAsync() + await explicitNull.ReadAsStringAsync();
                                      var read = await content.ReadFromJsonAsync<Memo>();
                                      var handler = new Echo();
                                      using var client = new HttpClient(handler) { BaseAddress = new System.Uri("http://shop.test/") };
                                      using var posted = await client.PostAsJsonAsync("memos", new Memo("pa"));
                                      var fetched = await client.GetFromJsonAsync<Memo>("memos/1");
                                      return written + "|" + read!.MemoText + "|" + handler.Body + "|" + fetched!.MemoText;
                                  }
                              }
                              public sealed class Echo : HttpMessageHandler
                              {
                                  public string? Body { get; private set; }
                                  protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, System.Threading.CancellationToken ct)
                                  {
                                      if (request.Content is not null)
                                          Body = await request.Content.ReadAsStringAsync(ct);
                                      return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                                      {
                                          Content = new StringContent("{\"memoText\":\"gx\"}", System.Text.Encoding.UTF8, "application/json")
                                      };
                                  }
                              }
                              """;
        var assembly = GeneratorCompilation.Compile(source, new PortiaJsonMetadataGenerator());
        RuntimeHelpers.RunModuleConstructor(assembly.ManifestModule.ModuleHandle);
        var run = assembly.GetType("Shop.Notes.Scenario", throwOnError: true)!.GetMethod("Run")!;

        // Act
        var result = await (Task<string>)run.Invoke(null, null)!;

        // Assert
        Assert.Equal("""{"memoText":"hi"}{"memoText":"yo"}|hi|{"memoText":"pa"}|gx""", result);
        var generated = GeneratorCompilation.GeneratedSource(source, new PortiaJsonMetadataGenerator());
        Assert.True(System.Text.RegularExpressions.Regex.Count(generated, "InterceptsLocation\\(\\d") == 5, generated);
    }

    /// <summary>Trimming and AOT warnings are suppressed exactly at the calls Portia intercepts.</summary>
    [Fact]
    public void ShouldSuppressTrimWarningsGivenInterceptedCallsOnly()
    {
        // Arrange
        const string source = """
                              using System.Text.Json;
                              namespace Shop.Notes;
                              public sealed record Note(string Text);
                              public static class Scenario
                              {
                                  public static string Typed() => JsonSerializer.Serialize(new Note("hi"));
                                  public static string Anonymous() => JsonSerializer.Serialize(new { Text = "hi" });
                                  public static string Open<T>(T value) => JsonSerializer.Serialize(value);
                              }
                              """;

        // Act
        var diagnostics = GeneratorCompilation.SuppressedTrimWarnings(source, new PortiaJsonMetadataGenerator(), new JsonCallSuppressor());

        // Assert
        Assert.Equal([("IL2026", true), ("IL2026", false), ("IL2026", false), ("IL3050", true), ("IL3050", false), ("IL3050", false)],
            diagnostics.OrderBy(d => d.Id, StringComparer.Ordinal).ThenBy(d => d.Line).Select(d => (d.Id, d.Suppressed)).ToArray());
    }

    /// <summary>
    /// The generated fast-path writers serve System.Text.Json's defaults and Portia's contract options; both write
    /// exactly what reflection writes with the same options.
    /// </summary>
    [Theory]
    [MemberData(nameof(Documents))]
    public void ShouldWriteLikeReflectionGivenFastPathProfiles(string type, string json)
    {
        // Arrange
        var target = Load().GetType(type, throwOnError: true)!;
        var reader = new JsonSerializerOptions(Web()) { TypeInfoResolver = new DefaultJsonTypeInfoResolver() };
        object? value;

        try
        {
            value = JsonSerializer.Deserialize(json, reader.GetTypeInfo(target));
        }
        catch (JsonException)
        {
            return;
        }

        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        _ = services.AddPortia();
        using var provider = Microsoft.Extensions.DependencyInjection.ServiceCollectionContainerBuilderExtensions.BuildServiceProvider(services);
        var contract = Microsoft.Extensions.DependencyInjection.ServiceProviderKeyedServiceExtensions
            .GetRequiredKeyedService<JsonSerializerOptions>(provider, PortiaServiceKeys.Json);
        var reflectionDefault = new JsonSerializerOptions { TypeInfoResolver = new DefaultJsonTypeInfoResolver() };
        var reflectionContract = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            TypeInfoResolver = new DefaultJsonTypeInfoResolver()
        };

        // Act
        var defaults = JsonSerializer.Serialize(value, PortiaJson.Options(null).GetTypeInfo(target));
        var contracts = JsonSerializer.Serialize(value, contract.GetTypeInfo(target));

        // Assert
        Assert.Equal(JsonSerializer.Serialize(value, reflectionDefault.GetTypeInfo(target)), defaults);
        Assert.Equal(JsonSerializer.Serialize(value, reflectionContract.GetTypeInfo(target)), contracts);
    }

    /// <summary>
    /// Contract options that leave the fast-path profile (here, an added converter) fall back to metadata and still
    /// write exactly what reflection writes.
    /// </summary>
    [Fact]
    public void ShouldWriteLikeReflectionGivenContractOptionsOutsideFastPathProfile()
    {
        // Arrange
        var target = Load().GetType("Shop.Orders.Everything", throwOnError: true)!;
        const string json = """{"zero":5,"flag":true,"words":["a"],"numbers":[1,null],"here":{"x":2,"y":2.5}}""";
        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        _ = services.AddPortia().ConfigureJson(options => options.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter()));
        using var provider = Microsoft.Extensions.DependencyInjection.ServiceCollectionContainerBuilderExtensions.BuildServiceProvider(services);
        var contract = Microsoft.Extensions.DependencyInjection.ServiceProviderKeyedServiceExtensions
            .GetRequiredKeyedService<JsonSerializerOptions>(provider, PortiaServiceKeys.Json);
        var reflection = new JsonSerializerOptions(contract) { TypeInfoResolver = new DefaultJsonTypeInfoResolver() };
        var value = JsonSerializer.Deserialize(json, reflection.GetTypeInfo(target));

        // Act
        var actual = JsonSerializer.Serialize(value, contract.GetTypeInfo(target));

        // Assert
        Assert.Equal(JsonSerializer.Serialize(value, reflection.GetTypeInfo(target)), actual);
    }

    /// <summary>
    /// A request dispatched from this assembly but declared in one without Portia's generator gets metadata here, with
    /// its result; a dispatch inside a generic helper names no open type.
    /// </summary>
    [Fact]
    public void ShouldDescribeDispatchedExternalRequestGivenAssemblyWithoutGenerator()
    {
        // Arrange
        var contracts = GeneratorCompilation.Reference("""
                                                       using Cntryl.Portia;
                                                       namespace Shop.Remote;
                                                       [Discriminator("shop.remote.ping")]
                                                       public sealed record Ping(string Text) : IRequest<Pong>;
                                                       public sealed class Pong { public string Reply { get; set; } = ""; }
                                                       """);
        const string source = """
                              using System.Threading.Tasks;
                              using Cntryl.Portia;
                              using Shop.Remote;
                              public static class Sender
                              {
                                  public static ValueTask<Result<Pong>> Ping(IRequestBus bus) => bus.SendAsync(new Ping("hi"), RequestActor.System);
                                  public static ValueTask<Result<TOut>> Send<TRequest, TOut>(IRequestBus bus, TRequest request) where TRequest : IRequest<TOut> =>
                                      bus.SendAsync(request, RequestActor.System);
                              }
                              """;

        // Act
        var generated = GeneratorCompilation.GeneratedSource(source, [contracts], new PortiaJsonMetadataGenerator());
        var diagnostics = GeneratorCompilation.OutputDiagnostics(source, [contracts], new PortiaJsonMetadataGenerator());

        // Assert
        Assert.Contains("new global::Shop.Remote.Ping(", generated, StringComparison.Ordinal);
        Assert.Contains("Json.Shape<global::Shop.Remote.Pong>(", generated, StringComparison.Ordinal);
        Assert.DoesNotContain("TOut", generated, StringComparison.Ordinal);
        Assert.DoesNotContain(diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
    }

    /// <summary>
    /// A type from another assembly is described from what that assembly exposes: its internal constructor and members
    /// are not visible to this compilation (as for System.Text.Json's own generator), and nothing fails to compile.
    /// </summary>
    [Fact]
    public void ShouldCompileGivenExternalTypeWithInternalConstructorAndIncludedMember()
    {
        // Arrange
        var contracts = GeneratorCompilation.Reference("""
                                                       using System.Text.Json.Serialization;
                                                       namespace Shop.Remote;
                                                       public sealed class Sealed
                                                       {
                                                           [JsonConstructor]
                                                           internal Sealed(string code) => Code = code;
                                                           public string Code { get; }
                                                           [JsonInclude]
                                                           internal int Version { get; set; }
                                                       }
                                                       """);
        const string source = "public sealed record Holder(Shop.Remote.Sealed Item);";

        // Act
        var diagnostics = GeneratorCompilation.OutputDiagnostics(source, [contracts], new PortiaJsonMetadataGenerator());
        var generated = GeneratorCompilation.GeneratedSource(source, [contracts], new PortiaJsonMetadataGenerator());

        // Assert
        Assert.Contains("global::Shop.Remote.Sealed", generated, StringComparison.Ordinal);
        Assert.DoesNotContain("\"Version\"", generated, StringComparison.Ordinal);
        Assert.DoesNotContain(diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
    }

    /// <summary>
    /// A generic type from another assembly closed over this assembly's internal types (a create outcome of an internal
    /// resource) is accessible here, so it is described here.
    /// </summary>
    [Fact]
    public void ShouldDescribeExternalGenericGivenInternalTypeArgument()
    {
        // Arrange
        const string source = """
                              using Cntryl.Portia;
                              namespace Shop.Catalog;
                              sealed record Resource(string Id);
                              [Discriminator("shop.catalog.create")]
                              sealed record CreateResource(string Name) : IRequest<PortiaCreateOutcome<Resource>>;
                              """;

        // Act
        var generated = GeneratorCompilation.GeneratedSource(source, new PortiaJsonMetadataGenerator());

        // Assert
        Assert.Contains("global::Cntryl.Portia.PortiaCreateOutcome<global::Shop.Catalog.Resource>", generated, StringComparison.Ordinal);
    }

    /// <summary>The generated source carries no using directives for code-style analyzers to inspect.</summary>
    [Fact]
    public void ShouldEmitNoUsingDirectivesGivenContracts()
    {
        // Arrange
        var generator = new PortiaJsonMetadataGenerator();

        // Act
        var source = GeneratorCompilation.GeneratedSource(Shop, generator);

        // Assert
        Assert.Contains("Json.Register(", source, StringComparison.Ordinal);
        Assert.DoesNotContain("\nusing ", source, StringComparison.Ordinal);
    }

    static readonly Lazy<Assembly> Compiled = new(() =>
    {
        var assembly = GeneratorCompilation.Compile(Shop, new PortiaJsonMetadataGenerator());
        RuntimeHelpers.RunModuleConstructor(assembly.ManifestModule.ModuleHandle);
        return assembly;
    });

    static Assembly Load() => Compiled.Value;

    // Generated metadata alone, without the reflection fallback this test process would otherwise allow.
    static JsonSerializerOptions PortiaOnly(JsonSerializerOptions options) =>
        new(options) { TypeInfoResolver = PortiaJson.Resolver };

    static string RoundTrip(string json, JsonTypeInfo info)
    {
        try
        {
            var value = JsonSerializer.Deserialize(json, info);
            return JsonSerializer.Serialize(value, info);
        }
        catch (JsonException exception)
        {
            return exception.GetType().Name + ": " + exception.Message;
        }
    }

    static JsonSerializerOptions Web() => new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true
    };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ShouldHonorNumberHandlingOptionsGivenGeneratedCollections(bool writeAsString)
    {
        // Arrange
        const string json = """{"values":["2"],"counts":{"three":"3"},"child":{"count":4}}""";
        var target = Load().GetType("Shop.Orders.NumberCollections", throwOnError: true)!;
        var options = Web();

        if (writeAsString)
            options.NumberHandling |= System.Text.Json.Serialization.JsonNumberHandling.WriteAsString;

        var reflection = new JsonSerializerOptions(options) { TypeInfoResolver = new DefaultJsonTypeInfoResolver() };
        var expected = RoundTrip(json, reflection.GetTypeInfo(target));
        var metadata = PortiaOnly(options).GetTypeInfo(target);

        // Act
        var value = JsonSerializer.Deserialize(json, metadata);

        // Assert
        Assert.Equal(expected, JsonSerializer.Serialize(value, metadata));
    }

    [Theory]
    [InlineData("""{"values":[2],"counts":{"three":3},"child":{"count":"4"}}""", false, "$.child.count")]
    [InlineData("""{"values":["2"],"counts":{"three":3},"child":{"count":4}}""", true, "$.values[0]")]
    public void ShouldRejectQuotedNumberGivenExplicitStrictMetadata(string json, bool strictArray, string path)
    {
        // Arrange
        var target = Load().GetType("Shop.Orders.NumberCollections", throwOnError: true)!;
        var options = new JsonSerializerOptions(Web())
        {
            TypeInfoResolver = PortiaJson.Resolver.WithAddedModifier(info =>
            {
                if (strictArray && info.Type == typeof(int[]))
                    info.NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.Strict;
            })
        };
        var metadata = options.GetTypeInfo(target);

        // Act
        var failure = Record.Exception(() => JsonSerializer.Deserialize(json, metadata));

        // Assert
        Assert.Equal(path, Assert.IsType<JsonException>(failure).Path);
    }
}
