namespace Cntryl.Portia;

/// <summary>Checks typed column binding when the application composes a table.</summary>
public sealed class CassieProjectionMappingTests
{
    /// <summary>A factory cannot read a column from a different table declaration.</summary>
    [Fact]
    public void ShouldRejectFactoryGivenUndeclaredColumn()
    {
        // Arrange
        var key = CassieProjectionColumn<Row, int>.Create("key", CassieProjectionColumnType.Signed32,
            static row => row.Key, static value => value);
        var other = CassieProjectionColumn<Row, int>.Create("key", CassieProjectionColumnType.Signed32,
            static row => row.Key, static value => value);

        // Act
        var error = Record.Exception(() => new CassieProjectionTable<Row, int>("rows", [key], bindings =>
        {
            var readKey = bindings.Read(other);
            return row => new Row(readKey(row));
        }));

        // Assert
        var failure = Assert.IsType<ArgumentException>(error);
        Assert.Contains("key", failure.Message, StringComparison.Ordinal);
    }

    /// <summary>A row factory must bind each declared column before a query can run.</summary>
    [Fact]
    public void ShouldRejectFactoryGivenUnboundColumn()
    {
        // Arrange
        var key = CassieProjectionColumn<Row, int>.Create("key", CassieProjectionColumnType.Signed32,
            static row => row.Key, static value => value);

        // Act
        var error = Record.Exception(() =>
            new CassieProjectionTable<Row, int>("rows", [key], static _ => static _ => new Row(0)));

        // Assert
        var failure = Assert.IsType<ArgumentException>(error);
        Assert.Contains("key", failure.Message, StringComparison.Ordinal);
    }

    /// <summary>The storage value type must agree with the native column type.</summary>
    [Fact]
    public void ShouldRejectColumnGivenMismatchedStorageType()
    {
        // Arrange
        const string name = "amount";

        // Act
        var error = Record.Exception(() =>
            CassieProjectionColumn<Row, int>.Create(name, CassieProjectionColumnType.BigInt, static row => row.Key));

        // Assert
        var failure = Assert.IsType<ArgumentException>(error);
        Assert.Equal("type", failure.ParamName);
        Assert.Contains("Int64", failure.Message, StringComparison.Ordinal);
    }

    sealed record Row(int Key);
}
