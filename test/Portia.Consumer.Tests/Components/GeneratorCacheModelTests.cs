using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;

namespace Cntryl.Portia.Consumer;

public sealed class GeneratorCacheModelTests
{
    [Fact]
    public void ShouldReuseHttpBindingShapesGivenUnrelatedPragmaEditMovingLocations() =>
        AssertCachedAfterUnrelatedPragmaEdit(new RequestHttpBindingGenerator(), "PortiaHttpBindingShapes", """
            using Cntryl.Portia;
            using Microsoft.AspNetCore.Routing;
            [RequestTransport("callable")]
            public sealed record Query(int Id) : IRequest;
            public static class Endpoints {
                public static void Map(IEndpointRouteBuilder app) => app.MapPortiaGet<Query>("/query/{id}");
            }
            """, moveLocation: true);

    [Fact]
    public void ShouldShareHttpImplementationsByShapeGivenCallSitesAtDifferentLocations()
    {
        // Arrange
        const string source = """
                              using Cntryl.Portia;
                              using Microsoft.AspNetCore.Routing;
                              using Microsoft.AspNetCore.Builder;
                              using Microsoft.AspNetCore.Http;
                              [RequestTransport("callable")]
                              public sealed record Query(int Id) : IRequest;
                              public static class First {
                                  public static void Map(IEndpointRouteBuilder app) {
                                      app.MapPortiaGet<Query>("/first/{id}").ExcludeFromDescription();
                                      app.MapPortiaGet<Query>("/query").ExcludeFromDescription();
                                  }
                              }
                              public static class Second {
                                  public static void Map(IEndpointRouteBuilder app) => app.MapPortiaGet<Query>("/second/{id}");
                              }
                              """;

        // Act
        var options = new CSharpParseOptions(LanguageVersion.Preview).WithFeatures(
            [new KeyValuePair<string, string>("InterceptorsNamespaces", "Cntryl.Portia.Generated")]);

        // Assert
        Dictionary<string, string> Generate(string text)
        {
            var compilation = CSharpCompilation.Create("HttpSharing", [CSharpSyntaxTree.ParseText(text, options)],
                References(), new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            GeneratorDriver driver =
                CSharpGeneratorDriver.Create([new RequestHttpBindingGenerator().AsSourceGenerator()],
                    parseOptions: options);
            driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var generated, out var diagnostics);
            Assert.DoesNotContain(diagnostics.Concat(generated.GetDiagnostics()),
                diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
            return driver.GetRunResult().Results.Single().GeneratedSources.ToDictionary(item => item.HintName,
                item => item.SourceText.ToString(), StringComparer.Ordinal);
        }

        var original = Generate(source);
        var moved = Generate("\n\n" + source);
        var implementations = original
            .Where(file => file.Key.StartsWith("PortiaHttpBinding.", StringComparison.Ordinal)).ToArray();
        Assert.Single(implementations);
        Assert.Equal(2,
            implementations.Sum(file => file.Value.Split("internal static class PortiaHttpBinding_").Length - 1));
        Assert.Equal(2,
            original.Count(file => file.Key.StartsWith("PortiaHttpInterceptors.", StringComparison.Ordinal)));
        Assert.All(implementations, file => Assert.Equal(file.Value, moved[file.Key]));
        Assert.Equal(3,
            original.Values.Sum(text =>
                text.Split("[global::System.Runtime.CompilerServices.InterceptsLocation(").Length - 1));
    }

    [Fact]
    public void ShouldReuseProcessorImplementationGivenUnrelatedPragmaEditMovingLocations() =>
        AssertCachedAfterUnrelatedPragmaEdit(new ProjectorReactorEventDispatcherGenerator(),
            "PortiaProcessorImplementations", """
                                              using Cntryl.Portia;
                                              public sealed record Changed : DomainEvent;
                                              public sealed partial class Projection : IProjectorHandler<Changed>;
                                              """, moveLocation: true);

    [Fact]
    public void ShouldGenerateBoundedDeterministicFilesGivenLargeRequestRegistrations()
    {
        // Arrange
        var declarations = Enumerable.Range(0, 1000).Select(index =>
                $"[RequestRoute(\"*\", \"orders\", \"order\", \"create{index}\")] [Discriminator(\"orders.create{index}\")] [RequestTransport(\"queue\")] public sealed record Create{index} : IRequest;")
            .ToArray();

        // Act
        var options = new CSharpParseOptions(LanguageVersion.Preview);

        // Assert
        Dictionary<string, string> Generate(IEnumerable<string> items)
        {
            var tree = CSharpSyntaxTree.ParseText("using Cntryl.Portia;\n" + string.Join("\n", items), options);
            var compilation = CSharpCompilation.Create("BoundedRegistrations", [tree], References(),
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            GeneratorDriver driver = CSharpGeneratorDriver.Create(
                [new PortiaServiceRegistrationGenerator().AsSourceGenerator()], parseOptions: options);
            var result = driver.RunGenerators(compilation).GetRunResult();
            Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
            return result.Results.Single().GeneratedSources.ToDictionary(source => source.HintName,
                source => source.SourceText.ToString(), StringComparer.Ordinal);
        }

        var original = Generate(declarations);
        var reordered = Generate(declarations.Reverse());
        Assert.True(original.Count > 1);
        Assert.Equal(1000,
            original.Values.Sum(source =>
                source.Split("public static global::Cntryl.Portia.PortiaBuilder ").Length - 1));
        Assert.All(original, file =>
        {
            Assert.InRange(file.Value.Split("public static global::Cntryl.Portia.PortiaBuilder ").Length - 1, 1, 128);
            Assert.Equal(file.Value, reordered[file.Key]);
        });
    }

    [Fact]
    public void ShouldNotRetainCompilerObjectsGivenIncrementalGeneratorCacheModels()
    {
        // Arrange
        var assemblies = new[]
            { typeof(DomainEventCatalogGenerator).Assembly, typeof(RequestHttpBindingGenerator).Assembly };
        Assert.Equal(2, assemblies.Distinct().Count());

        // Act
        var generators = assemblies.SelectMany(assembly => assembly.GetTypes())
            .Where(type => typeof(IIncrementalGenerator).IsAssignableFrom(type) && !type.IsAbstract)
            .ToArray();
        var cacheModels = generators
            .SelectMany(static type => type.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic))
            .Where(static type => !type.IsDefined(typeof(CompilerGeneratedAttribute), false))
            .ToArray();
        var fields = cacheModels.SelectMany(static type => type.GetFields(
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)).ToArray();

        // Assert
        Assert.All(assemblies, assembly => Assert.Contains(generators, generator => generator.Assembly == assembly));
        Assert.NotEmpty(generators);
        Assert.NotEmpty(cacheModels);
        Assert.NotEmpty(fields);
        Assert.All(fields, field =>
            Assert.False(ContainsCompilerRoot(field.FieldType),
                $"{field.DeclaringType!.Name}.{field.Name} retains {field.FieldType}."));
    }

    [Theory]
    [InlineData(typeof(IReadOnlyList<Dictionary<string, ISymbol>>))]
    [InlineData(typeof((string, SyntaxNode[])))]
    public void ShouldDetectCompilerRootGivenNestedCompilerObjectType(Type type) =>
        Assert.True(ContainsCompilerRoot(type));

    [Fact]
    public void ShouldReuseCatalogCodeGenerationGivenDiagnosticLocationChanges()
    {
        // Arrange
        const string source = """
                              using Cntryl.Portia;

                              [Discriminator("cache.event", 1)]
                              public sealed record CacheEvent : DomainEvent;
                              """;
        var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Append(typeof(Aggregate).Assembly.Location)
            .Distinct(StringComparer.Ordinal)
            .Select(static path => TestReferences.For(path));
        var originalTree = CSharpSyntaxTree.ParseText(source, parseOptions, "CacheEvent.cs", cancellationToken: TestContext.Current.CancellationToken);
        var compilation = CSharpCompilation.Create("GeneratorCache",
            [originalTree], references, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [new DomainEventCatalogGenerator().AsSourceGenerator()],
            parseOptions: parseOptions,
            driverOptions: new GeneratorDriverOptions(default, true));
        driver = driver.RunGenerators(compilation, TestContext.Current.CancellationToken);

        var movedTree = CSharpSyntaxTree.ParseText(Environment.NewLine + source, parseOptions, "CacheEvent.cs", cancellationToken: TestContext.Current.CancellationToken);
        driver = driver.RunGenerators(compilation.ReplaceSyntaxTree(originalTree, movedTree), TestContext.Current.CancellationToken);

        var steps = driver.GetRunResult().Results.Single()
            .TrackedSteps["DomainEventCatalogRegistrations"];

        // Act
        var reasons = steps.SelectMany(static step => step.Outputs)
            .Select(static output => output.Reason).ToArray();

        // Assert
        Assert.NotEmpty(reasons);
        Assert.All(reasons, reason => Assert.Equal(IncrementalStepRunReason.Cached, reason));
    }

    [Fact]
    public void ShouldCacheEventDiscriminatorDiagnosticsGivenAnUnrelatedBodyEdit()
    {
        // Arrange
        const string source = """
            using Cntryl.Portia;
            [Discriminator("cache.same", 1)] public sealed record First : DomainEvent;
            [Discriminator("cache.same", 1)] public sealed record Second : DomainEvent;
            """;
        var ct = TestContext.Current.CancellationToken;
        var options = new CSharpParseOptions(LanguageVersion.Preview);
        var edit = CSharpSyntaxTree.ParseText("static class Edit { static int Value() => 0; }", options,
            "Edit.cs", cancellationToken: ct);
        var compilation = CSharpCompilation.Create("EventCatalogCache",
            [CSharpSyntaxTree.ParseText(source, options, "Events.cs", cancellationToken: ct), edit],
            References(), new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        GeneratorDriver baseline = CSharpGeneratorDriver.Create(
            [new DomainEventCatalogGenerator().AsSourceGenerator()], parseOptions: options,
            driverOptions: new GeneratorDriverOptions(default, true));
        baseline = baseline.RunGenerators(compilation, ct);
        var updated = edit.WithChangedText(SourceText.From("static class Edit { static int Value() => 1; }"));

        // Act
        var result = baseline.RunGenerators(compilation.ReplaceSyntaxTree(edit, updated), ct).GetRunResult();

        // Assert
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Id == "PORTIA023");
        var steps = result.Results.Single().TrackedSteps["PortiaEventDiscriminatorDiagnostics"];
        Assert.NotEmpty(steps);
        Assert.All(steps.SelectMany(step => step.Outputs), output =>
            Assert.Equal(IncrementalStepRunReason.Cached, output.Reason));
    }

    [Fact]
    public void ShouldKeepPortableGeneratorModelsCachedGivenChangedSuppressionState()
    {
        // Arrange
        const string request = """
                               using Cntryl.Portia;
                               [RequestRoute("*", "orders", "order", "create")]
                               [Discriminator("orders.create")]
                               [RequestTransport("queue")]
                               public sealed record CreateOrder : IRequest;
                               """;
        const string registration = """
                                    using Cntryl.Portia;
                                    using Microsoft.Extensions.DependencyInjection;
                                    public static class Composition
                                    {
                                        public static PortiaBuilder Compose(IServiceCollection services) => services.AddPortia();
                                    }
                                    """;
        const string source = """
                              using Cntryl.Portia;
                              using Microsoft.AspNetCore.Routing;
                              [RequestTransport("callable")]
                              public sealed record GetOrder(int Id) : IRequest;
                              public static class Endpoints
                              {
                                  public static void Map(IEndpointRouteBuilder app) => app.MapPortiaGet<GetOrder>("/orders/{id}");
                              }
                              """;

        const string jsonRoot = """
                                using Cntryl.Portia;
                                using System.Text.Json.Serialization;
                                public sealed record Example(string Name);
                                """;

        // Act
        var failure = Record.Exception(() =>
        {
            AssertCachedAfterUnrelatedPragmaEdit(
                new PortiaServiceRegistrationGenerator(), "PortiaRequestTransports", request);
            AssertModifiedAfterUnrelatedPragmaEdit(
                new RegistrationCallInterceptorGenerator(), "PortiaRegistrationCalls", registration);
            AssertModifiedAfterUnrelatedPragmaEdit(
                new RequestHttpBindingGenerator(), "PortiaHttpBindings", source);
            AssertCachedAfterUnrelatedPragmaEdit(new PortiaJsonMetadataGenerator(), "PortiaJsonDeclarations", jsonRoot);
        });

        // Assert
        Assert.Null(failure);
    }

    /// <summary>Editing one contract regenerates its namespace's metadata only; every other file stays cached.</summary>
    [Fact]
    public void ShouldRegenerateOnlyChangedNamespaceGivenOneContractEdit()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
        var orders = CSharpSyntaxTree.ParseText("namespace Shop.Orders; public sealed record Order(string Id, int Lines);", parseOptions, "Order.cs", cancellationToken: ct);
        var billing = CSharpSyntaxTree.ParseText("namespace Shop.Billing; public sealed record Invoice(string Id, decimal Total);", parseOptions, "Invoice.cs", cancellationToken: ct);
        var compilation = CSharpCompilation.Create("GeneratorCache", [orders, billing], References(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        GeneratorDriver driver = CSharpGeneratorDriver.Create([new PortiaJsonMetadataGenerator().AsSourceGenerator()],
            parseOptions: parseOptions, driverOptions: new GeneratorDriverOptions(default, true));
        driver = driver.RunGenerators(compilation, ct);
        var edited = orders.WithChangedText(SourceText.From("namespace Shop.Orders; public sealed record Order(string Id, int Lines, string? Note);"));

        // Act
        driver = driver.RunGenerators(compilation.ReplaceSyntaxTree(orders, edited), ct);

        // Assert
        var files = driver.GetRunResult().Results.Single().TrackedSteps["PortiaJsonFiles"]
            .SelectMany(static step => step.Outputs)
            .Select(static output => (File: (string?)output.Value.GetType().GetProperty("Group")!.GetValue(output.Value), output.Reason))
            .ToArray();
        Assert.Contains(("Shop.Orders", IncrementalStepRunReason.Modified), files);
        Assert.Contains(files, file => file.File == "Shop.Billing" &&
                                       file.Reason is IncrementalStepRunReason.Cached or IncrementalStepRunReason.Unchanged);
    }

    static void AssertCachedAfterUnrelatedPragmaEdit(
        IIncrementalGenerator generator,
        string trackingName,
        string body,
        bool moveLocation = false
    )
    {
        const string pragma = "#pragma warning disable PORTIA020";
        var comment = "//" + new string(' ', pragma.Length - 2);
        Assert.Equal(comment.Length, pragma.Length);
        var original = comment + Environment.NewLine + body;
        var edited = moveLocation ? "\n\n" + body : pragma + Environment.NewLine + body;
        var parseOptions = new CSharpParseOptions(LanguageVersion.Preview).WithFeatures(
            [new KeyValuePair<string, string>("InterceptorsNamespaces", "Cntryl.Portia.Generated")]);
        var tree = CSharpSyntaxTree.ParseText(original, parseOptions, "CacheScenario.cs");
        var compilation = CSharpCompilation.Create("GeneratorCache",
            [tree], References(), new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [generator.AsSourceGenerator()], parseOptions: parseOptions,
            driverOptions: new GeneratorDriverOptions(default, true));

        driver = driver.RunGenerators(compilation);
        var editedTree = tree.WithChangedText(SourceText.From(edited));
        driver = driver.RunGenerators(compilation.ReplaceSyntaxTree(tree, editedTree));

        var outputs = driver.GetRunResult().Results.Single().TrackedSteps[trackingName]
            .SelectMany(static step => step.Outputs).ToArray();
        var reasons = outputs.Select(static output => output.Reason).ToArray();
        Assert.NotEmpty(reasons);
        Assert.All(reasons, reason => Assert.True(
            reason is IncrementalStepRunReason.Cached or IncrementalStepRunReason.Unchanged,
            $"{trackingName} was {reason} after an unrelated equal-width pragma edit."));
    }

    static void AssertModifiedAfterUnrelatedPragmaEdit(
        IIncrementalGenerator generator,
        string trackingName,
        string body
    )
    {
        const string pragma = "#pragma warning disable PORTIA020";
        var comment = "//" + new string(' ', pragma.Length - 2);
        var original = comment + Environment.NewLine + body;
        var edited = pragma + Environment.NewLine + body;
        var parseOptions = new CSharpParseOptions(LanguageVersion.Preview).WithFeatures(
            [new KeyValuePair<string, string>("InterceptorsNamespaces", "Cntryl.Portia.Generated")]);
        var tree = CSharpSyntaxTree.ParseText(original, parseOptions, "CacheScenario.cs");
        var compilation = CSharpCompilation.Create("GeneratorCache",
            [tree], References(), new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [generator.AsSourceGenerator()], parseOptions: parseOptions,
            driverOptions: new GeneratorDriverOptions(default, true));

        driver = driver.RunGenerators(compilation);
        var editedTree = tree.WithChangedText(SourceText.From(edited));
        driver = driver.RunGenerators(compilation.ReplaceSyntaxTree(tree, editedTree));

        var reasons = driver.GetRunResult().Results.Single().TrackedSteps[trackingName]
            .SelectMany(static step => step.Outputs).Select(static output => output.Reason).ToArray();
        Assert.NotEmpty(reasons);
        Assert.All(reasons, reason => Assert.Equal(IncrementalStepRunReason.Modified, reason));
    }

    static IEnumerable<MetadataReference> References() =>
        ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
        .Append(typeof(Aggregate).Assembly.Location)
        .Append(typeof(PortiaBuilder).Assembly.Location)
        .Append(typeof(PortiaHttpBinding).Assembly.Location)
        .Append(typeof(Cntryl.Portia.Testing.ApplicationFixture).Assembly.Location)
        .Distinct(StringComparer.Ordinal)
        .Select(static path => TestReferences.For(path));

    static bool ContainsCompilerRoot(Type type) => ContainsCompilerRoot(type, []);

    static bool ContainsCompilerRoot(Type type, HashSet<Type> visited)
    {
        if (typeof(ISymbol).IsAssignableFrom(type)
            || typeof(SyntaxNode).IsAssignableFrom(type)
            || typeof(SemanticModel).IsAssignableFrom(type)
            || typeof(Compilation).IsAssignableFrom(type)
            || typeof(Diagnostic).IsAssignableFrom(type)
            || typeof(Location).IsAssignableFrom(type))
        {
            return true;
        }

        if (type.HasElementType && type.GetElementType() is { } elementType)
            return ContainsCompilerRoot(elementType, visited);

        if (type.IsGenericType && type.GetGenericArguments().Any(argument => ContainsCompilerRoot(argument, visited)))
            return true;

        return visited.Add(type)
               && (type.Assembly == typeof(DomainEventCatalogGenerator).Assembly
                   || type.Assembly == typeof(RequestHttpBindingGenerator).Assembly)
               && type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                   .Any(field => ContainsCompilerRoot(field.FieldType, visited));
    }
}
