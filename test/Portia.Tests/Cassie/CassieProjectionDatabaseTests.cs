using Cntryl.Cassie;
using Cntryl.Cassie.Connection;

namespace Cntryl.Portia;

/// <summary>Checks classification of errors raised while probing the Cassie checkpoint schema.</summary>
public sealed class CassieProjectionDatabaseTests
{
    /// <summary>The provider-generated identifier can be used without quoting.</summary>
    [Fact]
    public async Task ShouldUseLowercaseVersionTableGivenCheckpointName()
    {
        // Arrange
        await using var source = new CassieDataSource("Host=127.0.0.1;Database=postgres;Username=root");

        // Act
        using var database = new CassieProjectionDatabase(source, "test_checkpoints");

        // Assert
        Assert.Matches("""^"portia_versions_[0-9a-f]{32}"$""", database.VersionTable);
    }

    /// <summary>A filter cannot claim names owned by the query builder.</summary>
    /// <param name="name">A reserved name, including alternate casing.</param>
    [Theory]
    [InlineData("Scope")]
    [InlineData("page_limit")]
    [InlineData("PAGE_after_0")]
    public void ShouldRejectReservedParameterGivenPageOptions(string name)
    {
        // Arrange
        var parameters = new Dictionary<string, object?> { [name] = 1 };

        // Act
        var error = Record.Exception(() => new CassieProjectionPageOptions([new("key")], 1, parameters: parameters));

        // Assert
        Assert.Equal("parameters", Assert.IsType<ArgumentException>(error).ParamName);
    }

    /// <summary>Application code can construct a page for a repository substitute.</summary>
    [Fact]
    public void ShouldExposePageConstructorGivenApplicationRows()
    {
        // Arrange
        var rows = new[] { "account" };

        // Act
        var constructor = typeof(CassieProjectionPage<string>).GetConstructor(
            [typeof(IReadOnlyList<string>), typeof(string), typeof(long?)]);

        // Assert
        Assert.NotNull(constructor);
        var page = Assert.IsType<CassieProjectionPage<string>>(constructor.Invoke([rows, "next", 10L]));
        Assert.Equal(rows, page.Rows);
        Assert.Equal("next", page.NextCursor);
        Assert.Equal(10, page.Total);
    }

    /// <summary>Only schema-shape errors should be reported as an incompatible checkpoint table.</summary>
    /// <param name="sqlState">The Cassie SQLSTATE to classify.</param>
    /// <param name="expected">Whether it identifies a checkpoint schema mismatch.</param>
    [Theory]
    [InlineData("42601", true)]
    [InlineData("42703", true)]
    [InlineData("42P10", true)]
    [InlineData("22P02", true)]
    [InlineData("23502", true)]
    [InlineData("42804", true)]
    [InlineData("42846", true)]
    [InlineData("42501", false)]
    [InlineData("P0001", false)]
    [InlineData("40001", false)]
    [InlineData("22000", false)]
    [InlineData("23514", false)]
    public void ShouldClassifyCheckpointSchemaErrorsOnlyGivenSqlState(string sqlState, bool expected)
    {
        // Arrange
        var error = new CassieException("probe failed", sqlState);

        // Act
        var actual = CassieProjectionDatabase.IsCheckpointSchemaFailure(error);

        // Assert
        Assert.Equal(expected, actual);
    }
}
