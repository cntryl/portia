namespace Cntryl.Portia;

/// <summary>Exercises the persisted Fitz route binding and its per-record cost.</summary>
public sealed class FitzEventCursorTests
{
    /// <summary>Encoding a typical route allocates just the persisted cursor string.</summary>
    [Fact]
    public void ShouldAllocateOnlyCursorValueGivenShortRoute()
    {
        // Arrange
        const string route = "stream://tenant/accounts/ledger";
        const string expected = "fitz:c782ffd3c3412b11:12";
        _ = FitzEventCursor.Encode(route, 12);
        var beforeString = GC.GetAllocatedBytesForCurrentThread();
        var equalLength = new string('x', expected.Length);
        var stringAllocation = GC.GetAllocatedBytesForCurrentThread() - beforeString;
        GC.KeepAlive(equalLength);
        var beforeCursor = GC.GetAllocatedBytesForCurrentThread();

        // Act
        var cursor = FitzEventCursor.Encode(route, 12);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - beforeCursor;

        // Assert
        Assert.Equal(expected, cursor.Value);
        Assert.Equal(stringAllocation, allocated);
    }
}
