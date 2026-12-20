using System.Collections.Immutable;
using System.Globalization;
using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Cntryl.Portia.Consumer;

/// <summary>
///     A large application splits Core into layer projects named <c>{App}.Core.{Layer}</c>. Each layer keeps the Core
///     layout and root namespace, and the hosts compose every layer.
/// </summary>
public sealed class LayeredCoreAnalyzerTests
{
    const string SystemHandler = """
                                 using Cntryl.Portia;
                                 using System.Threading;
                                 using System.Threading.Tasks;
                                 namespace Shop.Core.Features.Invoices;
                                 [Discriminator("invoices.refresh", 1)]
                                 public sealed record Refresh : IRequest;
                                 public sealed class RefreshHandler : IRequestHandler<Refresh>
                                 {
                                     public ValueTask<Result> HandleAsync(
                                         IRequestContext<Refresh> context, CancellationToken ct) => default;
                                 }
                                 public static class InvoicesPortiaExtensions
                                 {
                                     public static void Add(PortiaBuilder builder) =>
                                         builder.AddRequestActorPolicy<Refresh>(RequestActorPolicy.System)
                                             .AddRequestHandler<RefreshHandler>();
                                 }
                                 """;

    [Theory]
    [InlineData("Shop.Core.Billing")]
    [InlineData("Shop.Core.Billing.Reporting")]
    public void ShouldApplyCoreRulesGivenLayerNamedAfterCore(string project)
    {
        // Arrange
        (string, string)[] files =
        [
            ("Features/Invoices/Values/Amount.cs", "namespace Shop.Core.Features.Invoices.Values; public sealed record Amount(decimal Value);"),
            ("Misc/Helper.cs", "namespace Shop.Core.Misc; public static class Helper;")
        ];

        // Act
        var diagnostics = ApplicationAnalyzerCompilation.Analyze(project, new ApplicationStructureAnalyzer(), files,
            rootNamespace: "Shop.Core");

        // Assert
        Assert.DoesNotContain(diagnostics, item => item.Id == "PORTIA213");
        var misplaced = Assert.Single(diagnostics, item => item.Id == "PORTIA203");
        Assert.Contains("Helper.cs", misplaced.GetMessage(CultureInfo.InvariantCulture), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Contoso.Core.Api")]
    [InlineData("Contoso.Core.Worker")]
    [InlineData("Contoso.Core.Mcp")]
    [InlineData("Contoso.Core.Host")]
    public void ShouldKeepHostRoleGivenApplicationNamedWithCore(string project)
    {
        // Arrange
        (string, string)[] files =
        [
            ("Endpoints/OrderEndpoints.cs", $"namespace {project}.Endpoints; public static class OrderEndpoints;")
        ];

        // Act
        var diagnostics = ApplicationAnalyzerCompilation.Analyze(project, new ApplicationStructureAnalyzer(), files);

        // Assert
        Assert.Empty(diagnostics);
    }

    [Fact]
    public void ShouldTrackRegistrationsGivenLayerNamedAfterCore()
    {
        // Arrange
        (string, string)[] files = [("Features/Invoices/InvoicesPortiaExtensions.cs", SystemHandler)];

        // Act
        var diagnostics = ApplicationAnalyzerCompilation.Analyze("Shop.Core.Billing", [new ApplicationBoundaryAnalyzer(), new ApplicationLayoutBoundaryAnalyzer()],
            files, rootNamespace: "Shop.Core", assemblyName: "Example.Shop.Core.Billing");

        // Assert
        Assert.DoesNotContain(diagnostics, item => item.Id == "PORTIA214");
    }

    [Fact]
    public void ShouldKeepExplicitRoleGivenLayerNamedAfterCore()
    {
        // Arrange
        (string, string)[] files = [("Misc/Helper.cs", "namespace Shop.Core.Misc; public static class Helper;")];

        // Act
        var diagnostics = ApplicationAnalyzerCompilation.Analyze("Shop.Core.Billing", new ApplicationStructureAnalyzer(),
            files, rootNamespace: "Shop.Core", projectRole: "Shared");

        // Assert
        Assert.DoesNotContain(diagnostics, item => item.Id is "PORTIA203" or "PORTIA213");
    }

    [Theory]
    [InlineData("Shop.Core.Testing")]
    [InlineData("Shop.Core.Billing.Tests")]
    [InlineData("Shop.Core.Tests")]
    public void ShouldTreatProjectAsTestsGivenTestsOrTestingSuffix(string project)
    {
        // Arrange
        (string, string)[] files =
        [
            ("Fakes/InMemoryInvoices.cs", $"namespace {project}.Fakes; public sealed class InMemoryInvoices;")
        ];

        // Act
        var diagnostics = ApplicationAnalyzerCompilation.Analyze(project, new ApplicationStructureAnalyzer(), files);

        // Assert
        Assert.Empty(diagnostics);
    }

    [Fact]
    public void ShouldAcceptHostingFolderGivenLayerProject()
    {
        // Arrange
        (string, string)[] files =
        [
            ("Hosting/BillingHostingExtensions.cs",
                "namespace Shop.Core.Hosting; public static class BillingHostingExtensions { public static void AddShopBilling(this object services) { } }"),
            ("Hosting/BillingSchemaStartup.cs", "namespace Shop.Core.Hosting; public sealed class BillingSchemaStartup;"),
            ("Hosting/Development/InMemoryInvoiceStore.cs",
                "namespace Shop.Core.Hosting.Development; public sealed class InMemoryInvoiceStore;")
        ];

        // Act
        var diagnostics = ApplicationAnalyzerCompilation.Analyze("Shop.Core.Billing", new ApplicationStructureAnalyzer(),
            files, rootNamespace: "Shop.Core");

        // Assert
        Assert.Empty(diagnostics);
    }

    [Theory]
    [InlineData("Example.Shop.Common", false)]
    [InlineData("Example.Shop.Core", false)]
    [InlineData("Example.Shop.Core.Lending", false)]
    [InlineData("Example.Shop.Billing.Abstractions", false)]
    [InlineData("Example.Shop.Api", true)]
    [InlineData("Example.Shop.Worker", true)]
    [InlineData("Example.Shop.Shared", true)]
    [InlineData("Portia.Fitz", true)]
    public void ShouldEnforceCoreBoundaryGivenLayerReference(string dependency, bool forbidden)
    {
        // Arrange
        var reference = GeneratorCompilation.ReferenceNamed(dependency, "public class Dependency;");
        (string, string)[] files =
            [("Features/Invoices/Values/Amount.cs", "namespace Shop.Core.Features.Invoices.Values; public sealed record Amount;")];

        // Act
        var diagnostics = ApplicationAnalyzerCompilation.Analyze("Shop.Core.Billing", [new ApplicationBoundaryAnalyzer(), new ApplicationLayoutBoundaryAnalyzer()],
            files, rootNamespace: "Shop.Core", assemblyName: "Example.Shop.Core.Billing", references: [reference]);

        // Assert
        Assert.Equal(forbidden ? 1 : 0, diagnostics.Count(item => item.Id == "PORTIA206"));
    }

    [Theory]
    [InlineData("services.AddShopBilling();", false)]
    [InlineData("BillingHostingExtensions.AddShopBilling(services);", false)]
    [InlineData("services.AddShopBillingSchema();", false)]
    [InlineData("System.Func<object, object> add = BillingHostingExtensions.AddShopBilling; add(services);", false)]
    [InlineData("", true)]
    public void ShouldRequireLayerHostingGivenHostReferencingLayer(string call, bool reported)
    {
        // Arrange
        var layer = Layer("Example.Shop.Core.Billing", "Invoices", """
            namespace Shop.Core.Hosting
            {
                public static class BillingHostingExtensions
                {
                    public static object AddShopBilling(this object services) => services;
                    public static object AddShopBillingSchema(this object services) => services;
                }
            }
            """);
        var source = $$"""
                       using Shop.Core.Hosting;
                       namespace Shop.Api;
                       public static class Composition
                       {
                           public static void Compose(object services) { {{call}} }
                       }
                       """;

        // Act
        var diagnostics = ApplicationAnalyzerCompilation.Analyze("Shop.Api", [new ApplicationBoundaryAnalyzer(), new ApplicationLayoutBoundaryAnalyzer()],
            [("Composition.cs", source)], assemblyName: "Example.Shop.Api", references: [layer]);

        // Assert
        var missing = diagnostics.Where(item => item.Id == "PORTIA215").ToArray();
        Assert.Equal(reported ? 1 : 0, missing.Length);
        Assert.All(missing, item => Assert.Contains("Example.Shop.Core.Billing", item.GetMessage(CultureInfo.InvariantCulture),
            StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("Shop.Worker")]
    [InlineData("Shop.Mcp")]
    public void ShouldReportEachUncomposedLayerGivenHostReferencingSeveral(string host)
    {
        // Arrange
        var composed = Layer("Example.Shop.Core", "Accounts", """
            namespace Shop.Core.Hosting
            {
                public static class AccessHostingExtensions { public static object AddShopAccess(this object services) => services; }
            }
            """);
        var forgotten = Layer("Example.Shop.Core.Billing", "Invoices", """
            namespace Shop.Core.Hosting
            {
                public static class BillingHostingExtensions { public static object AddShopBilling(this object services) => services; }
            }
            """);
        var library = GeneratorCompilation.ReferenceNamed("Example.Shop.Core.Clock",
            "namespace Shop.Core.Clock { public static class SystemClock { } }");
        var source = $$"""
                       using Shop.Core.Hosting;
                       namespace {{host}};
                       public static class Composition
                       {
                           public static void Compose(object services) => services.AddShopAccess();
                       }
                       """;

        // Act
        var diagnostics = ApplicationAnalyzerCompilation.Analyze(host, [new ApplicationBoundaryAnalyzer(), new ApplicationLayoutBoundaryAnalyzer()],
            [("Composition.cs", source)], assemblyName: "Example." + host, references: [composed, forgotten, library]);

        // Assert
        var missing = Assert.Single(diagnostics, item => item.Id == "PORTIA215");
        Assert.Contains("Example.Shop.Core.Billing", missing.GetMessage(CultureInfo.InvariantCulture), StringComparison.Ordinal);
        Assert.Contains("BillingHostingExtensions", missing.GetMessage(CultureInfo.InvariantCulture), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("services.AddApplication();", 0)]
    [InlineData("services.AddApplication(true);", 2)]
    [InlineData("OtherRoot.AddApplication(services);", 2)]
    [InlineData("", 2)]
    public void ShouldCountSharedCompositionGivenHostCallsApplicationRoot(string call, int missingCount)
    {
        // Arrange
        var access = Layer("Example.Shop.Core", "Accounts", """
            namespace Shop.Core.Hosting
            {
                public static class AccessHostingExtensions
                {
                    public static object AddShopAccess(this object services) => services;
                }
            }
            """);
        var billing = Layer("Example.Shop.Core.Billing", "Invoices", """
            namespace Shop.Core.Hosting
            {
                public static class BillingHostingExtensions
                {
                    public static object AddShopBilling(this object services) => services;
                }
            }
            """);
        var shared = GeneratorCompilation.ReferenceNamed(
            "Example.Shop.Shared",
            """
            using Shop.Core.Hosting;
            namespace Shop.Shared;
            public static class ApplicationRoot
            {
                static object AddLayers(object services) => AddBothLayers(services);

                public static object AddApplication(this object services) => AddLayers(services);

                public static object AddApplication(this object services, bool diagnosticsOnly) => services;

                static object AddBothLayers(object services) =>
                    services.AddShopAccess().AddShopBilling();
            }
            public static class OtherRoot
            {
                public static object AddApplication(object services) => services;
            }
            """,
            [access, billing],
            new LayerCompositionMetadataGenerator());
        var source = $$"""
            using Shop.Shared;
            namespace Shop.Api;
            public static class Composition
            {
                public static void Compose(object services) { {{call}} }
            }
            """;

        // Act
        var diagnostics = ApplicationAnalyzerCompilation.Analyze(
            "Shop.Api",
            [new ApplicationBoundaryAnalyzer(), new ApplicationLayoutBoundaryAnalyzer()],
            [("Composition.cs", source)],
            assemblyName: "Example.Shop.Api",
            references: [access, billing, shared]);

        // Assert
        Assert.Equal(missingCount, diagnostics.Count(item => item.Id == "PORTIA215"));
    }

    [Theory]
    [InlineData("services.Apply(value => value.AddShopAccess().AddShopBilling());\n        return services;")]
    [InlineData("return AddLayers();\n        object AddLayers() => services.AddShopAccess().AddShopBilling();")]
    public void ShouldCountSharedCompositionGivenLayerCallInsideLambdaOrLocalFunction(string body)
    {
        // Arrange
        var access = Layer("Example.Shop.Core", "Accounts", """
            namespace Shop.Core.Hosting
            {
                public static class AccessHostingExtensions
                {
                    public static object AddShopAccess(this object services) => services;
                }
            }
            """);
        var billing = Layer("Example.Shop.Core.Billing", "Invoices", """
            namespace Shop.Core.Hosting
            {
                public static class BillingHostingExtensions
                {
                    public static object AddShopBilling(this object services) => services;
                }
            }
            """);
        var shared = GeneratorCompilation.ReferenceNamed(
            "Example.Shop.Shared",
            $$"""
            using System;
            using Shop.Core.Hosting;
            namespace Shop.Shared;
            public static class ApplicationRoot
            {
                public static object AddApplication(this object services)
                {
                    {{body}}
                }

                static void Apply(this object services, Func<object, object> configure) => configure(services);
            }
            """,
            [access, billing],
            new LayerCompositionMetadataGenerator());
        const string source = """
            using Shop.Shared;
            namespace Shop.Api;
            public static class Composition
            {
                public static void Compose(object services) => services.AddApplication();
            }
            """;

        // Act
        var diagnostics = ApplicationAnalyzerCompilation.Analyze(
            "Shop.Api",
            [new ApplicationBoundaryAnalyzer(), new ApplicationLayoutBoundaryAnalyzer()],
            [("Composition.cs", source)],
            assemblyName: "Example.Shop.Api",
            references: [access, billing, shared]);

        // Assert
        Assert.DoesNotContain(diagnostics, item => item.Id == "PORTIA215");
    }

    [Fact]
    public void ShouldGenerateNothingGivenNoLayerComposition()
    {
        // Arrange
        const string source = """
            namespace Shop.Shared;
            public static class ApplicationRoot
            {
                public static string AddApplication(object services) => Describe(services);
                static string Describe(object services) => services.ToString()!;
            }
            """;

        // Act
        var files = GeneratorCompilation.GeneratedFiles(source, [], new LayerCompositionMetadataGenerator());

        // Assert
        Assert.Empty(files);
    }

    [Fact]
    public void ShouldNotRequireHostingGivenCoreLayerProject()
    {
        // Arrange
        var lower = Layer("Example.Shop.Core", "Accounts", """
            namespace Shop.Core.Hosting
            {
                public static class AccessHostingExtensions { public static object AddShopAccess(this object services) => services; }
            }
            """);

        // Act
        var diagnostics = ApplicationAnalyzerCompilation.Analyze("Shop.Core.Billing", [new ApplicationBoundaryAnalyzer(), new ApplicationLayoutBoundaryAnalyzer()],
            [("Features/Invoices/Values/Amount.cs", "namespace Shop.Core.Features.Invoices.Values; public sealed record Amount;")],
            rootNamespace: "Shop.Core", assemblyName: "Example.Shop.Core.Billing", references: [lower]);

        // Assert
        Assert.DoesNotContain(diagnostics, item => item.Id == "PORTIA215");
    }

    [Theory]
    [InlineData("Invoices", true)]
    [InlineData("Payments", false)]
    public void ShouldKeepFeatureInOneCoreProjectGivenLowerLayer(string lowerFeature, bool reported)
    {
        // Arrange
        var lower = GeneratorCompilation.ReferenceNamed("Example.Shop.Core",
            $"namespace Shop.Core.Features.{lowerFeature}.Values {{ internal sealed record Hidden; }}");
        (string, string)[] files =
        [
            ("Features/Invoices/Values/Amount.cs", "namespace Shop.Core.Features.Invoices.Values; public sealed record Amount;"),
            ("Features/Invoices/Values/Currency.cs", "namespace Shop.Core.Features.Invoices.Values; public sealed record Currency;")
        ];

        // Act
        var diagnostics = ApplicationAnalyzerCompilation.Analyze("Shop.Core.Billing", [new ApplicationBoundaryAnalyzer(), new ApplicationLayoutBoundaryAnalyzer()],
            files, rootNamespace: "Shop.Core", assemblyName: "Example.Shop.Core.Billing", references: [lower]);

        // Assert
        var duplicates = diagnostics.Where(item => item.Id == "PORTIA216").ToArray();
        Assert.Equal(reported ? 1 : 0, duplicates.Length);
        Assert.All(duplicates, item =>
        {
            Assert.Contains("Invoices", item.GetMessage(CultureInfo.InvariantCulture), StringComparison.Ordinal);
            Assert.Contains("Example.Shop.Core", item.GetMessage(CultureInfo.InvariantCulture), StringComparison.Ordinal);
            Assert.EndsWith("Amount.cs", item.Location.SourceTree!.FilePath, StringComparison.Ordinal);
        });
    }

    [Theory]
    [InlineData("Example.Shop.Common")]
    [InlineData("Example.Shop.Billing.Abstractions")]
    [InlineData("Example.Other.Core")]
    public void ShouldAllowSameFeatureGivenSharedRootNamespaceOutsideCore(string dependency)
    {
        // Arrange
        var reference = GeneratorCompilation.ReferenceNamed(dependency,
            "namespace Shop.Core.Features.Invoices.Commands { public sealed record Issue; }");

        // Act
        var diagnostics = ApplicationAnalyzerCompilation.Analyze("Shop.Core", [new ApplicationBoundaryAnalyzer(), new ApplicationLayoutBoundaryAnalyzer()],
            [("Features/Invoices/Values/Amount.cs", "namespace Shop.Core.Features.Invoices.Values; public sealed record Amount;")],
            assemblyName: "Example.Shop.Core", references: [reference]);

        // Assert
        Assert.DoesNotContain(diagnostics, item => item.Id == "PORTIA216");
    }

    [Fact]
    public void ShouldAllowSameFeatureGivenCommonProjectReference()
    {
        // Arrange
        var common = GeneratorCompilation.ReferenceNamed("Example.Shop.Common",
            "namespace Shop.Common.Features.Invoices.Commands { public sealed record Issue; }");

        // Act
        var diagnostics = ApplicationAnalyzerCompilation.Analyze("Shop.Core", [new ApplicationBoundaryAnalyzer(), new ApplicationLayoutBoundaryAnalyzer()],
            [("Features/Invoices/Values/Amount.cs", "namespace Shop.Core.Features.Invoices.Values; public sealed record Amount;")],
            assemblyName: "Example.Shop.Core", references: [common]);

        // Assert
        Assert.DoesNotContain(diagnostics, item => item.Id == "PORTIA216");
    }

    [Theory]
    [InlineData("Shop.Core", "Shop.Core.Features.Shared.Values", false)]
    [InlineData("Shop.Core", "Shop.Core.Features.Shared", false)]
    [InlineData("Shop.Common", "Shop.Common.Features.Shared.Models", false)]
    [InlineData("Shop.Core.Tests", "Shop.Core.Tests.Features.Shared.Values", false)]
    [InlineData("Shop.Core", "Shop.Core.Hosting.Shared", true)]
    [InlineData("Shop.Core", "Shop.Core.Features.Billing.Shared", true)]
    [InlineData("Shop.Core", "Shop.Core.Features.Shared.Shared", true)]
    public void ShouldAllowReservedWordGivenFeatureNamespace(string project, string @namespace, bool reported)
    {
        // Arrange
        var source = $"namespace {@namespace};\npublic sealed record Money(decimal Amount);";

        // Act
        var diagnostics = KeywordDiagnostics(project, source, enabled: true);

        // Assert
        Assert.Equal(reported, diagnostics.Any(item => item.GetMessage(CultureInfo.InvariantCulture).Contains(@namespace + " ", StringComparison.Ordinal)));
    }

    [Fact]
    public void ShouldAllowReservedWordGivenNestedFeatureNamespaceDeclarations()
    {
        // Arrange
        const string source = """
                              namespace Shop.Core
                              {
                                  namespace Features.Shared
                                  {
                                      namespace Values { public sealed record Money(decimal Amount); }
                                  }
                              }
                              """;

        // Act
        var diagnostics = KeywordDiagnostics("Shop.Core", source, enabled: true);

        // Assert
        Assert.Empty(diagnostics);
    }

    [Fact]
    public void ShouldKeepReservedWordDiagnosticGivenReservedWordInRootNamespace()
    {
        // Arrange
        const string source = "namespace Shop.Shared.Core.Features.Billing;\npublic sealed record Money(decimal Amount);";

        // Act
        var diagnostics = KeywordDiagnostics("Shop.Shared.Core", source, enabled: true);

        // Assert
        var root = Assert.Single(diagnostics);
        Assert.Contains("namespace Shop.Shared.Core.Features.Billing ", root.GetMessage(CultureInfo.InvariantCulture),
            StringComparison.Ordinal);
    }

    [Fact]
    public void ShouldKeepReservedWordDiagnosticGivenProjectWithoutConvention()
    {
        // Arrange
        const string source = "namespace Shop.Core.Features.Shared;\npublic sealed record Money(decimal Amount);";

        // Act
        var diagnostics = KeywordDiagnostics("Shop.Core", source, enabled: false);

        // Assert
        Assert.NotEmpty(diagnostics);
    }

    static MetadataReference Layer(string assemblyName, string feature, string hosting) =>
        GeneratorCompilation.ReferenceNamed(assemblyName,
            $"namespace Shop.Core.Features.{feature}.Events {{ public sealed record Marker : Cntryl.Portia.DomainEvent; }}\n" +
            hosting);

    // CA1716 comes from the .NET analyzers in the SDK that runs these tests, so the suppression is tested against
    // the diagnostic as the build reports it.
    static ImmutableArray<Diagnostic> KeywordDiagnostics(string project, string source, bool enabled)
    {
        var dotnet = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(typeof(object).Assembly.Location)!, "../../.."));
        var analyzers = Directory.GetDirectories(Path.Combine(dotnet, "sdk"))
            .Select(directory => Path.Combine(directory, "Sdks/Microsoft.NET.Sdk/analyzers/Microsoft.CodeAnalysis.NetAnalyzers.dll"))
            .Where(File.Exists).OrderBy(path => Version.TryParse(Path.GetFileName(Path.GetDirectoryName(
                Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(path))))), out var version)
                ? version
                : new Version(), Comparer<Version>.Default).Last();
        var keywords = new AnalyzerFileReference(analyzers, new SdkAnalyzerLoader()).GetAnalyzers(LanguageNames.CSharp)
            .Single(analyzer => analyzer.SupportedDiagnostics.Any(descriptor => descriptor.Id == "CA1716"));
        var directory = "/workspace/" + project;
        var compilation = CSharpCompilation.Create(project,
            [CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Preview), directory + "/Money.cs",
                cancellationToken: TestContext.Current.CancellationToken)],
            ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Select(path => TestReferences.For(path)),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary,
                specificDiagnosticOptions: [new("CA1716", ReportDiagnostic.Warn)]));
        return [.. compilation.WithAnalyzers([keywords, new FeatureNamespaceKeywordSuppressor()],
                ApplicationAnalyzerCompilation.Options(project, directory, project, enabled,
                    project.EndsWith(".Tests", StringComparison.Ordinal)))
            .GetAnalyzerDiagnosticsAsync(TestContext.Current.CancellationToken).GetAwaiter().GetResult()
            .Where(diagnostic => diagnostic.Id == "CA1716")];
    }

    sealed class SdkAnalyzerLoader : IAnalyzerAssemblyLoader
    {
        public void AddDependencyLocation(string fullPath)
        {
        }

        public Assembly LoadFromPath(string fullPath) => Assembly.LoadFrom(fullPath);
    }

    [Theory]
    [InlineData("Shop.Adapters.Cassie")]
    [InlineData("Contoso.Core.Adapters.Fitz")]
    public void ShouldKeepAdapterRoleGivenProviderProject(string project)
    {
        // Arrange
        (string, string)[] files =
        [
            ("Misc/Helper.cs", $"namespace {project}.Misc; public static class Helper;")
        ];

        // Act
        var diagnostics = ApplicationAnalyzerCompilation.Analyze(project, new ApplicationStructureAnalyzer(), files);

        // Assert
        Assert.DoesNotContain(diagnostics, item => item.Id == "PORTIA213");
        var misplaced = Assert.Single(diagnostics, item => item.Id == "PORTIA203");
        Assert.Contains("Repositories", misplaced.GetMessage(CultureInfo.InvariantCulture), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("services.AddScoped<SqlRepository>();", null)]
    [InlineData("services.AddScoped<SqlRepository>(); _ = supplied;", null)]
    [InlineData("services.AddScoped<IOrderRepository, SqlRepository>();", "IOrderRepository")]
    [InlineData("services.TryAddScoped<IOrderRepository>(sp => sp.GetRequiredService<SqlRepository>());", "IOrderRepository")]
    [InlineData("services.AddScoped(typeof(IOrderRepository), typeof(SqlRepository));", "IOrderRepository")]
    [InlineData("services.Add(ServiceDescriptor.Scoped<IOrderRepository, SqlRepository>());", "IOrderRepository")]
    [InlineData("""_ = new CheckpointIdentity("orders", EventStreamPattern.ForTenant("orders"));""", "checkpoint identity")]
    [InlineData("""_ = CheckpointIdentity.ForVersion("orders", EventStreamPattern.ForTenant("orders"), 1);""", "checkpoint identity")]
    public void ShouldEnforceHostChoicesGivenAdapterRegistration(string body, string? expected)
    {
        // Arrange
        var port = GeneratorCompilation.ReferenceNamed("Shop.Core",
            "namespace Shop.Core.Features.Orders.Ports; public interface IOrderRepository;");
        var source = $$"""
                       using Cntryl.Portia;
                       using Microsoft.Extensions.DependencyInjection;
                       using Microsoft.Extensions.DependencyInjection.Extensions;
                       using Shop.Core.Features.Orders.Ports;
                       namespace Shop.Adapters.Sql.Hosting;
                       public static class OrdersHostingExtensions
                       {
                           public static IServiceCollection AddOrders(this IServiceCollection services, CheckpointIdentity supplied)
                           {
                               {{body}}
                               return services;
                           }

                           private sealed class SqlRepository : IOrderRepository;
                       }
                       """;

        // Act
        var diagnostics = ApplicationAnalyzerCompilation.Analyze("Shop.Adapters.Sql", [new ApplicationBoundaryAnalyzer(), new ApplicationLayoutBoundaryAnalyzer()],
            [("Hosting/OrdersHostingExtensions.cs", source)], references: [port]);

        // Assert
        var ownership = diagnostics.Where(diagnostic => diagnostic.Id == "PORTIA217");

        if (expected is null)
        {
            Assert.Empty(ownership);
        }
        else
        {
            var message = Assert.Single(ownership).GetMessage(CultureInfo.InvariantCulture);
            Assert.Contains(expected, message, StringComparison.Ordinal);
            Assert.Contains("shared Host setup", message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void ShouldNotComposeOrSplitGivenAdapterProject()
    {
        // Arrange
        (string, string)[] files =
        [
            ("Features/Invoices/Repositories/InvoiceStore.cs",
                "namespace Shop.Adapters.Cassie.Features.Invoices.Repositories; public sealed class InvoiceStore;")
        ];
        var coreLayer = GeneratorCompilation.ReferenceNamed("Shop.Core",
            "namespace Shop.Adapters.Cassie.Features.Invoices.Values { public sealed record Amount; }");

        // Act
        var diagnostics = ApplicationAnalyzerCompilation.Analyze("Shop.Adapters.Cassie",
            [new ApplicationBoundaryAnalyzer(), new ApplicationLayoutBoundaryAnalyzer()], files, references: [coreLayer]);

        // Assert
        Assert.DoesNotContain(diagnostics, item => item.Id is "PORTIA215" or "PORTIA216");
    }
}
