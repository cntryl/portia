using Xunit;

namespace Cntryl.Portia;

public sealed class SnapshotPagingTests
{
    [Fact]
    public void ShouldReadStableContinuationGivenSameSnapshotAndChangedLimit()
    {
        // Arrange
        int[] rows = [10, 20, 30, 40];
        var first = SnapshotPaging.ReadPage("orders@12", rows, new PageRequest(Limit: 1, IncludeTotal: true)).Value;

        // Act
        var second = SnapshotPaging.ReadPage("orders@12", rows, new PageRequest(first.NextCursor, Limit: 3)).Value;

        // Assert
        Assert.Equal([10], first.Items);
        Assert.NotNull(first.NextCursor);
        Assert.Equal(4, first.Total);
        Assert.Equal([20, 30, 40], second.Items);
        Assert.Null(second.NextCursor);
        Assert.Null(second.Total);
    }

    [Theory]
    [InlineData(null, 0)]
    [InlineData(null, 201)]
    [InlineData("", 1)]
    [InlineData("not a token", 1)]
    [InlineData("??????????????????????????????????????????????????", 1)]
    public void ShouldRejectGivenInvalidPage(string? cursor, int limit)
    {
        // Arrange
        int[] rows = [10, 20];
        var request = new PageRequest(cursor, limit);

        // Act
        var result = SnapshotPaging.ReadPage("orders@12", rows, request);

        // Assert
        Assert.False(result.IsSuccess);
        Assert.Equal(RequestErrorKind.Validation, result.Error.Kind);
    }

    [Fact]
    public void ShouldRejectGivenCursorFromAnotherSnapshot()
    {
        // Arrange
        int[] rows = [10, 20];
        var first = SnapshotPaging.ReadPage("orders@12", rows, new PageRequest(Limit: 1)).Value;

        // Act
        var result = SnapshotPaging.ReadPage("orders@13", rows, new PageRequest(first.NextCursor));

        // Assert
        Assert.False(result.IsSuccess);
        Assert.Equal(RequestErrorKind.Validation, result.Error.Kind);
    }
}
