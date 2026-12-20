using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Cntryl.Portia.Consumer;

/// <summary>
///     Valid application code the generators must accept: no diagnostic on it, and generated source that compiles.
///     Each case is a shape a generator once rejected or emitted broken code for.
/// </summary>
public sealed class GeneratorFalsePositiveTests
{
    static readonly CSharpParseOptions FileParseOptions = new(LanguageVersion.Preview);

    [Fact]
    public void ShouldCompileRegistrationNamesGivenKeywordNamespaces()
    {
        // Arrange
        const string source = """
                              using Cntryl.Portia;
                              namespace A.@class
                              {
                                  [RequestRoute("a", "b", "c", "d")][Discriminator("p1", 1)]
                                  [RequestTransport("callable")]
                                  public sealed record Ping : IRequest;
                              }
                              namespace B
                              {
                                  [RequestRoute("a", "b", "c", "e")][Discriminator("p2", 1)]
                                  [RequestTransport("callable")]
                                  public sealed record Ping : IRequest;
                              }
                              """;

        // Act
        var diagnostics = GeneratorCompilation.OutputDiagnostics(source, new PortiaServiceRegistrationGenerator());

        // Assert
        AssertNoCompilerErrors(diagnostics);
    }

    [Fact]
    public void ShouldCompileHttpBindingGivenLargeDecimalDefaults()
    {
        // Arrange
        const string source = """
                              using Cntryl.Portia;
                              using Microsoft.AspNetCore.Routing;
                              [RequestTransport("callable")]
                              public sealed record Quote(decimal Limit = decimal.MaxValue, decimal Floor = decimal.MinValue) : IRequest<string>;
                              public static class Endpoints
                              {
                                  public static void Map(IEndpointRouteBuilder app) => app.MapPortiaGet<Quote, string>("/quotes");
                              }
                              """;

        // Act
        var diagnostics = GeneratorCompilation.OutputDiagnostics(source, new RequestHttpBindingGenerator());

        // Assert
        AssertNoCompilerErrors(diagnostics);
    }

    [Fact]
    public void ShouldReportRequiredMembersGivenRequestWithRequiredProperty()
    {
        // Arrange
        const string source = """
                              using Cntryl.Portia;
                              using Microsoft.AspNetCore.Routing;
                              [RequestTransport("callable")]
                              public sealed class Create : IRequest { public required string Name { get; init; } }
                              public static class Endpoints
                              {
                                  public static void Map(IEndpointRouteBuilder app) => app.MapPortiaPost<Create>("/things");
                              }
                              """;

        // Act
        var diagnostics = GeneratorCompilation.OutputDiagnostics(source, new RequestHttpBindingGenerator());

        // Assert
        AssertNoCompilerErrors(diagnostics);
    }

    [Fact]
    public void ShouldAcceptHttpBindingGivenRecordStructRequest()
    {
        // Arrange
        const string source = """
                              using System;
                              using Cntryl.Portia;
                              using Microsoft.AspNetCore.Routing;
                              [RequestTransport("callable")]
                              public readonly record struct GetThing(Guid Id) : IRequest<string>;
                              public static class Endpoints
                              {
                                  public static void Map(IEndpointRouteBuilder app) => app.MapPortiaGet<GetThing, string>("/things/{id}");
                              }
                              """;

        // Act
        var diagnostics = GeneratorCompilation.OutputDiagnostics(source, new RequestHttpBindingGenerator());

        // Assert
        Assert.DoesNotContain(diagnostics, diagnostic => diagnostic.Id == "PORTIA016");
        AssertNoCompilerErrors(diagnostics);
    }

    [Fact]
    public void ShouldAcceptHttpBindingGivenRegexConstraintContainingQuestionMark()
    {
        // Arrange
        const string source = """
                              using Cntryl.Portia;
                              using Microsoft.AspNetCore.Routing;
                              [RequestTransport("callable")]
                              public sealed record GetCode(string Code) : IRequest<string>;
                              public static class Endpoints
                              {
                                  public static void Map(IEndpointRouteBuilder app) => app.MapPortiaGet<GetCode, string>("/codes/{code:regex(^[a-z]?$)}");
                              }
                              """;

        // Act
        var diagnostics = GeneratorCompilation.OutputDiagnostics(source, new RequestHttpBindingGenerator());

        // Assert
        Assert.DoesNotContain(diagnostics, diagnostic => diagnostic.Id == "PORTIA026");
    }

    [Fact]
    public void ShouldRejectHttpBindingGivenOptionalRouteTokens()
    {
        // Arrange
        const string source = """
                              using Cntryl.Portia;
                              using Microsoft.AspNetCore.Routing;
                              [RequestTransport("callable")]
                              public sealed record GetCode(string Code) : IRequest<string>;
                              public static class Endpoints
                              {
                                  public static void Map(IEndpointRouteBuilder app)
                                  {
                                      app.MapPortiaGet<GetCode, string>("/a/{code?}");
                                      app.MapPortiaGet<GetCode, string>("/b/{code:int?}");
                                  }
                              }
                              """;

        // Act
        var diagnostics = GeneratorCompilation.OutputDiagnostics(source, new RequestHttpBindingGenerator());

        // Assert
        Assert.Equal(2, diagnostics.Count(diagnostic => diagnostic.Id == "PORTIA026"));
    }

    [Fact]
    public void ShouldAcceptDuplicateMappingGivenExclusionThroughLocal()
    {
        // Arrange
        const string source = """
                              using Cntryl.Portia;
                              using Microsoft.AspNetCore.Builder;
                              using Microsoft.AspNetCore.Routing;
                              [RequestTransport("callable")]
                              public sealed record GetA(string Id) : IRequest<string>;
                              public static class Endpoints
                              {
                                  public static void Map(IEndpointRouteBuilder app)
                                  {
                                      var legacy = app.MapPortiaGet<GetA, string>("/legacy/a/{id}");
                                      legacy.ExcludeFromDescription();
                                      app.MapPortiaGet<GetA, string>("/a/{id}");
                                  }
                              }
                              """;

        // Act
        var diagnostics = GeneratorCompilation.OutputDiagnostics(source, new RequestHttpBindingGenerator());

        // Assert
        Assert.DoesNotContain(diagnostics, diagnostic => diagnostic.Id == "PORTIA027");
    }

    [Fact]
    public void ShouldIgnoreDispatchArgumentsGivenAbstractAndOpenGenericRequests()
    {
        // Arrange
        const string source = """
                              using System;
                              using System.Collections.Generic;
                              using System.Security.Claims;
                              using System.Threading.Tasks;
                              using Cntryl.Portia;
                              public static class Dispatch
                              {
                                  // Guid is the real result root and is registered; IRequest<Guid> is not a root.
                                  public static ValueTask<Result<Guid>> Go(IRequestBus bus, IRequest<Guid> request, ClaimsPrincipal actor) =>
                                      bus.SendAsync(request, actor);
                                  public static ValueTask<Result<IReadOnlyList<T>>> Page<T>(IRequestBus bus, IRequest<IReadOnlyList<T>> request, ClaimsPrincipal actor) =>
                                      bus.SendAsync(request, actor);
                              }
                              [System.Text.Json.Serialization.JsonSerializable(typeof(Guid))]
                              internal sealed partial class AppJsonContext : System.Text.Json.Serialization.JsonSerializerContext;
                              """;

        // Act
        var diagnostics = GeneratorCompilation.Diagnostics(source, new PortiaJsonMetadataGenerator());

        // Assert
        Assert.DoesNotContain(diagnostics, diagnostic => diagnostic.Id == "PORTIA025");
    }

    [Fact]
    public void ShouldIgnoreEventGivenFileLocalDeclaration()
    {
        // Arrange
        const string source = """
                              using Cntryl.Portia;
                              [Discriminator("j01", 1)] file sealed record J01 : DomainEvent;
                              internal sealed partial class AppJsonContext : System.Text.Json.Serialization.JsonSerializerContext;
                              """;

        // Act
        var diagnostics = GeneratorCompilation.Diagnostics(source, new PortiaJsonMetadataGenerator());

        // Assert
        Assert.DoesNotContain(diagnostics, diagnostic => diagnostic.Id == "PORTIA025");
    }

    [Fact]
    public void ShouldKnowUpcasterEventGivenEventDeclaredInReferencedFeature()
    {
        // Arrange
        var feature = GeneratorCompilation.Reference("""
                                                     using Cntryl.Portia;
                                                     namespace FeatureOne;
                                                     [Discriminator("f1.created", 2)]
                                                     public sealed record Created : DomainEvent;
                                                     """);

        // Act
        var diagnostics = GeneratorCompilation.Diagnostics("""
                                                           using Cntryl.Portia;
                                                           public sealed class Upcaster : IJsonDomainEventUpcaster
                                                           {
                                                               public string EventName => "f1.created";
                                                               public int FromVersion => 1;
                                                               public System.Text.Json.Nodes.JsonObject Upcast(System.Text.Json.Nodes.JsonObject json) => json;
                                                           }
                                                           """, [feature], new DomainEventCatalogGenerator());

        // Assert
        Assert.DoesNotContain(diagnostics, diagnostic => diagnostic.Id == "PORTIA012");
    }

    [Fact]
    public void ShouldSkipNonTypeMetadataGivenNestedReferencedEvents()
    {
        // Arrange
        const int methods = 4000;
        const string source = """
                              using Cntryl.Portia;
                              using Contracts;
                              [Discriminator("catalog.used", 1)] public sealed record Local : DomainEvent;
                              public sealed class References
                              {
                                  public Container.UsedEvent? Event { get; }
                              }
                              public sealed class Upcaster : IJsonDomainEventUpcaster
                              {
                                  public string EventName => "catalog.upcast";
                                  public int FromVersion => 1;
                                  public System.Text.Json.Nodes.JsonObject Upcast(System.Text.Json.Nodes.JsonObject json) => json;
                              }
                              """;
        var ct = TestContext.Current.CancellationToken;
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Append(typeof(Aggregate).Assembly.Location).Distinct(StringComparer.Ordinal)
            .Select(path => TestReferences.For(path)).ToArray();
        var tree = CSharpSyntaxTree.ParseText(source, FileParseOptions, "References.cs", cancellationToken: ct);
        var options = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary,
            nullableContextOptions: NullableContextOptions.Enable);
        var boundedReference = Reference(0);
        var largeReference = Reference(methods);
        var warmup = Compile(Reference(0));
        var baseline = Compile(boundedReference);
        var large = Compile(largeReference);
        _ = GeneratorCompilation.Allocated(new DomainEventCatalogGenerator(), warmup, ct);
        var baselineBytes = GeneratorCompilation.Allocated(new DomainEventCatalogGenerator(), baseline, ct);

        // Act
        var largeBytes = GeneratorCompilation.Allocated(new DomainEventCatalogGenerator(), large, ct);
        var diagnostics = GeneratorCompilation.Diagnostics(source, [largeReference], new DomainEventCatalogGenerator());

        // Assert
        var perMethod = (largeBytes - baselineBytes) / methods;
        Assert.True(perMethod < 100, $"Each unrelated referenced method cost {perMethod} bytes.");
        _ = Assert.Single(diagnostics, diagnostic => diagnostic.Id == "PORTIA023");
        Assert.DoesNotContain(diagnostics, diagnostic => diagnostic.Id == "PORTIA012");
        GC.KeepAlive(warmup);
        GC.KeepAlive(baseline);

        CSharpCompilation Compile(MetadataReference reference) =>
            CSharpCompilation.Create("EventMetadata", [tree], [.. references, reference], options);

        static MetadataReference Reference(int count) => GeneratorCompilation.Reference("""
            using Cntryl.Portia;
            namespace Contracts;
            public static class Container
            {
                [Discriminator("catalog.used", 1)] public sealed record UsedEvent : DomainEvent;
                [Discriminator("catalog.upcast", 2)] public sealed record UpcastEvent : DomainEvent;
            }
            public static class Unrelated
            {
            """ + string.Concat(Enumerable.Range(0, count).Select(index => $"public static int Method{index}() => 0;\n")) + "}");
    }

    [Theory]
    [InlineData("switch (value) { case UsedEvent: return 1; default: return 0; }")]
    [InlineData("return value switch { UsedEvent => 1, _ => 0 };")]
    [InlineData("_ = UsedEvent.Create(); return 0;")]
    public void ShouldRegisterReferencedEventsGivenNamesOnlyInPatternsOrStaticCalls(string body)
    {
        // Arrange
        var contracts = GeneratorCompilation.Reference("""
                                                       using Cntryl.Portia;
                                                       namespace Contracts;
                                                       [Discriminator("used.event", 1)]
                                                       public sealed record UsedEvent(string Value) : DomainEvent
                                                       {
                                                           public static UsedEvent Create() => new("x");
                                                       }
                                                       """);

        // Act
        var generated = GeneratorCompilation.GeneratedSource($$"""
                                                               using Cntryl.Portia;
                                                               using Contracts;
                                                               using Microsoft.Extensions.DependencyInjection;
                                                               public static class Composition
                                                               {
                                                                   public static void Add(IServiceCollection services) => services.AddPortia();
                                                                   public static int Classify(object value) { {{body}} }
                                                               }
                                                               """, [contracts],
            new RegistrationCallInterceptorGenerator());

        // Assert
        Assert.Contains("Contracts.UsedEvent", generated, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("var made = new UsedEvent(\"x\"); return made.Value.Length;", true)]
    [InlineData("UsedEvent? held = null; return held is null ? 0 : 1;", true)]
    [InlineData("var list = new System.Collections.Generic.List<UsedEvent>(); return list.Count;", true)]
    [InlineData("return ((UsedEvent)value).Value.Length;", true)]
    [InlineData("return value is UsedEvent ? 1 : 0;", true)]
    [InlineData("return value is UsedEvent { Value: \"x\" } ? 1 : 0;", true)]
    [InlineData("return (value as UsedEvent)?.Value.Length ?? 0;", true)]
    [InlineData("return typeof(UsedEvent).Name.Length;", true)]
    [InlineData("return default(UsedEvent) is null ? 0 : 1;", true)]
    [InlineData("System.Func<UsedEvent, int> length = used => used.Value.Length; return length(null!);", true)]
    [InlineData("int Local<T>() => 0; return Local<UsedEvent>();", true)]
    [InlineData("int Local(UsedEvent used) => used.Value.Length; return Local(null!);", true)]
    [InlineData("return new Contracts.UsedEvent(\"x\").Value.Length;", true)]
    [InlineData("int Local<UsedEvent>(UsedEvent used) => 0; return Local(0);", false)]
    [InlineData("return new Shadow.UsedEvent().Size;", false)]
    [InlineData("var UsedEvent = Shadow.Instance; return UsedEvent.Size;", false)]
    [InlineData("return value is UsedEvent used ? used.Value.Length : 0;", true)]
    [InlineData("return value switch { UsedEvent used => used.Value.Length, _ => 0 };", true)]
    [InlineData("foreach (UsedEvent used in new UsedEvent[0]) return 1; return 0;", true)]
    [InlineData("try { return 0; } catch (System.Exception) when (value is UsedEvent) { return 1; }", true)]
    [InlineData("return System.Linq.Enumerable.Count(System.Linq.Enumerable.OfType<UsedEvent>(new object[0]));", true)]
    [InlineData("return nameof(UsedEvent).Length;", false)]
    public void ShouldRegisterReferencedEventsGivenTypeNamedInsideMethodBody(string body, bool referenced)
    {
        // Arrange
        var contracts = GeneratorCompilation.Reference("""
                                                       using Cntryl.Portia;
                                                       namespace Contracts;
                                                       [Discriminator("used.event", 1)]
                                                       public sealed record UsedEvent(string Value) : DomainEvent;
                                                       """);
        var source = $$"""
                       #nullable enable
                       using Cntryl.Portia;
                       using Contracts;
                       using Microsoft.Extensions.DependencyInjection;
                       public static class Shadow
                       {
                           public static readonly UsedEvent Instance = new();
                           public sealed class UsedEvent { public int Size => 0; }
                       }
                       public static class Composition
                       {
                           public static void Add(IServiceCollection services) => services.AddPortia();
                           public static int Classify(object value) { {{body}} }
                       }
                       """;

        // Act
        var registered = GeneratorCompilation.GeneratedSource(source, [contracts],
            new RegistrationCallInterceptorGenerator());
        var cataloged = GeneratorCompilation.Diagnostics(source + """

            [Discriminator("used.event", 1)] public sealed record Clash : DomainEvent;
            """, [contracts], new DomainEventCatalogGenerator());

        // Assert
        Assert.Equal(referenced, registered.Contains("Contracts.UsedEvent", StringComparison.Ordinal));
        Assert.Equal(referenced, cataloged.Any(diagnostic => diagnostic.Id == "PORTIA023"));
    }

    [Theory]
    [InlineData(typeof(RegistrationCallInterceptorGenerator))]
    [InlineData(typeof(DomainEventCatalogGenerator))]
    public void ShouldNotBindMethodBodyGivenReferencedEventNamedInStatement(Type generator)
    {
        // Arrange
        const int statements = 2000;
        var contracts = GeneratorCompilation.Reference("""
                                                       using Cntryl.Portia;
                                                       namespace Contracts;
                                                       [Discriminator("used.event", 1)]
                                                       public sealed record UsedEvent(string Value) : DomainEvent;
                                                       """);
        var options = new CSharpParseOptions(LanguageVersion.Preview);
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Append(typeof(Aggregate).Assembly.Location).Distinct(StringComparer.Ordinal)
            .Select(path => (MetadataReference)TestReferences.For(path)).Append(contracts).ToArray();

        // Compilations share the symbols of their references only while one of them is alive; a collected
        // one would make the next run reload framework metadata inside the measurement.
        var alive = new List<object>();

        long Allocated(string reference)
        {
            var source = "using Contracts;\npublic static class Work {\n" +
                         "public static int Run(System.Collections.Generic.List<string> names, object value) {\n" +
                         "var total = 0;\n" + reference + "\n" + string.Concat(Enumerable.Repeat(
                             "total += System.Math.Max(total, names.Count) + names[0].Length;\n", statements)) +
                         "return total; } }";
            var compilation = CSharpCompilation.Create("Bodies",
                [CSharpSyntaxTree.ParseText(source, options, "Work.cs",
                    cancellationToken: TestContext.Current.CancellationToken)],
                references, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary,
                    nullableContextOptions: NullableContextOptions.Enable));
            alive.Add(compilation);
            return GeneratorCompilation.Allocated((IIncrementalGenerator)Activator.CreateInstance(generator)!,
                compilation, TestContext.Current.CancellationToken);
        }

        _ = Allocated("total += value is UsedEvent ? 1 : 0;");
        var plain = Allocated("total += value is string ? 1 : 0;");

        // Act
        var referencing = Allocated("total += value is UsedEvent ? 1 : 0;");

        // Assert
        // Asking for the type of a name written in a statement binds and flow-analyzes the whole method.
        // A feature project names events in most handler bodies, so discovery bound most of the project.
        var perStatement = (referencing - plain) / statements;
        Assert.True(perStatement < 500, $"One event reference cost {perStatement} bytes per statement in its method.");
        GC.KeepAlive(alive);
    }

    [Theory]
    [InlineData(typeof(RegistrationCallInterceptorGenerator))]
    [InlineData(typeof(DomainEventCatalogGenerator))]
    public void ShouldNotTrackTypeReferencesGivenNamesThatAreNotReferencedEvents(Type generator)
    {
        // Arrange
        const int statements = 4000;
        var contracts = GeneratorCompilation.Reference("""
                                                       using Cntryl.Portia;
                                                       namespace Contracts;
                                                       [Discriminator("used.event", 1)]
                                                       public sealed record UsedEvent(string Value) : DomainEvent;
                                                       """);
        var options = new CSharpParseOptions(LanguageVersion.Preview);
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Append(typeof(Aggregate).Assembly.Location).Distinct(StringComparer.Ordinal)
            .Select(path => (MetadataReference)TestReferences.For(path)).Append(contracts).ToArray();

        // Compilations share the symbols of their references only while one of them is alive; a collected
        // one would make the next run reload framework metadata inside the measurement.
        var alive = new List<object>();

        long Allocated(string type)
        {
            var source = "using System;\nusing Contracts;\npublic static class Work {\n" +
                         "public static long Run(long seed) {\nvar total = seed;\n" + string.Concat(
                             Enumerable.Repeat("total += (" + type + ")total;\n", statements)) +
                         "return total; } }";
            var compilation = CSharpCompilation.Create("References",
                [CSharpSyntaxTree.ParseText(source, options, "Work.cs",
                    cancellationToken: TestContext.Current.CancellationToken)],
                references, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            alive.Add(compilation);
            return GeneratorCompilation.Allocated((IIncrementalGenerator)Activator.CreateInstance(generator)!,
                compilation, TestContext.Current.CancellationToken);
        }

        _ = Allocated("Int64");
        // A keyword type is never a candidate, so it measures the same walk without any tracked reference.
        var keyword = Allocated("long");

        // Act
        var named = Allocated("Int64");

        // Assert
        // Every type reference was a cached pipeline entry, whatever it named: hundreds of megabytes held
        // by each generator for the life of a feature project's compiler.
        var perReference = (named - keyword) / statements;
        Assert.True(perReference < 64, $"Each type reference that names no event cost {perReference} bytes.");
        GC.KeepAlive(alive);
    }

    [Fact]
    public void ShouldNotCrashCatalogGivenUpcasterSplitAcrossFiles()
    {
        // Arrange
        var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
        var compilation = CSharpCompilation.Create("SplitUpcaster",
            [
                CSharpSyntaxTree.ParseText("""
                                           using Cntryl.Portia;
                                           [Discriminator("evt", 2)] public sealed record Evt : DomainEvent;
                                           public sealed partial class Up : IJsonDomainEventUpcaster;
                                           """, parseOptions, "a.cs", cancellationToken: TestContext.Current.CancellationToken),
                CSharpSyntaxTree.ParseText("""
                                           using System.Text.Json.Nodes;
                                           public sealed partial class Up
                                           {
                                               public string EventName => "evt";
                                               public int FromVersion => 1;
                                               public JsonObject Upcast(JsonObject payload) => payload;
                                           }
                                           """, parseOptions, "b.cs", cancellationToken: TestContext.Current.CancellationToken)
            ], ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Append(typeof(Aggregate).Assembly.Location).Append(typeof(PortiaBuilder).Assembly.Location)
            .Distinct(StringComparer.Ordinal).Select(path => TestReferences.For(path)),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        // Act
        var result = CSharpGeneratorDriver.Create([new DomainEventCatalogGenerator().AsSourceGenerator()],
            parseOptions: parseOptions).RunGenerators(compilation, TestContext.Current.CancellationToken).GetRunResult();

        // Assert
        Assert.Null(result.Results.Single().Exception);
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Id == "PORTIA012");
    }

    /// <summary>A JSON context in a file the compiler treats as generated still covers the roots it declares.</summary>
    [Fact]
    public void ShouldCoverRootsGivenJsonContextInGeneratedFile()
    {
        // Arrange
        const string source = """
                              using Cntryl.Portia;
                              namespace App;
                              [Discriminator("created", 1)] public sealed record Created : DomainEvent;
                              """;

        // Act
        var diagnostics = GenerateFiles(new PortiaJsonMetadataGenerator(),
            ("Events.cs", source),
            ("AppJson.g.cs", """
                             // <auto-generated/>
                             using System.Text.Json.Serialization;
                             using Cntryl.Portia;
                             namespace App;
                             [JsonSerializable(typeof(Created))]
                             public partial class AppJson : JsonSerializerContext;
                             """));

        // Assert
        Assert.DoesNotContain(diagnostics, diagnostic => diagnostic.Id == "PORTIA025");
    }

    /// <summary>A component whose first partial part is generated is still checked through its other parts.</summary>
    [Fact]
    public void ShouldCheckComponentGivenGeneratedFirstPart()
    {
        // Arrange
        const string source = """
                              public sealed partial class Handler
                              {
                                  public Handler(System.IServiceProvider services) => _ = services;
                              }
                              """;

        // Act
        var diagnostics = AnalyzeFiles(new ComponentPracticeAnalyzer(),
            ("Handler.designer.cs", source),
            ("Handler.cs", """
                           using System.Threading;
                           using System.Threading.Tasks;
                           using Cntryl.Portia;
                           public sealed record Ping : IRequest;
                           public sealed partial class Handler : IRequestHandler<Ping>
                           {
                               public ValueTask<Result> HandleAsync(IRequestContext<Ping> context, CancellationToken ct) =>
                                   ValueTask.FromResult(Result.Success);
                           }
                           """));

        // Assert
        _ = Assert.Single(diagnostics, diagnostic => diagnostic.Id == "PORTIA101");
    }

    static ImmutableArray<Diagnostic> GenerateFiles(
        IIncrementalGenerator generator,
        params (string Path, string Source)[] files
    ) =>
        CSharpGeneratorDriver.Create([generator.AsSourceGenerator()], parseOptions: FileParseOptions)
            .RunGenerators(CompileFiles(files)).GetRunResult().Diagnostics;

    static ImmutableArray<Diagnostic> AnalyzeFiles(
        DiagnosticAnalyzer analyzer,
        params (string Path, string Source)[] files
    ) =>
        CompileFiles(files).WithAnalyzers([analyzer]).GetAnalyzerDiagnosticsAsync().GetAwaiter().GetResult();

    static CSharpCompilation CompileFiles((string Path, string Source)[] files) =>
        CSharpCompilation.Create("GeneratedFiles",
            files.Select(file => CSharpSyntaxTree.ParseText(file.Source, FileParseOptions, file.Path)),
            ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Append(typeof(Aggregate).Assembly.Location)
            .Distinct(StringComparer.Ordinal).Select(path => TestReferences.For(path)),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

    static void AssertNoCompilerErrors(IReadOnlyList<Diagnostic> diagnostics)
    {
        var errors = diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error
                                                     && diagnostic.Id.StartsWith("CS", StringComparison.Ordinal))
            .ToArray();
        Assert.True(errors.Length == 0, string.Join(Environment.NewLine, errors.Select(error => error.ToString())));
    }
}
