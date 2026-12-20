using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;

namespace Cntryl.Portia.Consumer;

public sealed class ApplicationStructureAnalyzerTests
{
    [Fact]
    public void ShouldAcceptSingleAggregateOwnerGivenEntityStoredThroughGenericCollection()
    {
        // Arrange
        const string root = """
                            using System.Collections.Generic;
                            using OrderLines = Shop.Core.Features.Orders.Aggregates.Entities.OrderLine;
                            using Cntryl.Portia;
                            namespace Shop.Core.Features.Orders.Aggregates;
                            public sealed class Order(Uuid id) : Aggregate(id, new EventStreamAddress("shop", "orders", id.ToString()))
                            {
                                private List<OrderLines[]> Lines { get; } = new();
                            }
                            """;
        const string entity = "namespace Shop.Core.Features.Orders.Aggregates.Entities; public sealed class OrderLine;";

        // Act
        var diagnostics = ApplicationAnalyzerCompilation.Analyze("Shop.Core", new ApplicationStructureAnalyzer(),
        [
            ("Features/Orders/Aggregates/Order.cs", root),
            ("Features/Orders/Aggregates/Entities/OrderLine.cs", entity)
        ]);

        // Assert
        Assert.DoesNotContain(diagnostics, item => item.Id is "PORTIA204" or "PORTIA203");
    }

    [Theory]
    [InlineData("Orders")]
    [InlineData("Returns")]
    public void ShouldAllowSharedEntityTypeGivenTwoAggregatesStoreTheirOwnInstances(string secondFeature)
    {
        // Arrange
        const string entity = "namespace Shop.Core.Features.Orders.Aggregates.Entities; public sealed class OrderLine;";
        static string Root(string feature, string name) => $$"""
            using System.Collections.Generic;
            using Cntryl.Portia;
            using Shop.Core.Features.Orders.Aggregates.Entities;
            namespace Shop.Core.Features.{{feature}}.Aggregates;
            public sealed class {{name}}(Uuid id) : Aggregate(id, new EventStreamAddress("shop", "{{feature}}", id.ToString()))
            {
                private List<OrderLine> Lines { get; } = new();
            }
            """;
        var files = new[]
        {
            ("Features/Orders/Aggregates/Entities/OrderLine.cs", entity),
            ("Features/Orders/Aggregates/Order.cs", Root("Orders", "Order")),
            ($"Features/{secondFeature}/Aggregates/Return.cs", Root(secondFeature, "Return"))
        };

        // Act
        var diagnostics = ApplicationAnalyzerCompilation.Analyze("Shop.Core", new ApplicationStructureAnalyzer(), files);

        // Assert
        Assert.Empty(diagnostics);
    }

    [Fact]
    public void ShouldAcceptChildEntityGivenStorageInPartialAggregate()
    {
        // Arrange
        const string root = "using Cntryl.Portia; using Shop.Core.Features.Orders.Aggregates.Entities; namespace Shop.Core.Features.Orders.Aggregates; public sealed partial class Order(Uuid id) : Aggregate(id, new EventStreamAddress(\"shop\", \"orders\", id.ToString())) { private OrderLine _line = new(); }";
        const string otherPart = "namespace Shop.Core.Features.Orders.Aggregates; public sealed partial class Order { private int _version; }";
        const string entity = "namespace Shop.Core.Features.Orders.Aggregates.Entities; public sealed class OrderLine;";

        // Act
        var diagnostics = ApplicationAnalyzerCompilation.Analyze("Shop.Core", new ApplicationStructureAnalyzer(),
        [
            ("Features/Orders/Aggregates/Order.cs", root),
            ("Features/Orders/Aggregates/Order.Persistence.cs", otherPart),
            ("Features/Orders/Aggregates/Entities/OrderLine.cs", entity)
        ]);

        // Assert
        Assert.DoesNotContain(diagnostics, item => item.Id == "PORTIA204");
    }

    [Fact]
    public void ShouldAcceptChildEntityGivenInheritedStorage()
    {
        // Arrange
        const string root = "using Cntryl.Portia; using Shop.Core.Features.Orders.Aggregates.Entities; namespace Shop.Core.Features.Orders.Aggregates; public abstract class OrderBase(Uuid id) : Aggregate(id, new EventStreamAddress(\"shop\", \"orders\", id.ToString())) { protected OrderLine Line { get; } = new(); } public sealed class Order(Uuid id) : OrderBase(id);";
        const string entity = "namespace Shop.Core.Features.Orders.Aggregates.Entities; public sealed class OrderLine;";

        // Act
        var diagnostics = ApplicationAnalyzerCompilation.Analyze("Shop.Core", new ApplicationStructureAnalyzer(),
        [
            ("Features/Orders/Aggregates/OrderBase.cs", root),
            ("Features/Orders/Aggregates/Entities/OrderLine.cs", entity)
        ]);

        // Assert
        Assert.DoesNotContain(diagnostics, item => item.Id == "PORTIA204");
    }

    [Fact]
    public void ShouldRejectEventContractGivenAggregateEntityFolder()
    {
        // Arrange
        const string root = "using Cntryl.Portia; using Shop.Core.Features.Orders.Aggregates.Entities; namespace Shop.Core.Features.Orders.Aggregates; public sealed class Order(Uuid id) : Aggregate(id, new EventStreamAddress(\"shop\", \"orders\", id.ToString())) { private OrderLineChanged _event = new(); }";
        const string eventType = "namespace Shop.Core.Features.Orders.Aggregates.Entities; public sealed record OrderLineChanged : Cntryl.Portia.DomainEvent;";

        // Act
        var diagnostics = ApplicationAnalyzerCompilation.Analyze("Shop.Core", new ApplicationStructureAnalyzer(),
        [
            ("Features/Orders/Aggregates/Order.cs", root),
            ("Features/Orders/Aggregates/Entities/OrderLineChanged.cs", eventType)
        ]);

        // Assert
        var diagnostic = Assert.Single(diagnostics, item => item.Id == "PORTIA204");
        Assert.Contains("events", diagnostic.GetMessage(System.Globalization.CultureInfo.InvariantCulture),
            StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("Entities", "Entities")]
    [InlineData("Entities/Shipping", "Entities.Shipping")]
    public void ShouldAllowChildEntityGivenNoVisibleAggregateInCompilation(string folder, string entityNamespace)
    {
        // Arrange
        var entity = $"namespace Shop.Core.Features.Orders.Aggregates.{entityNamespace}; public sealed record OrderLine(int Quantity);";

        // Act
        var diagnostics = ApplicationAnalyzerCompilation.Analyze("Shop.Core", new ApplicationStructureAnalyzer(),
            [($"Features/Orders/Aggregates/{folder}/OrderLine.cs", entity)]);

        // Assert
        Assert.Empty(diagnostics);
    }

    [Fact]
    public void ShouldReportFolderRoleGivenStaticClassInEntities()
    {
        // Arrange
        const string source = "namespace Shop.Core.Features.Orders.Aggregates.Entities; public static class Pricing;";

        // Act
        var diagnostics = ApplicationAnalyzerCompilation.Analyze("Shop.Core", new ApplicationStructureAnalyzer(),
            [("Features/Orders/Aggregates/Entities/Pricing.cs", source)]);

        // Assert
        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal("PORTIA204", diagnostic.Id);
        Assert.Contains("instance", diagnostic.GetMessage(System.Globalization.CultureInfo.InvariantCulture),
            StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ShouldRejectAggregateRootGivenEntitiesFolder()
    {
        // Arrange
        const string source = "using Cntryl.Portia; namespace Shop.Core.Features.Orders.Aggregates.Entities; public sealed class Order(Uuid id) : Aggregate(id, new EventStreamAddress(\"shop\", \"orders\", id.ToString()));";

        // Act
        var diagnostics = ApplicationAnalyzerCompilation.Analyze("Shop.Core", new ApplicationStructureAnalyzer(),
            [("Features/Orders/Aggregates/Entities/Order.cs", source)]);

        // Assert
        var diagnostic = Assert.Single(diagnostics, item => item.Id == "PORTIA204");
        Assert.Contains("root", diagnostic.GetMessage(System.Globalization.CultureInfo.InvariantCulture),
            StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ShouldRejectRootHelperGivenJsonMarkerWithoutContextContract()
    {
        // Arrange
        const string source = "using Cntryl.Portia; namespace Shop.Core; public class Helper;";

        // Act
        var diagnostics = ApplicationAnalyzerCompilation.Analyze("Shop.Core", new ApplicationStructureAnalyzer(),
            [("Helper.cs", source)]);

        // Assert
        Assert.Contains(diagnostics, item => item.Id == "PORTIA203");
    }

    [Fact]
    public void ShouldRejectAuthoredNestedAggregateGivenApiCompositionAndAcceptCompositionType()
    {
        // Arrange
        const string source = "using Cntryl.Portia; namespace Shop.Api; public sealed class Program { public sealed class Order(Uuid id) : Aggregate(id, new EventStreamAddress(\"shop\", \"orders\", id.ToString())); } public sealed class Routes;";

        // Act
        var diagnostics = ApplicationAnalyzerCompilation.Analyze("Shop.Api", new ApplicationStructureAnalyzer(),
            [("Program.cs", source)]);

        // Assert
        var diagnostic = Assert.Single(diagnostics, item => item.Id == "PORTIA204");
        Assert.Contains("Core", diagnostic.GetMessage(System.Globalization.CultureInfo.InvariantCulture),
            StringComparison.Ordinal);
    }

    [Fact]
    public void ShouldAcceptProjectionRepositoryGivenExistingPersistenceContract()
    {
        // Arrange
        const string source = """
                              using System.Threading;
                              using System.Threading.Tasks;
                              using Cntryl.Portia;
                              namespace Shop.Core.Features.Orders.Repositories;
                              public sealed class OrderRepository : IProjectionStore
                              {
                                  public ValueTask<ProjectionCheckpoint> LoadCheckpointAsync(CheckpointIdentity identity, CancellationToken ct = default) => default;
                                  public ValueTask<IProjectionBatch> BeginAsync(ProjectionBatchContext context, CancellationToken ct = default) => default;
                              }
                              """;

        // Act
        var diagnostics = ApplicationAnalyzerCompilation.Analyze("Shop.Core", new ApplicationStructureAnalyzer(),
            [("Features/Orders/Repositories/OrderRepository.cs", source)]);

        // Assert
        Assert.DoesNotContain(diagnostics, item => item.Id == "PORTIA204");
    }

    [Fact]
    public void ShouldExplainModelsGivenCommonEnumInValues()
    {
        // Arrange
        const string source = "namespace Shop.Common.Features.Orders.Values; public enum Status { Pending, Complete }";

        // Act
        var diagnostics = ApplicationAnalyzerCompilation.Analyze("Shop.Common", new ApplicationStructureAnalyzer(),
            [("Features/Orders/Values/Status.cs", source)]);

        // Assert
        var diagnostic = Assert.Single(diagnostics, item => item.Id == "PORTIA204");
        Assert.Contains("Models", diagnostic.GetMessage(System.Globalization.CultureInfo.InvariantCulture),
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Common")]
    [InlineData("Core")]
    public void ShouldAcceptAssemblyJsonContextGivenRootCompositionFile(string role)
    {
        // Arrange
        var source = $$"""
                       #nullable enable
                       using System;
                       using System.Text.Json;
                       using System.Text.Json.Serialization;
                       using System.Text.Json.Serialization.Metadata;
                       using Cntryl.Portia;
                       namespace Shop.{{role}};
                       public sealed class ContractsJsonContext(JsonSerializerOptions options) : JsonSerializerContext(options)
                       {
                           protected override JsonSerializerOptions? GeneratedSerializerOptions => null;
                           public override JsonTypeInfo? GetTypeInfo(Type type) => null;
                       }
                       """;

        // Act
        var diagnostics = ApplicationAnalyzerCompilation.Analyze("Shop." + role, new ApplicationStructureAnalyzer(),
            [("ContractsJsonContext.cs", source)]);

        // Assert
        Assert.Empty(diagnostics);
    }

    [Fact]
    public void ShouldReportAdditionalTypesGivenMultipleDeclarations()
    {
        // Arrange
        const string source =
            "namespace Shop.Core.Features.Orders.Values; public record Price; public record Currency;";

        // Act
        var diagnostics = ApplicationAnalyzerCompilation.Analyze("Shop.Core", new ApplicationStructureAnalyzer(),
            [("Features/Orders/Values/Price.cs", source)]);

        // Assert
        var diagnostic = Assert.Single(diagnostics, item => item.Id == "PORTIA200");
        Assert.Equal("Currency", diagnostic.Location.SourceTree!.GetText(TestContext.Current.CancellationToken).ToString(diagnostic.Location.SourceSpan));
    }

    [Fact]
    public void ShouldNotReportRepeatedPartialDeclarationsGivenOneLogicalType()
    {
        // Arrange
        const string source =
            "namespace Shop.Core.Features.Orders.Values; public partial record Price; public partial record Price;";

        // Act
        var diagnostics = ApplicationAnalyzerCompilation.Analyze("Shop.Core", new ApplicationStructureAnalyzer(),
            [("Features/Orders/Values/Price.cs", source)]);

        // Assert
        Assert.DoesNotContain(diagnostics, item => item.Id == "PORTIA200");
    }

    [Theory]
    [InlineData("class Price; public delegate void Changed();")]
    [InlineData("class Price; public enum Currency { Usd }")]
    public void ShouldCountEveryTypeKindGivenAdditionalDeclaration(string declaration)
    {
        // Arrange
        var source = "namespace Shop.Core.Features.Orders.Values; public " + declaration;

        // Act
        var diagnostics = ApplicationAnalyzerCompilation.Analyze("Shop.Core", new ApplicationStructureAnalyzer(),
            [("Features/Orders/Values/Price.cs", source)]);

        // Assert
        _ = Assert.Single(diagnostics, item => item.Id == "PORTIA200");
    }

    [Theory]
    [InlineData("Price", "public record Price;", "")]
    [InlineData("PageOfT", "public record Page<T>;", "")]
    [InlineData("PageOfT", "public record PageOfT<T>;", "")]
    [InlineData("PairOfT2", "public record Pair<T, U>;", "")]
    [InlineData("Page.Details", "public record Page;", "PORTIA201")]
    [InlineData("Page", "public record Page<T>;", "PORTIA201")]
    [InlineData("Prices", "public record Price;", "PORTIA201")]
    public void ShouldMatchFilenameGivenTypeAndArity(string filename, string declaration, string expected)
    {
        // Arrange
        var source = "namespace Shop.Core.Features.Orders.Values; " + declaration;

        // Act
        var diagnostics = ApplicationAnalyzerCompilation.Analyze("Shop.Core", new ApplicationStructureAnalyzer(),
            [($"Features/Orders/Values/{filename}.cs", source)]);

        // Assert
        Assert.Equal(expected.Length == 0 ? [] : new[] { expected }, diagnostics.Select(item => item.Id));
    }

    [Fact]
    public void ShouldAcceptAspectFilenamesGivenActualPartialDeclarations()
    {
        // Arrange
        const string declaration = "namespace Shop.Core.Features.Orders.Values; public partial record Page<T>;";

        // Act
        var diagnostics = ApplicationAnalyzerCompilation.Analyze("Shop.Core", new ApplicationStructureAnalyzer(),
        [
            ("Features/Orders/Values/PageOfT.cs", declaration),
            ("Features/Orders/Values/PageOfT.Serialization.cs", declaration)
        ]);

        // Assert
        Assert.DoesNotContain(diagnostics, item => item.Id == "PORTIA201");
    }

    [Theory]
    [InlineData("Shop.Api", "Routes/Orders.cs", "namespace Wrong; public class Orders;", "Shop.Api.Routes")]
    [InlineData("Shop.Worker", "Jobs/Poll.cs", "namespace Shop.Worker; public class Poll;", "Shop.Worker.Jobs")]
    [InlineData("Shop.Core.Tests", "Features/Orders/Aggregates/OrderTests.cs", "public class OrderTests;",
        "Shop.Core.Tests.Features.Orders.Aggregates")]
    public void ShouldReportExpectedNamespaceGivenFolderMismatch(
        string project,
        string path,
        string source,
        string expected
    )
    {
        // Arrange
        var analyzer = new ApplicationStructureAnalyzer();

        // Act
        var diagnostics = ApplicationAnalyzerCompilation.Analyze(project, analyzer, [(path, source)],
            isTest: project.EndsWith("Tests", StringComparison.Ordinal));

        // Assert
        var diagnostic = Assert.Single(diagnostics, item => item.Id == "PORTIA202");
        Assert.Contains(expected, diagnostic.GetMessage(System.Globalization.CultureInfo.InvariantCulture),
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Features/Orders/Helpers/Price.cs")]
    [InlineData("Features/Orders/Helpers/Nested/Price.cs")]
    [InlineData("Values/Price.cs")]
    public void ShouldRejectUnknownFoldersGivenClosedFeatureLayout(string path)
    {
        // Arrange
        const string source = "public record Price;";

        // Act
        var diagnostics =
            ApplicationAnalyzerCompilation.Analyze("Shop.Core", new ApplicationStructureAnalyzer(), [(path, source)]);

        // Assert
        _ = Assert.Single(diagnostics, item => item.Id == "PORTIA203");
    }

    [Theory]
    [InlineData("Shop.Core", "Sources")]
    [InlineData("Shop.Core.Billing", "Sources/Fitz")]
    public void ShouldReportPlacementGuidanceGivenFeatureSources(string project, string folder)
    {
        // Arrange
        var source = $"namespace {project}.Features.Orders.{folder.Replace('/', '.')}; public sealed class OrderSource;";

        // Act
        var diagnostics = ApplicationAnalyzerCompilation.Analyze(project, new ApplicationStructureAnalyzer(),
            [($"Features/Orders/{folder}/OrderSource.cs", source)]);

        // Assert
        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal("PORTIA203", diagnostic.Id);
        var message = diagnostic.GetMessage(System.Globalization.CultureInfo.InvariantCulture);
        Assert.Contains("Ports", message, StringComparison.Ordinal);
        Assert.Contains("Adapters project", message, StringComparison.Ordinal);
        Assert.Contains("Repositories", message, StringComparison.Ordinal);
        Assert.Contains("with their owner", message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Values",
        "public interface IAcceptOrderHandler : Cntryl.Portia.IRequestHandler<Cntryl.Portia.IRequest>;",
        "IAcceptOrderHandler")]
    [InlineData("Handlers", "public record Price;", "Price")]
    [InlineData("Ports", "public class PaymentGateway;", "PaymentGateway")]
    public void ShouldReportMisplacedTypeGivenKnownFolderRole(string folder, string declaration, string name)
    {
        // Arrange
        var source = $"namespace Shop.Core.Features.Orders.{folder}; {declaration}";

        // Act
        var diagnostics = ApplicationAnalyzerCompilation.Analyze("Shop.Core", new ApplicationStructureAnalyzer(),
            [($"Features/Orders/{folder}/{name}.cs", source)]);

        // Assert
        _ = Assert.Single(diagnostics, item => item.Id == "PORTIA204");
    }

    [Theory]
    [InlineData("Capabilities", "IAcceptOrderHandler",
        "public interface IAcceptOrderHandler : Cntryl.Portia.IRequestHandler<Cntryl.Portia.IRequest>;")]
    [InlineData("Execution", "OrderCoordinator", "public sealed class OrderCoordinator { public void Run() { } }")]
    [InlineData("Actions", "OrderAction", "public enum OrderAction { Create, Cancel }")]
    [InlineData("Actions", "OrderActions",
        "public static class OrderActions { public const string Create = \"create\"; }")]
    [InlineData("Actions", "OrderOperations",
        "public static class OrderOperations { public const string Create = \"create\"; }")]
    [InlineData("Errors", "OrderErrors", "public static class OrderErrors;")]
    [InlineData("Errors", "OrderErrorCodes", "public static class OrderErrorCodes;")]
    [InlineData("Models", "OrderView", "public sealed record OrderView(string Number);")]
    [InlineData("Events", "OrderPlaced", "public sealed record OrderPlaced : Cntryl.Portia.DomainEvent;")]
    public void ShouldAcceptExtendedCoreRoleGivenMatchingTypeShape(string folder, string name, string declaration)
    {
        // Arrange
        var source = $"namespace Shop.Core.Features.Orders.{folder}; {declaration}";

        // Act
        var diagnostics = ApplicationAnalyzerCompilation.Analyze("Shop.Core", new ApplicationStructureAnalyzer(),
            [($"Features/Orders/{folder}/{name}.cs", source)]);

        // Assert
        Assert.DoesNotContain(diagnostics, item => item.Id is "PORTIA203" or "PORTIA204");
    }

    [Theory]
    [InlineData("IOrderGuard", "public interface IOrderGuard : Cntryl.Portia.IRequestGuard<Cntryl.Portia.IRequest>;")]
    [InlineData("IOrderBehavior",
        "public interface IOrderBehavior : Cntryl.Portia.IRequestPipelineBehavior<Cntryl.Portia.IRequest>;")]
    public void ShouldAcceptRequestExecutionComponentGivenExecutionFolder(string name, string declaration)
    {
        // Arrange
        var source = $"namespace Shop.Core.Features.Orders.Execution; {declaration}";

        // Act
        var diagnostics = ApplicationAnalyzerCompilation.Analyze("Shop.Core", new ApplicationStructureAnalyzer(),
            [($"Features/Orders/Execution/{name}.cs", source)]);

        // Assert
        Assert.DoesNotContain(diagnostics, item => item.Id is "PORTIA203" or "PORTIA204");
    }

    [Fact]
    public void ShouldAllowNestedRoleAreasGivenNestedHandler()
    {
        // Arrange
        const string source =
            "namespace Shop.Core.Features.Orders.Capabilities.Commands; public interface IAcceptOrderHandler : Cntryl.Portia.IRequestHandler<Cntryl.Portia.IRequest>;";

        // Act
        var diagnostics = ApplicationAnalyzerCompilation.Analyze("Shop.Core", new ApplicationStructureAnalyzer(),
            [("Features/Orders/Capabilities/Commands/AcceptOrderHandler.cs", source)]);

        // Assert
        Assert.DoesNotContain(diagnostics, item => item.Id is "PORTIA203" or "PORTIA204");
    }

    [Theory]
    [InlineData("Events", "EventCatalog")]
    [InlineData("Execution", "HostExecutor")]
    [InlineData("Hosting", "WorkerHost")]
    public void ShouldAllowSharedCoreFolderGivenSupportType(string folder, string name)
    {
        // Arrange
        var source = $"namespace Shop.Core.{folder}; public sealed class {name};";

        // Act
        var diagnostics = ApplicationAnalyzerCompilation.Analyze("Shop.Core", new ApplicationStructureAnalyzer(),
            [($"{folder}/{name}.cs", source)]);

        // Assert
        Assert.DoesNotContain(diagnostics, item => item.Id is "PORTIA203" or "PORTIA204");
    }

    [Fact]
    public void ShouldAllowFeatureRegistrationGivenTopLevelFeatureCompositionFile()
    {
        // Arrange
        const string source = "namespace Shop.Core.Features; public static class OrdersPortiaExtensions;";

        // Act
        var diagnostics = ApplicationAnalyzerCompilation.Analyze("Shop.Core", new ApplicationStructureAnalyzer(),
            [("Features/OrdersPortiaExtensions.cs", source)]);

        // Assert
        Assert.DoesNotContain(diagnostics, item => item.Id == "PORTIA203");
    }

    [Theory]
    [InlineData("Features/Orders/OrderJsonContext.cs", "Shop.Core.Features.Orders")]
    [InlineData("Features/Orders/Serialization/OrderJsonContext.cs", "Shop.Core.Features.Orders.Serialization")]
    public void ShouldAllowFeatureJsonContextGivenSupportedCompositionLocation(string path, string @namespace)
    {
        // Arrange
        var source = $$"""
                       #nullable enable
                       using System;
                       using System.Text.Json;
                       using System.Text.Json.Serialization;
                       using System.Text.Json.Serialization.Metadata;
                       using Cntryl.Portia;
                       namespace {{@namespace}};
                       public sealed class OrderJsonContext(JsonSerializerOptions options) : JsonSerializerContext(options)
                       {
                           protected override JsonSerializerOptions? GeneratedSerializerOptions => null;
                           public override JsonTypeInfo? GetTypeInfo(Type type) => null;
                       }
                       """;

        // Act
        var diagnostics = ApplicationAnalyzerCompilation.Analyze("Shop.Core", new ApplicationStructureAnalyzer(),
            [(path, source)]);

        // Assert
        Assert.DoesNotContain(diagnostics, item => item.Id is "PORTIA203" or "PORTIA204");
    }

    [Theory]
    [InlineData(typeof(ApplicationStructureAnalyzer))]
    [InlineData(typeof(ApplicationContractAnalyzer))]
    public void ShouldAllowCommonJsonContextGivenFeatureSerializationFolder(Type analyzerType)
    {
        // Arrange
        const string declaration = """
                                   using System.Text.Json.Serialization;
                                   using Cntryl.Portia;
                                   using Shop.Common.Features.Orders.Models;
                                   namespace Shop.Common.Features.Orders.Serialization;
                                   [JsonSerializable(typeof(OrderSummary))]
                                   public sealed partial class OrdersJsonContext : JsonSerializerContext;
                                   """;
        const string generated = """
                                 #nullable enable
                                 using System;
                                 using System.Text.Json;
                                 using System.Text.Json.Serialization;
                                 using System.Text.Json.Serialization.Metadata;
                                 namespace Shop.Common.Features.Orders.Serialization;
                                 public sealed partial class OrdersJsonContext
                                 {
                                     public OrdersJsonContext() : base(null) { }
                                     protected override JsonSerializerOptions? GeneratedSerializerOptions => null;
                                     public override JsonTypeInfo? GetTypeInfo(Type type) => null;
                                 }
                                 """;
        const string model =
            "namespace Shop.Common.Features.Orders.Models; public sealed record OrderSummary(string Id);";
        var analyzer = (Microsoft.CodeAnalysis.Diagnostics.DiagnosticAnalyzer)Activator.CreateInstance(analyzerType)!;

        // Act
        var diagnostics = ApplicationAnalyzerCompilation.Analyze("Shop.Common", analyzer,
        [
            ("Features/Orders/Serialization/OrdersJsonContext.cs", declaration),
            ("obj/OrdersJsonContext.g.cs", generated),
            ("Features/Orders/Models/OrderSummary.cs", model)
        ]);

        // Assert
        Assert.DoesNotContain(diagnostics, item => item.Id is "PORTIA203" or "PORTIA204" or "PORTIA209");
    }

    [Fact]
    public void ShouldRejectNonContextTypeGivenCommonSerializationFolder()
    {
        // Arrange
        const string source =
            "namespace Shop.Common.Features.Orders.Serialization; public sealed record OrderPayload(string Id);";

        // Act
        var diagnostics = ApplicationAnalyzerCompilation.Analyze("Shop.Common", new ApplicationStructureAnalyzer(),
            [("Features/Orders/Serialization/OrderPayload.cs", source)]);

        // Assert
        _ = Assert.Single(diagnostics, item => item.Id == "PORTIA204");
    }

    [Theory]
    [InlineData(typeof(ApplicationStructureAnalyzer))]
    [InlineData(typeof(ApplicationContractAnalyzer))]
    public void ShouldAllowDomainEventCatalogAdapterGivenAnyFeatureEventsFolder(Type analyzerType)
    {
        // Arrange
        const string source = """
                              using Cntryl.Portia;
                              namespace Shop.Common.Features.Orders.Events.Ordering;
                              public static class OrdersDomainEventCatalog
                              {
                                  public static DomainEventTypeCatalog AddTo(DomainEventTypeCatalog catalog) => catalog;
                              }
                              """;
        var analyzer = (Microsoft.CodeAnalysis.Diagnostics.DiagnosticAnalyzer)Activator.CreateInstance(analyzerType)!;

        // Act
        var diagnostics = ApplicationAnalyzerCompilation.Analyze("Shop.Common", analyzer,
            [("Features/Orders/Events/Ordering/OrdersDomainEventCatalog.cs", source)]);

        // Assert
        Assert.DoesNotContain(diagnostics, item => item.Id is "PORTIA203" or "PORTIA204" or "PORTIA209");
    }

    [Fact]
    public void ShouldIgnoreNestedTypesGivenTopLevelOwner()
    {
        // Arrange
        const string source =
            "namespace Shop.Core.Tests; public class Price { private class Fixture; public enum Kind { One } }";

        // Act
        var diagnostics = ApplicationAnalyzerCompilation.Analyze("Shop.Core.Tests", new ApplicationStructureAnalyzer(),
            [("Price.cs", source)], isTest: true);

        // Assert
        Assert.DoesNotContain(diagnostics, item => item.Id is "PORTIA200" or "PORTIA201");
    }

    [Theory]
    [InlineData("Settings", "Shipping", "public sealed class Shipping { public int Days { get; set; } = 3; }")]
    [InlineData("Rules", "ShippingWindow", "public static class ShippingWindow { public static bool Allows(int days) => days > 0; }")]
    [InlineData("Serialization", "OrderJson", "public static class OrderJson { public static System.Text.Json.JsonSerializerOptions Options { get; } = new(); }")]
    [InlineData("Serialization", "OrderConverter", "public abstract class OrderConverter : System.Text.Json.Serialization.JsonConverter<int>;")]
    [InlineData("Serialization", "OrderFactory", "public abstract class OrderFactory : System.Text.Json.Serialization.JsonConverterFactory;")]
    [InlineData("Authorization", "BrandAccessPolicy", "public sealed class BrandAccessPolicy { public bool Allows(System.Security.Claims.ClaimsPrincipal actor) => actor.HasClaim(\"brand\", \"read\"); }")]
    [InlineData("Serialization", "PlanFilterWire", "public static class PlanFilterWire { public static System.Text.Json.Nodes.JsonObject ToWire(string filter) => new() { [\"filter\"] = filter }; }")]
    public void ShouldAcceptFeatureTypeGivenItsDeclaredResponsibility(string role, string name, string declaration)
    {
        // Arrange
        var source = $"namespace Shop.Core.Features.Orders.{role}.Fulfillment; {declaration}";

        // Act
        var diagnostics = ApplicationAnalyzerCompilation.Analyze("Shop.Core", new ApplicationStructureAnalyzer(),
            [($"Features/Orders/{role}/Fulfillment/{name}.cs", source)]);

        // Assert
        Assert.Empty(diagnostics);
    }

    [Theory]
    [InlineData("Rules")]
    [InlineData("Settings")]
    [InlineData("Authorization")]
    [InlineData("Serialization")]
    public void ShouldRejectPortiaComponentGivenSupportFolder(string role)
    {
        // Arrange
        var source = $"namespace Shop.Core.Features.Orders.{role}; public interface OrderHandler : Cntryl.Portia.IProjectorHandler<Cntryl.Portia.DomainEvent>;";

        // Act
        var diagnostics = ApplicationAnalyzerCompilation.Analyze("Shop.Core", new ApplicationStructureAnalyzer(),
            [($"Features/Orders/{role}/OrderHandler.cs", source)]);

        // Assert
        _ = Assert.Single(diagnostics, item => item.Id == "PORTIA204");
    }

    [Theory]
    [InlineData("Authorization")]
    [InlineData("Serialization")]
    public void ShouldRejectRequestHandlerGivenPolicyOrCodecFolder(string role)
    {
        // Arrange
        var source = $"namespace Shop.Core.Features.Orders.{role}; public interface ChangeHandler : Cntryl.Portia.IRequestHandler<Cntryl.Portia.IRequest>;";

        // Act
        var diagnostics = ApplicationAnalyzerCompilation.Analyze("Shop.Core", new ApplicationStructureAnalyzer(),
            [($"Features/Orders/{role}/ChangeHandler.cs", source)]);

        // Assert
        _ = Assert.Single(diagnostics, item => item.Id == "PORTIA204");
    }

    [Fact]
    public void ShouldRejectValueRecordGivenSettingsFolder()
    {
        // Arrange
        const string source = "namespace Shop.Core.Features.Orders.Settings; public sealed record Helper(int Days);";

        // Act
        var diagnostics = ApplicationAnalyzerCompilation.Analyze("Shop.Core", new ApplicationStructureAnalyzer(),
            [("Features/Orders/Settings/Helper.cs", source)]);

        // Assert
        _ = Assert.Single(diagnostics, item => item.Id == "PORTIA204");
    }

    [Fact]
    public void ShouldRejectExecutableBusinessMethodGivenCommonSerializationFolder()
    {
        // Arrange
        const string source = """
                              namespace Shop.Common.Features.Orders.Serialization;
                              public static class Helper
                              {
                                  public static System.Text.Json.JsonSerializerOptions Options { get; } = new();
                                  public static bool Approves() => true;
                              }
                              """;
        (string, string)[] files = [("Features/Orders/Serialization/Helper.cs", source)];

        // Act
        var placement = ApplicationAnalyzerCompilation.Analyze("Shop.Common", new ApplicationStructureAnalyzer(), files);
        var contract = ApplicationAnalyzerCompilation.Analyze("Shop.Common", [new ApplicationContractAnalyzer(), new ApplicationLayoutContractAnalyzer()], files);

        // Assert
        _ = Assert.Single(placement, item => item.Id == "PORTIA204");
        _ = Assert.Single(contract, item => item.Id == "PORTIA209");
    }

    [Theory]
    [InlineData("")]
    [InlineData("Ordering")]
    public void ShouldFollowAggregateCollaboratorsGivenCyclesAndSharedFeatureRules(string area)
    {
        // Arrange
        var rootFolder = area.Length == 0 ? "" : area + "/";
        var rootNamespace = area.Length == 0 ? "" : "." + area;
        var root = $$"""
                            using Cntryl.Portia;
                            using Shop.Core.Features.Orders.Aggregates.Entities;
                            namespace Shop.Core.Features.Orders.Aggregates{{rootNamespace}};
                            public sealed class Order(Uuid id, Line line) : Aggregate(id, new EventStreamAddress("shop", "orders", id.ToString()));
                            """;
        const string line = """
                            using Shop.Core.Features.Orders.Aggregates.Rules;
                            namespace Shop.Core.Features.Orders.Aggregates.Entities;
                            public sealed class Line { public bool Allows() => Calendar.Allows(); }
                            """;
        const string calendar = """
                                using Shop.Core.Features.Orders.Rules;
                                namespace Shop.Core.Features.Orders.Aggregates.Rules;
                                public static class Calendar { public static bool Allows() => Window.Allows() && Billing.Allows(); }
                                """;
        const string window = """
                              namespace Shop.Core.Features.Orders.Aggregates.Rules;
                              public static class Window { public static bool Allows() => true; public static bool Same() => Calendar.Allows(); }
                              """;
        const string shared = """
                              using Shop.Core.Features.Orders.Aggregates.Rules;
                              namespace Shop.Core.Features.Orders.Rules;
                              public static class Billing { public static bool Allows() => Unowned.Allows(); }
                              """;
        const string unowned = """
                               namespace Shop.Core.Features.Orders.Aggregates.Rules;
                               public static class Unowned { public static bool Allows() => true; }
                               """;

        // Act
        var diagnostics = ApplicationAnalyzerCompilation.Analyze("Shop.Core", new ApplicationStructureAnalyzer(),
        [
            ($"Features/Orders/Aggregates/{rootFolder}Order.cs", root),
            ("Features/Orders/Aggregates/Entities/Line.cs", line),
            ("Features/Orders/Aggregates/Rules/Calendar.cs", calendar),
            ("Features/Orders/Aggregates/Rules/Window.cs", window),
            ("Features/Orders/Rules/Billing.cs", shared),
            ("Features/Orders/Aggregates/Rules/Unowned.cs", unowned)
        ]);

        // Assert
        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal("PORTIA204", diagnostic.Id);
        Assert.EndsWith("/Unowned.cs", diagnostic.Location.SourceTree!.FilePath, StringComparison.Ordinal);
    }

    [Fact]
    public void ShouldRequireAggregateRootGivenAggregateFolder()
    {
        // Arrange
        const string source =
            "namespace Shop.Core.Features.Orders.Aggregates; public sealed class CancellationRule { public bool Allows(bool shipped) => !shipped; }";

        // Act
        var diagnostics = ApplicationAnalyzerCompilation.Analyze("Shop.Core", new ApplicationStructureAnalyzer(),
            [("Features/Orders/Aggregates/CancellationRule.cs", source)]);

        // Assert
        _ = Assert.Single(diagnostics, item => item.Id == "PORTIA204");
    }

    [Fact]
    public void ShouldAllowDirectlyReferencedCollaboratorGivenAggregateFolder()
    {
        // Arrange
        const string collaborator =
            "namespace Shop.Core.Features.Orders.Aggregates; public sealed class CancellationRule { public bool Allows(bool shipped) => !shipped; }";
        const string aggregate = """
                                 using Cntryl.Portia;
                                 using Rule = Shop.Core.Features.Orders.Aggregates.CancellationRule;
                                 namespace Shop.Core.Features.Orders.Aggregates;
                                 public sealed class Order(Uuid id, Rule rule) : Aggregate(id, new EventStreamAddress("shop", "orders", id.ToString()));
                                 """;

        // Act
        var diagnostics = ApplicationAnalyzerCompilation.Analyze("Shop.Core", new ApplicationStructureAnalyzer(),
        [
            ("Features/Orders/Aggregates/CancellationRule.cs", collaborator),
            ("Features/Orders/Aggregates/Order.cs", aggregate)
        ]);

        // Assert
        Assert.DoesNotContain(diagnostics, item => item.Id is "PORTIA203" or "PORTIA204");
    }

    [Fact]
    public void ShouldFollowRepeatedStaticValuesAndCallsGivenAggregateFormulas()
    {
        // Arrange
        const string scope = "namespace Shop.Core.Features.Orders.Aggregates;";
        const string aggregate = """
            using Cntryl.Portia;
            using Rule = Shop.Core.Features.Orders.Aggregates.Price;
            namespace Shop.Core.Features.Orders.Aggregates;
            public sealed class Order(Uuid id) : Aggregate(id, new EventStreamAddress("shop", "orders", id.ToString()))
            {
                public int Total => (Rule.Value + Rule.Value) + Price.Value;
                public int Adjusted => Rule.Value + Adjustment.Compute();
            }
            """;

        // Act
        var diagnostics = ApplicationAnalyzerCompilation.Analyze("Shop.Core", new ApplicationStructureAnalyzer(),
        [
            ("Features/Orders/Aggregates/Order.cs", aggregate),
            ("Features/Orders/Aggregates/Price.cs", scope + " internal static class Price { internal static int Value => 2; }"),
            ("Features/Orders/Aggregates/Adjustment.cs", scope + " internal static class Adjustment { internal static int Compute() => 3; }"),
            ("Features/Orders/Aggregates/Unused.cs", scope + " internal static class Unused { internal static int Value => 4; }")
        ]);

        // Assert
        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal("PORTIA204", diagnostic.Id);
        Assert.EndsWith("/Unused.cs", diagnostic.Location.SourceTree!.FilePath, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ShouldResolveActualQualifiersGivenRepeatedValuesWithShadowingAndIncompleteCode()
    {
        // Arrange
        const string directory = "/workspace/Shop.Core";
        const string scope = "namespace Shop.Core.Features.Orders.Aggregates;";
        const string aggregate = """
            using Cntryl.Portia;
            using Alias = Shop.Core.Features.Orders.Aggregates.AliasedRule;
            namespace Shop.Core.Features.Orders.Aggregates;
            public sealed class Order(Uuid id) : Aggregate(id, new EventStreamAddress("shop", "orders", id.ToString()))
            {
                public int Direct => DirectRule.Value + DirectRule.Value;
                public int Total()
                {
                    var Price = new ValueHolder();
                    return Price.Value + Price.Value + Alias.Value + Incomplete.Missing;
                }
                public int BeforeDeclaration()
                {
                    int total = FuturePrice.Value + FuturePrice.Value;
                    var FuturePrice = new ValueHolder();
                    return total;
                }
                sealed class ValueHolder { public int Value => 1; }
            }
            """;
        var compilation = ApplicationAnalyzerCompilation.Create("Shop.Core",
        [
            ("Features/Orders/Aggregates/Order.cs", aggregate),
            ("Features/Orders/Aggregates/Price.cs", scope + " internal static class Price { public static int Value => 2; }"),
            ("Features/Orders/Aggregates/FuturePrice.cs", scope + " internal static class FuturePrice { public static int Value => 2; }"),
            ("Features/Orders/Aggregates/DirectRule.cs", scope + " internal static class DirectRule { public static int Value => 3; }"),
            ("Features/Orders/Aggregates/AliasedRule.cs", scope + " internal static class AliasedRule { public static int Value => 4; }"),
            ("Features/Orders/Aggregates/Incomplete.cs", scope + " internal static class Incomplete;")
        ], directory);
        var driver = compilation.WithAnalyzers([new ApplicationStructureAnalyzer()],
            ApplicationAnalyzerCompilation.Options("Shop.Core", directory));

        // Act
        var diagnostics = await driver.GetAnalyzerDiagnosticsAsync(TestContext.Current.CancellationToken);

        // Assert
        Assert.All(diagnostics, diagnostic => Assert.Equal("PORTIA204", diagnostic.Id));
        Assert.Equal(["FuturePrice.cs", "Price.cs"], diagnostics.Select(diagnostic =>
            Path.GetFileName(diagnostic.Location.SourceTree!.FilePath)).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task ShouldRefreshOwnershipGivenAnEditedPartialHelper()
    {
        // Arrange
        var (compilation, directory) = PartialOwnershipFixture();
        var options = ApplicationAnalyzerCompilation.Options("Shop.Core", directory);
        var analyzer = new ApplicationStructureAnalyzer();
        var helper = compilation.SyntaxTrees.Single(tree => tree.FilePath.EndsWith("/Rule.cs", StringComparison.Ordinal));
        var part = compilation.SyntaxTrees.Single(tree => tree.FilePath.EndsWith("/Order.Rules.cs", StringComparison.Ordinal));
        var token = TestContext.Current.CancellationToken;
        var baseline = await compilation.WithAnalyzers([analyzer], options)
            .GetAnalyzerSemanticDiagnosticsAsync(compilation.GetSemanticModel(helper), null, token);
        Assert.Empty(baseline);
        var edited = compilation.ReplaceSyntaxTree(part, part.WithChangedText(SourceText.From(
            part.GetText(token).ToString().Replace("Alias.Allows()", "true", StringComparison.Ordinal))));

        // Act
        var diagnostics = await edited.WithAnalyzers([analyzer], options)
            .GetAnalyzerSemanticDiagnosticsAsync(edited.GetSemanticModel(helper), null, token);

        // Assert
        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal("PORTIA204", diagnostic.Id);
        Assert.Same(helper, diagnostic.Location.SourceTree);
        Assert.Equal("Rule", helper.GetText(token).ToString(diagnostic.Location.SourceSpan));
    }

    [Fact]
    public async Task ShouldFindMisplacedHelperGivenCanceledRequestAndRetry()
    {
        // Arrange
        var (compilation, directory) = PartialOwnershipFixture();
        var helper = compilation.SyntaxTrees.Single(tree => tree.FilePath.EndsWith("/Unused.cs", StringComparison.Ordinal));
        var driver = compilation.WithAnalyzers([new ApplicationStructureAnalyzer()],
            ApplicationAnalyzerCompilation.Options("Shop.Core", directory));
        var model = compilation.GetSemanticModel(helper);
        using var canceled = new CancellationTokenSource();
        await canceled.CancelAsync();
        var cancellation = await Record.ExceptionAsync(() => driver.GetAnalyzerSemanticDiagnosticsAsync(model, null, canceled.Token));
        Assert.IsAssignableFrom<OperationCanceledException>(cancellation);

        // Act
        var diagnostics = await driver.GetAnalyzerSemanticDiagnosticsAsync(model, null, TestContext.Current.CancellationToken);

        // Assert
        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal("PORTIA204", diagnostic.Id);
        Assert.Same(helper, diagnostic.Location.SourceTree);
    }

    static (CSharpCompilation Compilation, string Directory) PartialOwnershipFixture()
    {
        const string directory = "/workspace/Shop.Core";
        return (ApplicationAnalyzerCompilation.Create("Shop.Core",
        [
            ("Features/Orders/Aggregates/Order.cs", """
                using Cntryl.Portia;
                namespace Shop.Core.Features.Orders.Aggregates;
                public sealed partial class Order(Uuid id) : Aggregate(id, new EventStreamAddress("shop", "orders", id.ToString()));
                """),
            ("Features/Orders/Aggregates/Order.Rules.cs", """
                using Alias = Shop.Core.Features.Orders.Aggregates.Rule;
                namespace Shop.Core.Features.Orders.Aggregates;
                public sealed partial class Order { public bool CanPost() => Alias.Allows(); }
                """),
            ("Features/Orders/Aggregates/Rule.cs", """
                namespace Shop.Core.Features.Orders.Aggregates;
                internal static class Rule { internal static bool Allows() => true; }
                """),
            ("Features/Orders/Aggregates/Unused.cs", """
                namespace Shop.Core.Features.Orders.Aggregates;
                internal static class Unused;
                """)
        ], directory), directory);
    }

    [Fact]
    public void ShouldAllowExecutionHelperGivenAnAggregateAlsoReferencesIt()
    {
        // Arrange
        const string collaborator =
            "namespace Shop.Core.Features.Orders.Execution; public sealed class CancellationRule { public bool Allows(bool shipped) => !shipped; }";
        const string aggregate = """
                                 using Cntryl.Portia;
                                 using Shop.Core.Features.Orders.Execution;
                                 namespace Shop.Core.Features.Orders.Aggregates;
                                 public sealed class Order(Uuid id, CancellationRule rule) : Aggregate(id, new EventStreamAddress("shop", "orders", id.ToString()));
                                 """;

        // Act
        var diagnostics = ApplicationAnalyzerCompilation.Analyze("Shop.Core", new ApplicationStructureAnalyzer(),
        [
            ("Features/Orders/Execution/CancellationRule.cs", collaborator),
            ("Features/Orders/Aggregates/Order.cs", aggregate)
        ]);

        // Assert
        Assert.Empty(diagnostics);
    }

    [Fact]
    public void ShouldAllowUnownedBehaviorHelperGivenExecutionFolder()
    {
        // Arrange
        const string source =
            "namespace Shop.Core.Features.Orders.Execution; public sealed class OrderCoordinator { public void Run() { } }";

        // Act
        var diagnostics = ApplicationAnalyzerCompilation.Analyze("Shop.Core", new ApplicationStructureAnalyzer(),
            [("Features/Orders/Execution/OrderCoordinator.cs", source)]);

        // Assert
        Assert.DoesNotContain(diagnostics, item => item.Id is "PORTIA203" or "PORTIA204");
    }

    [Fact]
    public void ShouldAllowDataOnlyModelGivenAutoProperties()
    {
        // Arrange
        const string source =
            "namespace Shop.Common.Features.Orders.Models; public sealed record OrderView(string Number);";

        // Act
        var diagnostics = ApplicationAnalyzerCompilation.Analyze("Shop.Common", new ApplicationStructureAnalyzer(),
            [("Features/Orders/Models/OrderView.cs", source)]);

        // Assert
        Assert.DoesNotContain(diagnostics, item => item.Id == "PORTIA204");
    }

    [Fact]
    public void ShouldAllowSafeStringRepresentationGivenValueRecord()
    {
        // Arrange
        const string source = """
                              namespace Shop.Common.Features.Orders.Values;
                              public sealed record Secret
                              {
                                  public override string ToString() => "Secret { [REDACTED] }";
                              }
                              """;

        // Act
        var diagnostics = ApplicationAnalyzerCompilation.Analyze("Shop.Common", new ApplicationStructureAnalyzer(),
            [("Features/Orders/Values/Secret.cs", source)]);

        // Assert
        Assert.DoesNotContain(diagnostics, item => item.Id == "PORTIA204");
    }

    [Fact]
    public void ShouldAllowEnumModelGivenConstantDataShape()
    {
        // Arrange
        const string source = "namespace Shop.Common.Features.Orders.Models; public enum OrderState { New, Paid }";

        // Act
        var diagnostics = ApplicationAnalyzerCompilation.Analyze("Shop.Common", new ApplicationStructureAnalyzer(),
            [("Features/Orders/Models/OrderState.cs", source)]);

        // Assert
        Assert.DoesNotContain(diagnostics, item => item.Id == "PORTIA204");
    }

    [Theory]
    [InlineData("public sealed class OrderView;")]
    [InlineData("public sealed class OrderView { public static string Name { get; } }")]
    public void ShouldRequireModelDataEvidenceGivenModelFolder(string declaration)
    {
        // Arrange
        var source = $"namespace Shop.Common.Features.Orders.Models; {declaration}";

        // Act
        var diagnostics = ApplicationAnalyzerCompilation.Analyze("Shop.Common", new ApplicationStructureAnalyzer(),
            [("Features/Orders/Models/OrderView.cs", source)]);

        // Assert
        _ = Assert.Single(diagnostics, item => item.Id == "PORTIA204");
    }

    [Theory]
    [InlineData("public sealed class OrderView { public string Number => \"1\"; }")]
    [InlineData("public sealed class OrderView { public void Normalize() { } }")]
    [InlineData("public sealed class OrderView { public event System.Action? Changed; }")]
    public void ShouldRejectExecutableModelShapeGivenModelFolder(string declaration)
    {
        // Arrange
        var source = $"namespace Shop.Common.Features.Orders.Models; {declaration}";

        // Act
        var diagnostics = ApplicationAnalyzerCompilation.Analyze("Shop.Common", new ApplicationStructureAnalyzer(),
            [("Features/Orders/Models/OrderView.cs", source)]);

        // Assert
        _ = Assert.Single(diagnostics, item => item.Id == "PORTIA204");
    }

    [Fact]
    public void ShouldKeepOwnershipWithinFeatureGivenReferenceFromAnotherAggregate()
    {
        // Arrange
        const string rule = "namespace Shop.Core.Features.Orders.Aggregates; public sealed class CancellationRule;";
        const string aggregate = """
                                 using Cntryl.Portia;
                                 using Shop.Core.Features.Orders.Aggregates;
                                 namespace Shop.Core.Features.Other.Aggregates;
                                 public sealed class Other(Uuid id, CancellationRule rule) : Aggregate(id, new EventStreamAddress("shop", "other", id.ToString()));
                                 """;

        // Act
        var diagnostics = ApplicationAnalyzerCompilation.Analyze("Shop.Core", new ApplicationStructureAnalyzer(),
        [
            ("Features/Orders/Aggregates/CancellationRule.cs", rule), ("Features/Other/Aggregates/Other.cs", aggregate)
        ]);

        // Assert
        var diagnostic = Assert.Single(diagnostics, item => item.Id == "PORTIA204");
        Assert.Contains("CancellationRule", diagnostic.GetMessage(System.Globalization.CultureInfo.InvariantCulture),
            StringComparison.Ordinal);
    }

    [Fact]
    public void ShouldRequireRepositoryContractGivenAggregateInSameFeature()
    {
        // Arrange
        const string contract = "namespace Shop.Core.Features.Orders.Ports; public interface IOrders;";
        const string repository =
            "using Shop.Core.Features.Orders.Ports; namespace Shop.Core.Features.Orders.Repositories; public sealed class Orders : IOrders;";

        // Act
        var diagnostics = ApplicationAnalyzerCompilation.Analyze("Shop.Core", new ApplicationStructureAnalyzer(),
            [("Features/Orders/Ports/IOrders.cs", contract), ("Features/Orders/Repositories/Orders.cs", repository)]);

        // Assert
        Assert.DoesNotContain(diagnostics, item => item.Id == "PORTIA204");
    }

    [Fact]
    public void ShouldReportMultipleRequestsGivenCombinedHandler()
    {
        // Arrange
        const string source = """
                              using Cntryl.Portia;
                              namespace Shop.Core.Features.Orders.Handlers;
                              public interface IOrderHandler : IRequestHandler<IRequest>, IRequestHandler<IRequest<int>, int>;
                              """;

        // Act
        var diagnostics = ApplicationAnalyzerCompilation.Analyze("Shop.Core", new ApplicationStructureAnalyzer(),
            [("Features/Orders/Handlers/IOrderHandler.cs", source)]);

        // Assert
        _ = Assert.Single(diagnostics, item => item.Id == "PORTIA205");
    }

    [Theory]
    [InlineData("Shop.Persistence")]
    [InlineData("Shop.Persistence.Cassie")]
    public void ShouldRejectPersistenceProjectGivenPortiaOwnedStores(string project)
    {
        // Arrange
        var source = $"namespace {project}; public class Store;";

        // Act
        var diagnostics =
            ApplicationAnalyzerCompilation.Analyze(project, new ApplicationStructureAnalyzer(), [("Store.cs", source)]);

        // Assert
        _ = Assert.Single(diagnostics, item => item.Id == "PORTIA213");
    }

    [Fact]
    public void ShouldAcceptMcpHostGivenMcpRole()
    {
        // Arrange
        const string source = "public static class McpComposition { }";

        // Act
        var diagnostics =
            ApplicationAnalyzerCompilation.Analyze("Shop.Mcp", new ApplicationStructureAnalyzer(),
                [("McpComposition.cs", source)]);

        // Assert
        Assert.DoesNotContain(diagnostics, item => item.Id == "PORTIA213");
    }

    [Theory]
    [InlineData("Api")]
    [InlineData("Worker")]
    [InlineData("Mcp")]
    [InlineData("Common")]
    [InlineData("Core")]
    [InlineData("Host")]
    [InlineData("Shared")]
    [InlineData("Adapter")]
    public void ShouldAcceptExplicitPortiaProjectRoleGivenValidRole(string role)
    {
        // Arrange
        const string source = "public static class Composition { }";

        // Act
        var diagnostics =
            ApplicationAnalyzerCompilation.Analyze("Shop.Shared.Hosting", new ApplicationStructureAnalyzer(),
                [("Composition.cs", source)], projectRole: role);

        // Assert
        Assert.DoesNotContain(diagnostics, item => item.Id == "PORTIA213");
    }

    [Fact]
    public void ShouldRejectUnknownExplicitPortiaProjectRoleGivenPersistenceRole()
    {
        // Arrange
        const string source = "public static class Composition { }";

        // Act
        var diagnostics =
            ApplicationAnalyzerCompilation.Analyze("Shop.Persistence", new ApplicationStructureAnalyzer(),
                [("Composition.cs", source)], projectRole: "Persistence");

        // Assert
        _ = Assert.Single(diagnostics, item => item.Id == "PORTIA213");
    }

    [Theory]
    [InlineData("Mcp")]
    [InlineData("Host")]
    [InlineData("Shared")]
    public void ShouldAcceptEditorConfigProjectRoleGivenValidRole(string role)
    {
        // Arrange
        const string source = "public static class Composition { }";

        // Act
        var diagnostics =
            ApplicationAnalyzerCompilation.Analyze("Shop.Shared.Hosting", new ApplicationStructureAnalyzer(),
                [("Composition.cs", source)], editorConfigProjectRole: role);

        // Assert
        Assert.DoesNotContain(diagnostics, item => item.Id == "PORTIA213");
    }

    [Fact]
    public void ShouldPreferMsBuildProjectRoleOverEditorConfigGivenConflict()
    {
        // Arrange
        const string source = "public static class Composition { }";

        // Act
        var msBuildMcp =
            ApplicationAnalyzerCompilation.Analyze("Shop.Shared.Hosting", new ApplicationStructureAnalyzer(),
                [("Composition.cs", source)], projectRole: "Mcp", editorConfigProjectRole: "Persistence");

        // Assert
        Assert.DoesNotContain(msBuildMcp, item => item.Id == "PORTIA213");
    }

    [Theory]
    [InlineData(false, "Price.cs")]
    [InlineData(true, "Price.g.cs")]
    public void ShouldSkipConventionsGivenDisabledOrGeneratedCode(bool enabled, string filename)
    {
        // Arrange
        const string source = "public record Price; public record Currency;";

        // Act
        var diagnostics = ApplicationAnalyzerCompilation.Analyze("Shop.Core", new ApplicationStructureAnalyzer(),
            [(filename, source)], enabled: enabled);

        // Assert
        Assert.Empty(diagnostics);
    }

    [Fact]
    public void ShouldHonorRootNamespaceGivenWindowsPaths()
    {
        // Arrange
        const string source = "namespace Acme.Shop.Core.Features.Orders.Values; public record Price;";

        // Act
        var diagnostics = ApplicationAnalyzerCompilation.Analyze("Shop.Core", new ApplicationStructureAnalyzer(),
            [("Features\\Orders\\Values\\Price.cs", source)], rootNamespace: "Acme.Shop.Core",
            projectDirectory: "C:\\workspace\\Shop.Core");

        // Assert
        Assert.Empty(diagnostics);
    }

    [Fact]
    public void ShouldAcceptAggregatesGivenManyOperationsRaisingTheSameEventType()
    {
        // Arrange
        const string shared = "namespace Shop.Core.Features.Orders.Events; public sealed record AddressChanged : Cntryl.Portia.DomainEvent;";
        var operations = string.Join("\n", Enumerable.Range(1, 14).Select(i =>
            $"public void ChangeAddress{i}() => RaiseEvent(new AddressChanged());"));
        string[] rootNames = ["Order", "Shipment"];
        var files = rootNames.Select(name =>
            ($"Features/Orders/Aggregates/{name}.cs", $$"""
                using Cntryl.Portia;
                using Shop.Core.Features.Orders.Events;
                namespace Shop.Core.Features.Orders.Aggregates;
                public sealed class {{name}} : Aggregate
                {
                    public {{name}}(Uuid id) : base(id, new EventStreamAddress("shop", "{{name}}", id.ToString()))
                        => On<AddressChanged>(_ => { });
                    {{operations}}
                }
                """)).Append(("Features/Orders/Events/AddressChanged.cs", shared)).ToArray();

        // Act
        var diagnostics = ApplicationAnalyzerCompilation.Analyze("Shop.Core", new ApplicationStructureAnalyzer(), files);

        // Assert
        Assert.Empty(diagnostics);
    }

    [Fact]
    public void ShouldHonorSuppressionGivenPragma()
    {
        // Arrange
        const string source = """
                              #pragma warning disable PORTIA200
                              namespace Shop.Core.Features.Orders.Values;
                              public record Price;
                              public record Currency;
                              """;

        // Act
        var diagnostics = ApplicationAnalyzerCompilation.Analyze("Shop.Core", new ApplicationStructureAnalyzer(),
            [("Features/Orders/Values/Price.cs", source)]);

        // Assert
        Assert.Empty(diagnostics);
    }

    [Fact]
    public void ShouldSkipFolderInferenceGivenLinkedSourceOutsideProject()
    {
        // Arrange
        const string source = "namespace Shop.Core.Features.Orders.Values; public record Price;";

        // Act
        var diagnostics = ApplicationAnalyzerCompilation.Analyze("Shop.Core", new ApplicationStructureAnalyzer(),
            [("/shared/Price.cs", source)]);

        // Assert
        Assert.Empty(diagnostics);
    }

    [Theory]
    [InlineData("Repositories", "public interface IOrders;", "IOrders")]
    [InlineData("Ports", "public interface IPaymentGateway;", "IPaymentGateway")]
    [InlineData("Values", "public readonly record struct Price(decimal Amount);", "Price")]
    public void ShouldAllowOwnedTypeGivenCorrectCoreFolder(string folder, string declaration, string name)
    {
        // Arrange
        var source = $"namespace Shop.Core.Features.Orders.{folder}; {declaration}";

        // Act
        var diagnostics = ApplicationAnalyzerCompilation.Analyze("Shop.Core", new ApplicationStructureAnalyzer(),
            [($"Features/Orders/{folder}/{name}.cs", source)]);

        // Assert
        Assert.Empty(diagnostics);
    }

    [Theory]
    [InlineData("Ports")]
    [InlineData("Repositories")]
    public void ShouldAcceptRepositoryGivenAdapterProject(string folder)
    {
        // Arrange
        var port = GeneratorCompilation.ReferenceNamed("Shop.Core",
            $"namespace Shop.Core.Features.Orders.{folder} {{ public interface IOrderRepository; }}");
        var source = $$"""
                       namespace Shop.Adapters.Cassie.Features.Orders.Repositories;
                       public sealed class CassieOrderRepository : Shop.Core.Features.Orders.{{folder}}.IOrderRepository;
                       """;

        // Act
        var diagnostics = ApplicationAnalyzerCompilation.Analyze("Shop.Adapters.Cassie",
            new ApplicationStructureAnalyzer(),
            [("Features/Orders/Repositories/CassieOrderRepository.cs", source)], references: [port]);

        // Assert
        Assert.DoesNotContain(diagnostics, item => item.Id is "PORTIA203" or "PORTIA204" or "PORTIA213");
    }

    [Fact]
    public void ShouldAllowHostingExtensionGivenAdapterServiceRegistration()
    {
        // Arrange
        const string path = "Hosting/OrderHostingExtensions.cs";
        const string source = """
                              using Microsoft.Extensions.DependencyInjection;
                              namespace Shop.Adapters.Cassie.Hosting;
                              public static class OrderHostingExtensions
                              {
                                  public static IServiceCollection AddOrderRepositories(this IServiceCollection services) => services;
                              }
                              """;

        // Act
        var diagnostics = ApplicationAnalyzerCompilation.Analyze("Shop.Adapters.Cassie",
            new ApplicationStructureAnalyzer(), [(path, source)]);

        // Assert
        Assert.DoesNotContain(diagnostics, item => item.Id is "PORTIA203" or "PORTIA204");
    }

    [Fact]
    public void ShouldAllowSqlSupportGivenAdapterRepositoryFolder()
    {
        // Arrange
        const string path = "Features/Shared/Repositories/DbCommandParameters.cs";
        const string source = """
                              namespace Shop.Adapters.Cassie.Features.Shared.Repositories;
                              public static class DbCommandParameters
                              {
                                  public static void Add(System.Data.Common.DbCommand command, string name) { }
                              }
                              """;

        // Act
        var diagnostics = ApplicationAnalyzerCompilation.Analyze("Shop.Adapters.Cassie",
            new ApplicationStructureAnalyzer(), [(path, source)]);

        // Assert
        Assert.DoesNotContain(diagnostics, item => item.Id == "PORTIA204");
    }

    [Theory]
    [InlineData("Helpers/Helper.cs", "namespace Shop.Adapters.Cassie.Helpers; public static class Helper;", "PORTIA203")]
    [InlineData("Features/Orders/Handlers/Helper.cs", "namespace Shop.Adapters.Cassie.Features.Orders.Handlers; public static class Helper;", "PORTIA203")]
    [InlineData("Features/Orders/Execution/Helper.cs", "namespace Shop.Adapters.Cassie.Features.Orders.Execution; public static class Helper;", "PORTIA203")]
    [InlineData("Features/Orders/Repositories/Helper.cs", "namespace Shop.Adapters.Cassie.Features.Orders.Repositories; public interface Helper : Cntryl.Portia.IProjectorHandler<Cntryl.Portia.DomainEvent>;", "PORTIA204")]
    [InlineData("Features/Orders/Repositories/Helper.cs", "namespace Shop.Adapters.Cassie.Features.Orders.Repositories; public static class Helper { public static Cntryl.Portia.PortiaBuilder Compose(Cntryl.Portia.PortiaBuilder portia) => portia; }", "PORTIA204")]
    [InlineData("Features/Orders/Repositories/Helper.cs", "namespace Shop.Adapters.Cassie.Features.Orders.Repositories; public interface Helper : Cntryl.Portia.IBootstrapHandler;", "PORTIA204")]
    public void ShouldReportMisplacedTypeGivenAdapterProject(string path, string source, string expected)
    {
        // Arrange

        // Act
        var diagnostics = ApplicationAnalyzerCompilation.Analyze("Shop.Adapters.Cassie",
            new ApplicationStructureAnalyzer(), [(path, source)]);

        // Assert
        var diagnostic = Assert.Single(diagnostics, item => item.Id == expected);

        if (expected == "PORTIA204")
        {
            var message = diagnostic.GetMessage(System.Globalization.CultureInfo.InvariantCulture);
            Assert.Contains("provider helpers", message, StringComparison.Ordinal);
            Assert.Contains("Hosting", message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void ShouldAllowNonStaticSchemaHelperGivenAdapterRepositoryFolder()
    {
        // Arrange
        const string source = """
                              namespace Shop.Adapters.Cassie.Features.Shared.Repositories;
                              public sealed class Schema : IAdapterSchema;
                              """;

        // Act
        var diagnostics = ApplicationAnalyzerCompilation.Analyze("Shop.Adapters.Cassie",
            new ApplicationStructureAnalyzer(),
            [
                ("Features/Shared/Repositories/Schema.cs", source),
                ("Features/Shared/Repositories/IAdapterSchema.cs",
                    "namespace Shop.Adapters.Cassie.Features.Shared.Repositories; public interface IAdapterSchema;")
            ]);

        // Assert
        Assert.DoesNotContain(diagnostics, item => item.Id is "PORTIA203" or "PORTIA204");
    }

    [Theory]
    [InlineData("Shop.Host", "Handler")]
    [InlineData("Shop.Shared", "Handler")]
    [InlineData("Shop.Api", "Projector")]
    [InlineData("Shop.Host", "Projector")]
    [InlineData("Shop.Host", "Reactor")]
    [InlineData("Shop.Worker", "Reactor")]
    [InlineData("Shop.Host", "Bootstrap")]
    [InlineData("Shop.Shared", "Bootstrap")]
    [InlineData("Shop.Mcp", "Bootstrap")]
    public void ShouldReportBusinessComponentGivenHostOrSharedProject(string project, string component)
    {
        // Arrange
        var source = component switch
        {
            "Handler" => """
                         using Cntryl.Portia;
                         namespace Shop.Host;
                         public interface Open : IRequestHandler<IRequest>;
                         """,
            "Projector" => """
                           using Cntryl.Portia;
                           namespace Shop.Host;
                           public interface Open : IProjectorHandler<DomainEvent>;
                           """,
            "Reactor" => """
                         using Cntryl.Portia;
                         namespace Shop.Host;
                         public interface Open : IReactorHandler<DomainEvent>;
                         """,
            _ => """
                 using Cntryl.Portia;
                 namespace Shop.Host;
                 public interface Open : IBootstrapHandler;
                 """
        };

        // Act
        var diagnostics = ApplicationAnalyzerCompilation.Analyze(project, new ApplicationStructureAnalyzer(),
            [("Open.cs", source.Replace("namespace Shop.Host;", $"namespace {project};", StringComparison.Ordinal))]);

        // Assert
        _ = Assert.Single(diagnostics, item => item.Id == "PORTIA204");
    }
}
