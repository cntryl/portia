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
            public sealed record Query(int Id) : IRequest, ICallable;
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
                              public sealed record Query(int Id) : IRequest, ICallable;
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
                                              public sealed partial class Projection : Projector(null!, EventStreamPattern.ForPattern("events")), IProjectorHandler<Changed>;
                                              """, moveLocation: true);

    [Fact]
    public void ShouldGenerateBoundedDeterministicFilesGivenLargeRequestRegistrations()
    {
        // Arrange
        var declarations = Enumerable.Range(0, 1000).Select(index =>
                $"[RequestRoute(\"*\", \"orders\", \"order\", \"create{index}\")] [Discriminator(\"orders.create{index}\")] public sealed record Create{index} : IRequest, IQueuable;")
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
            .Select(static path => MetadataReference.CreateFromFile(path));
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
    public void ShouldReuseJsonRootEmissionGivenDiagnosticLocationChanges()
    {
        // Arrange
        const string source = """
                              using Cntryl.Portia;
                              using System.Text.Json.Serialization;
                              [PortiaJsonContext]
                              [JsonSerializable(typeof(string))]
                              public partial class ExampleContext : JsonSerializerContext;
                              """;
        var options = new CSharpParseOptions(LanguageVersion.Preview);
        var tree = CSharpSyntaxTree.ParseText(source, options, "Example.cs", cancellationToken: TestContext.Current.CancellationToken);
        var compilation = CSharpCompilation.Create("GeneratorCache", [tree], References(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        GeneratorDriver driver = CSharpGeneratorDriver.Create([new JsonRootMarkerGenerator().AsSourceGenerator()],
            parseOptions: options, driverOptions: new GeneratorDriverOptions(default, true));
        driver = driver.RunGenerators(compilation, TestContext.Current.CancellationToken);
        var moved = CSharpSyntaxTree.ParseText(Environment.NewLine + source, options, "Example.cs", cancellationToken: TestContext.Current.CancellationToken);
        driver = driver.RunGenerators(compilation.ReplaceSyntaxTree(tree, moved), TestContext.Current.CancellationToken);

        // Act
        var outputs = driver.GetRunResult().Results.Single().TrackedSteps["PortiaJsonRootEmission"]
            .SelectMany(step => step.Outputs).ToArray();

        // Assert
        Assert.NotEmpty(outputs);
        Assert.All(outputs,
            output => Assert.True(
                output.Reason is IncrementalStepRunReason.Unchanged or IncrementalStepRunReason.Cached));

        var changedRoot = CSharpSyntaxTree.ParseText(
            (Environment.NewLine + source).Replace("typeof(string)", "typeof(int)", StringComparison.Ordinal),
            options, "Example.cs", cancellationToken: TestContext.Current.CancellationToken);
        driver = driver.RunGenerators(compilation.ReplaceSyntaxTree(tree, changedRoot), TestContext.Current.CancellationToken);
        outputs = driver.GetRunResult().Results.Single().TrackedSteps["PortiaJsonRootEmission"]
            .SelectMany(step => step.Outputs).ToArray();
        Assert.Contains(outputs, output => output.Reason == IncrementalStepRunReason.Modified);
        Assert.Contains("typeof(int)", driver.GetRunResult().GeneratedTrees.Single().ToString(),
            StringComparison.Ordinal);
    }

    [Fact]
    public void ShouldHoldContractMetadataOncePerContextGivenSeveralJsonRoots()
    {
        // Arrange
        const string source = """
                              using Cntryl.Portia;
                              using System.ComponentModel.DataAnnotations;
                              using System.Text.Json.Serialization;
                              public sealed record First([property: Required] string Name);
                              public sealed record Second([property: Required] string Name);
                              public sealed record Third([property: Required] string Name);
                              [PortiaJsonContext]
                              [JsonSerializable(typeof(First))]
                              [JsonSerializable(typeof(Second))]
                              [JsonSerializable(typeof(Third))]
                              public partial class ExampleContext : JsonSerializerContext;
                              """;
        var options = new CSharpParseOptions(LanguageVersion.Preview);
        var tree = CSharpSyntaxTree.ParseText(source, options, "Example.cs",
            cancellationToken: TestContext.Current.CancellationToken);
        var compilation = CSharpCompilation.Create("GeneratorCache", [tree], References(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        GeneratorDriver driver = CSharpGeneratorDriver.Create([new JsonRootMarkerGenerator().AsSourceGenerator()],
            parseOptions: options, driverOptions: new GeneratorDriverOptions(default, true));

        // Act
        driver = driver.RunGenerators(compilation, TestContext.Current.CancellationToken);
        var result = driver.GetRunResult().Results.Single();
        var contexts = result.TrackedSteps["PortiaJsonRootContexts"].SelectMany(step => step.Outputs)
            .Select(output => output.Value).ToArray();
        var emissions = result.TrackedSteps["PortiaJsonRootEmission"].SelectMany(step => step.Outputs)
            .Select(output => output.Value).ToArray();

        // Assert
        // Record equality hashes every string a cache model holds, so a metadata body repeated on each
        // root is hashed once per root: quadratic in the size of a contract project.
        var generated = result.GeneratedSources.Single().SourceText.ToString();
        Assert.Equal(3, generated.Split("PortiaJsonRootAttribute(").Length - 1);
        Assert.Contains("typeof(global::Third)", generated, StringComparison.Ordinal);
        Assert.Equal(1, Assert.Single(contexts.Select(MetadataBodies)));
        Assert.Equal(1, Assert.Single(emissions.Select(MetadataBodies)));
    }

    [Fact]
    public void ShouldEmitEachContextOwnMetadataGivenTwoJsonContextsSharingARoot()
    {
        // Arrange
        const string source = """
                              using Cntryl.Portia;
                              using System.ComponentModel.DataAnnotations;
                              using System.Text.Json.Serialization;
                              public sealed record Shared([property: Required] string Name);
                              public sealed record OnlyFirst([property: Required] string Name);
                              public sealed record OnlySecond([property: Required] string Name);
                              [PortiaJsonContext, JsonSerializable(typeof(Shared)), JsonSerializable(typeof(OnlyFirst))]
                              public partial class FirstContext : JsonSerializerContext;
                              [PortiaJsonContext, JsonSerializable(typeof(OnlySecond)), JsonSerializable(typeof(Shared))]
                              public partial class SecondContext : JsonSerializerContext;
                              """;

        // Act
        var generated = GeneratorCompilation.GeneratedSource(source, new JsonRootMarkerGenerator());

        // Assert
        var roots = generated.Split('\n').Where(line => line.StartsWith("[assembly:", StringComparison.Ordinal))
            .Select(line => line.Split("typeof(")[1].Split(')')[0] + " in " + line.Split("typeof(")[2].Split(')')[0])
            .ToArray();
        Assert.Equal(
        [
            "global::OnlyFirst in global::FirstContext", "global::OnlySecond in global::SecondContext",
            "global::Shared in global::FirstContext", "global::Shared in global::SecondContext"
        ], roots);
        var factories = generated.Split("public static class PortiaJsonContextFactory_").Skip(1).ToArray();
        Assert.Equal(2, factories.Length);
        Assert.Contains("new global::FirstContext(options)", factories[0], StringComparison.Ordinal);
        Assert.Contains("typeof(global::OnlyFirst)", factories[0], StringComparison.Ordinal);
        Assert.DoesNotContain("typeof(global::OnlySecond)", factories[0], StringComparison.Ordinal);
        Assert.Contains("new global::SecondContext(options)", factories[1], StringComparison.Ordinal);
        Assert.Contains("typeof(global::OnlySecond)", factories[1], StringComparison.Ordinal);
        Assert.DoesNotContain("typeof(global::OnlyFirst)", factories[1], StringComparison.Ordinal);
    }

    // How many string slots reachable from a cache model hold generated contract metadata.
    static int MetadataBodies(object? model)
    {
        switch (model)
        {
            case null:
                return 0;
            case string text:
                return text.Contains("PortiaContractMetadata(", StringComparison.Ordinal) ? 1 : 0;
            case System.Collections.IEnumerable items:
                return items.Cast<object?>().Sum(MetadataBodies);
        }

        return model.GetType().Assembly != typeof(JsonRootMarkerGenerator).Assembly
            ? 0
            : model.GetType().GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                .Sum(field => MetadataBodies(field.GetValue(model)));
    }

    [Fact]
    public void ShouldReuseJsonRootEmissionGivenRootAttributeReorderingWhenSemanticRootsChange()
    {
        // Arrange
        const string original = """
                                using Cntryl.Portia;
                                using System.Text.Json.Serialization;
                                [PortiaJsonContext]
                                [JsonSerializable(typeof(string))]
                                [JsonSerializable(typeof(int))]
                                public partial class ExampleContext : JsonSerializerContext;
                                """;
        const string reordered = """
                                 using Cntryl.Portia;
                                 using System.Text.Json.Serialization;
                                 [PortiaJsonContext]
                                 [JsonSerializable(typeof(int))]
                                 [JsonSerializable(typeof(string))]
                                 public partial class ExampleContext : JsonSerializerContext;
                                 """;
        const string changed = """
                               using Cntryl.Portia;
                               using System.Text.Json.Serialization;
                               [PortiaJsonContext]
                               [JsonSerializable(typeof(decimal))]
                               [JsonSerializable(typeof(string))]
                               public partial class ExampleContext : JsonSerializerContext;
                               """;
        var options = new CSharpParseOptions(LanguageVersion.Preview);
        var tree = CSharpSyntaxTree.ParseText(original, options, "Example.cs",
            cancellationToken: TestContext.Current.CancellationToken);
        var compilation = CSharpCompilation.Create("GeneratorCache", [tree], References(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [new JsonRootMarkerGenerator().AsSourceGenerator()], parseOptions: options,
            driverOptions: new GeneratorDriverOptions(default, true));
        driver = driver.RunGenerators(compilation, TestContext.Current.CancellationToken);

        // Act
        var reorderedTree = CSharpSyntaxTree.ParseText(reordered, options, "Example.cs",
            cancellationToken: TestContext.Current.CancellationToken);
        driver = driver.RunGenerators(compilation.ReplaceSyntaxTree(tree, reorderedTree),
            TestContext.Current.CancellationToken);
        var reorderReasons = driver.GetRunResult().Results.Single().TrackedSteps["PortiaJsonRootEmission"]
            .SelectMany(step => step.Outputs).Select(output => output.Reason).ToArray();
        var changedTree = CSharpSyntaxTree.ParseText(changed, options, "Example.cs",
            cancellationToken: TestContext.Current.CancellationToken);
        driver = driver.RunGenerators(compilation.ReplaceSyntaxTree(tree, changedTree),
            TestContext.Current.CancellationToken);
        var changeReasons = driver.GetRunResult().Results.Single().TrackedSteps["PortiaJsonRootEmission"]
            .SelectMany(step => step.Outputs).Select(output => output.Reason).ToArray();

        // Assert
        Assert.NotEmpty(reorderReasons);
        Assert.All(reorderReasons, reason =>
            Assert.True(reason is IncrementalStepRunReason.Cached or IncrementalStepRunReason.Unchanged,
                $"Semantically equivalent roots were {reason} after attribute reordering."));
        Assert.Contains(IncrementalStepRunReason.Modified, changeReasons);
    }

    [Fact]
    public void ShouldKeepPortableGeneratorModelsCachedGivenChangedSuppressionState()
    {
        // Arrange
        const string request = """
                               using Cntryl.Portia;
                               [RequestRoute("*", "orders", "order", "create")]
                               [Discriminator("orders.create")]
                               public sealed record CreateOrder : IRequest, IQueuable;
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
                              public sealed record GetOrder(int Id) : IRequest, ICallable;
                              public static class Endpoints
                              {
                                  public static void Map(IEndpointRouteBuilder app) => app.MapPortiaGet<GetOrder>("/orders/{id}");
                              }
                              """;

        const string jsonRoot = """
                                using Cntryl.Portia;
                                using System.Text.Json.Serialization;
                                [PortiaJsonContext]
                                [JsonSerializable(typeof(string))]
                                public partial class ExampleContext : JsonSerializerContext;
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
            AssertCachedAfterUnrelatedPragmaEdit(new JsonRootMarkerGenerator(), "PortiaJsonRootContexts", jsonRoot);
        });

        // Assert
        Assert.Null(failure);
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
        .Append(typeof(Cntryl.Portia.Testing.RequestScenario).Assembly.Location)
        .Distinct(StringComparer.Ordinal)
        .Select(static path => MetadataReference.CreateFromFile(path));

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
