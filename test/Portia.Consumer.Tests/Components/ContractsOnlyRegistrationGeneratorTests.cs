using Cntryl.Portia.Compiler.Benchmarks;
using Microsoft.CodeAnalysis.CSharp;
using CompilerApplicationFixture = Cntryl.Portia.Compiler.Benchmarks.ApplicationFixture;

namespace Cntryl.Portia.Consumer;

public sealed class ContractsOnlyRegistrationGeneratorTests
{
    [Fact]
    public void ShouldReportInvalidTransportGivenContractsOnlyAssembly()
    {
        // Arrange
        var common = CompilerApplicationFixture.Create("minimal").Build(ct: TestContext.Current.CancellationToken).Projects.Single(project => project.Role == "Common").User;
        var syntax = CSharpSyntaxTree.ParseText("""
            using Cntryl.Portia;
            [RequestTransport("callable")]
            [Discriminator("", 1)][RequestRoute("app", "bench", "broken", "run")] public sealed record Broken : IRequest;
            """, CompilerHost.ParseOptions, cancellationToken: TestContext.Current.CancellationToken);
        var input = common.RemoveAllSyntaxTrees().AddSyntaxTrees(syntax);
        var driver = CompilerHost.Driver(component: nameof(PortiaServiceRegistrationGenerator), withJson: false);

        // Act
        var result = driver.RunGenerators(input, TestContext.Current.CancellationToken).GetRunResult();

        // Assert
        Assert.Null(input.GetTypeByMetadataName("Cntryl.Portia.PortiaBuilder"));
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Id == "PORTIA020");
        Assert.Empty(result.GeneratedTrees);
    }
}
