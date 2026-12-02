using System.Globalization;
using Microsoft.CodeAnalysis;

namespace Cntryl.Portia.Consumer;

public sealed class CompilerContractRegressionTests
{
    [Theory]
    [InlineData("Command", "_ = value.ExpectDenied();")]
    [InlineData("Query", "_ = value.ExpectDenied();")]
    [InlineData("Feed", "_ = value.ExpectDenied();")]
    [InlineData("Command", "Action run = () => value.ExpectDenied(); run();")]
    [InlineData("Query", "Action run = () => (value.ExpectDenied()); run();")]
    [InlineData("Feed", "Action run = () => value.ExpectDenied(); run();")]
    public void ShouldDiagnoseDiscardedAugmentationGivenAwaitedOriginalScenario(string request, string discard)
    {
        // Arrange
        var source = $$"""
                       using System;
                       using System.Threading.Tasks;
                       using Cntryl.Portia;
                       using Cntryl.Portia.Testing;
                       public sealed record Command : IRequest;
                       public sealed record Query : IRequest<string>;
                       public sealed record Feed : IStreamRequest<string>;
                       public static class Tests
                       {
                           public static async Task Run(IServiceProvider services)
                           {
                               var value = RequestScenario.For(services).When(new {{request}}());
                               {{discard}}
                               await value;
                           }
                       }
                       """;

        // Act
        var diagnostics = GeneratorCompilation.Diagnostics(source, new ScenarioObservationAnalyzer());

        // Assert
        var diagnostic = Assert.Single(diagnostics, d => d.Id == "PORTIA107");
        Assert.Equal("DiagnosticScenario.cs", diagnostic.Location.GetLineSpan().Path);
        Assert.Contains("assert", diagnostic.GetMessage(CultureInfo.InvariantCulture), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(
        "Func<IEndpointRouteBuilder, string, IEndpointConventionBuilder> map = PortiaEndpointRouteBuilderExtensions.MapPortiaGet<Command>;")]
    [InlineData(
        "Func<IEndpointRouteBuilder, string, IEndpointConventionBuilder> map = PortiaEndpointRouteBuilderExtensions.MapPortiaPost<Query, string>;")]
    [InlineData(
        "Func<IEndpointRouteBuilder, string, IEndpointConventionBuilder> map = PortiaEndpointRouteBuilderExtensions.MapPortiaGetStream<Feed, string>;")]
    [InlineData(
        "Func<IEndpointRouteBuilder, string, IEndpointConventionBuilder> map = PortiaEndpointRouteBuilderExtensions.MapPortiaGetSse<Feed, string>;")]
    [InlineData(
        "Func<IEndpointRouteBuilder, string, Action<PortiaEndpointConfiguration<Command>>, IEndpointConventionBuilder> map = PortiaEndpointRouteBuilderExtensions.MapPortiaPost<Command>;")]
    [InlineData(
        "Func<IEndpointRouteBuilder, string, Action<PortiaEndpointConfiguration<Query, string>>, IEndpointConventionBuilder> map = PortiaEndpointRouteBuilderExtensions.MapPortiaPost<Query, string>;")]
    [InlineData(
        "Func<IEndpointRouteBuilder, string, Action<PortiaStreamingEndpointConfiguration<Feed>>, IEndpointConventionBuilder> map = PortiaEndpointRouteBuilderExtensions.MapPortiaGetSse<Feed, string>;")]
    [InlineData(
        "System.Linq.Expressions.Expression<Func<IEndpointRouteBuilder, IEndpointConventionBuilder>> map = routes => routes.MapPortiaGet<Command>(\"/query\");")]
    public void ShouldDiagnoseMappingGivenUnsupportedHttpMappingForm(string statement)
    {
        // Arrange
        var source = $$"""
                       using System;
                       using Cntryl.Portia;
                       using Microsoft.AspNetCore.Builder;
                       using Microsoft.AspNetCore.Routing;
                       using static Cntryl.Portia.PortiaEndpointRouteBuilderExtensions;
                       public sealed record Command : IRequest, ICallable;
                       public sealed record Query : IRequest<string>, ICallable;
                       public sealed record Feed : IStreamRequest<string>, ICallable;
                       public static class Endpoints { public static void Configure() { {{statement}} } }
                       """;

        // Act
        var diagnostics = GeneratorCompilation.OutputDiagnostics(source, new RequestHttpBindingGenerator());

        // Assert
        var diagnostic = Assert.Single(diagnostics, d => d.Id == "PORTIA016");
        Assert.DoesNotContain(diagnostics, d => d.Severity == DiagnosticSeverity.Error && d.Id != "PORTIA016");
        Assert.Contains("direct", diagnostic.GetMessage(CultureInfo.InvariantCulture),
            StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ShouldCompileGivenStaticImportAndValidExtensionCall()
    {
        // Arrange
        const string endpoints = """
                                 public static class Endpoints { public static void Configure(IEndpointRouteBuilder routes) =>
                                     routes.MapPortiaGet<Command>("/query"); }
                                 """;

        // Act
        var valid = GeneratorCompilation.OutputDiagnostics(StaticImportPrefix + endpoints,
            new RequestHttpBindingGenerator());

        // Assert
        Assert.DoesNotContain(valid, d => d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void ShouldLeaveCompilerDiagnosticGivenStaticImportAndBareMethodGroup()
    {
        // Arrange
        const string endpoints = """
                                 public static class Endpoints { public static void Configure() {
                                     Func<IEndpointRouteBuilder, string, IEndpointConventionBuilder> map = MapPortiaGet<Command>;
                                 } }
                                 """;

        // Act
        var invalid =
            GeneratorCompilation.OutputDiagnostics(StaticImportPrefix + endpoints, new RequestHttpBindingGenerator());

        // Assert
        Assert.Single(invalid, d => d.Id == "CS0103");
    }

    const string StaticImportPrefix = """
                                      using System;
                                      using Cntryl.Portia;
                                      using Microsoft.AspNetCore.Builder;
                                      using Microsoft.AspNetCore.Routing;
                                      using static Cntryl.Portia.PortiaEndpointRouteBuilderExtensions;
                                      public sealed record Command : IRequest, ICallable;
                                      """;

    /// <summary>Output is independent of declaration order, and namespaces that differ only by '_' and '.' stay distinct.</summary>
    [Fact]
    public void ShouldProduceSameJsonMetadataGivenReorderedDeclarations()
    {
        // Arrange
        const string first = "namespace App_A { public sealed record Payload(int Count); }";
        const string second = "namespace App.A { public sealed record Payload(string Name); }";

        // Act
        var firstThenSecond = GeneratorCompilation.GeneratedSource(first + second, new PortiaJsonMetadataGenerator());
        var secondThenFirst = GeneratorCompilation.GeneratedSource(second + first, new PortiaJsonMetadataGenerator());

        // Assert
        Assert.Equal(firstThenSecond, secondThenFirst);
        Assert.Contains("class PortiaJson_App__A", firstThenSecond, StringComparison.Ordinal);
        Assert.Contains("class PortiaJson_App_A", firstThenSecond, StringComparison.Ordinal);
    }

    [Fact]
    public void ShouldKeepExplicitExecutionAndSuppressionsGivenRetainedCallbacks()
    {
        // Arrange
        const string source = """
                              using System;
                              using System.Threading.Tasks;
                              using Cntryl.Portia;
                              using Cntryl.Portia.Testing;
                              public sealed record Command : IRequest;
                              public static class Tests
                              {
                                  public static async Task Run(IServiceProvider services)
                                  {
                                      var value = RequestScenario.For(services).When(new Command());
                                      Func<RequestExpectations> callback = () => value.ExpectDenied();
                                      RequestExpectations _;
                                      _ = value.ExpectDenied();
                                      await _.AsTask();
                                      await callback();
                              #pragma warning disable PORTIA107
                                      _ = RequestScenario.For(services).When(new Command()).ExpectDenied();
                              #pragma warning restore PORTIA107
                                      Action executed = () => value.ExpectDenied().AsTask();
                                      executed();
                                  }
                              }
                              """;

        // Act
        var diagnostics = GeneratorCompilation.Diagnostics(source, new ScenarioObservationAnalyzer());

        // Assert
        Assert.DoesNotContain(diagnostics, d => d.Id == "PORTIA107");
    }

    [Fact]
    public void ShouldCompileGivenHttpDocumentationReferencesWithoutInterception()
    {
        // Arrange
        const string source = """
                              using Cntryl.Portia;
                              using Microsoft.AspNetCore.Routing;
                              public sealed record Command : IRequest, ICallable;
                              /// <summary>See <see cref="PortiaEndpointRouteBuilderExtensions.MapPortiaGet{Command}(IEndpointRouteBuilder, string)"/>.</summary>
                              public static class Documentation { }
                              """;

        // Act
        var diagnostics = GeneratorCompilation.OutputDiagnostics(source, new RequestHttpBindingGenerator());

        // Assert
        Assert.DoesNotContain(diagnostics, d => d.Severity == DiagnosticSeverity.Error);
    }

}
