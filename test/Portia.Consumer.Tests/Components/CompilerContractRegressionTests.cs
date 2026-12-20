using System.Globalization;
using Microsoft.CodeAnalysis;

namespace Cntryl.Portia.Consumer;

public sealed class CompilerContractRegressionTests
{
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
                       [RequestTransport("callable")]
                       public sealed record Command : IRequest;
                       [RequestTransport("callable")]
                       public sealed record Query : IRequest<string>;
                       [RequestTransport("callable")]
                       public sealed record Feed : IStreamRequest<string>;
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
                                      [RequestTransport("callable")]
                                      public sealed record Command : IRequest;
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
    public void ShouldCompileGivenHttpDocumentationReferencesWithoutInterception()
    {
        // Arrange
        const string source = """
                              using Cntryl.Portia;
                              using Microsoft.AspNetCore.Routing;
                              [RequestTransport("callable")]
                              public sealed record Command : IRequest;
                              /// <summary>See <see cref="PortiaEndpointRouteBuilderExtensions.MapPortiaGet{Command}(IEndpointRouteBuilder, string)"/>.</summary>
                              public static class Documentation { }
                              """;

        // Act
        var diagnostics = GeneratorCompilation.OutputDiagnostics(source, new RequestHttpBindingGenerator());

        // Assert
        Assert.DoesNotContain(diagnostics, d => d.Severity == DiagnosticSeverity.Error);
    }

}
