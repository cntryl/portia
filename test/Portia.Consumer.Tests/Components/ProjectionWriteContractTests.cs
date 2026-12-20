using Microsoft.CodeAnalysis;

namespace Cntryl.Portia.Consumer;

/// <summary>Verifies the projection write requirement with an application adapter compiled against the public API.</summary>
public sealed class ProjectionWriteContractTests
{
    /// <summary>Fitz application code can stage a value only with a write batch.</summary>
    [Theory]
    [InlineData("", false)]
    [InlineData("batch, ", true)]
    public void ShouldRequireWriteBatchGivenRepositoryWrite(string batchArgument, bool compiles)
    {
        // Arrange
        var source = $$"""
                       using System;
                       using System.Threading;
                       using System.Threading.Tasks;
                       using Cntryl.Fitz;
                       using Cntryl.Portia;

                       public sealed class Accounts(IKvClient client)
                           : FitzKvProjectionStore(client, "kv://test/accounts", new ProjectorIdentity("accounts", EventStreamPattern.ForTenant("accounts")))
                       {
                           public ValueTask StageAsync(
                               ProjectionWriteBatch batch, ReadOnlyMemory<byte> key,
                               ReadOnlyMemory<byte> value, CancellationToken ct) =>
                               WriteBatchValueAsync({{batchArgument}}key, value, ct);
                       }
                       """;

        // Act
        var diagnostics = GeneratorCompilation.WarningsAsErrorsDiagnostics(source);

        // Assert
        var errors = diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).ToArray();

        if (compiles)
        {
            Assert.Empty(errors);
        }
        else
        {
            Assert.NotEmpty(errors);
            Assert.All(errors, diagnostic => Assert.Equal("CS1503", diagnostic.Id));
        }
    }
}
