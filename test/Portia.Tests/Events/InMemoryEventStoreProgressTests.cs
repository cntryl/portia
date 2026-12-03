namespace Cntryl.Portia;

/// <summary>Verifies that progress observations use the same scope counters as event reads.</summary>
public sealed class InMemoryEventStoreProgressTests
{
    /// <summary>In-memory cursor ordering is numeric and scoped to the issuing store.</summary>
    [Fact]
    public void ShouldComparePositionsGivenBoundInMemoryCursors()
    {
        // Arrange
        var store = new InMemoryEventStore();
        var pattern = EventStreamPattern.ForPattern("test", "orders");
        var earlier = store.CursorAt(pattern, 9);
        var later = store.CursorAt(pattern, 10);

        // Act
        var ordering = ((IDomainEventCursorComparer)store).Compare(pattern, earlier, later);

        // Assert
        Assert.True(ordering < 0);
    }

    /// <summary>In-memory cursors from another store cannot be used to compare progress.</summary>
    [Fact]
    public void ShouldRejectForeignCursorGivenInMemoryComparison()
    {
        // Arrange
        var store = new InMemoryEventStore();
        var pattern = EventStreamPattern.ForPattern("test", "orders");
        var foreign = new InMemoryEventStore().CursorAt(pattern, 1);

        // Act
        var error = Record.Exception(() => ((IDomainEventCursorComparer)store).Compare(pattern, foreign, EventCursor.Start));

        // Assert
        _ = Assert.IsType<InvalidEventCursorException>(error);
    }

    /// <summary>Progress includes audits and other matching streams, while excluding other scopes.</summary>
    [Theory]
    [InlineData("orders", "one", 3UL)]
    [InlineData("orders", null, 5UL)]
    [InlineData(null, null, 6UL)]
    public async Task ShouldReportExactScopeProgressGivenAuditsAndScopes(string? area, string? resource, ulong head)
    {
        // Arrange
        var store = new InMemoryEventStore();
        await AppendAsync(store, "tenant", "orders", "one", 3);
        await AppendAsync(store, "tenant", "orders", "two", 2);
        await AppendAsync(store, "tenant", "accounts", "one", 1);
        await AppendAsync(store, "other", "orders", "one", 4);
        var pattern = EventStreamPattern.ForPattern("tenant", area, resource);
        var position = store.CursorAt(pattern, 1);

        // Act
        var progress = await store.GetProgressAsync(pattern, position, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(position, progress.Position);
        Assert.Equal(store.CursorAt(pattern, head), progress.SourcePosition);
        Assert.Equal(head - 1, progress.PendingEvents);
        Assert.Equal(progress.PendingEvents, progress.PendingEventsLowerBound);
        Assert.False(progress.IsCaughtUp);

        var caughtUp =
            await store.GetProgressAsync(pattern, store.CursorAt(pattern, head), TestContext.Current.CancellationToken);
        Assert.True(caughtUp.IsCaughtUp);
        Assert.Equal(0UL, caughtUp.PendingEvents);
    }

    /// <summary>A checkpoint beyond available source history keeps its invalidity visible.</summary>
    [Fact]
    public async Task ShouldNotReportCaughtUpGivenCheckpointAheadOfSource()
    {
        // Arrange
        var store = new InMemoryEventStore();
        var pattern = EventStreamPattern.ForPattern("tenant");

        // Act
        var progress = await store.GetProgressAsync(pattern, store.CursorAt(pattern, 5), TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(store.CursorAt(pattern, 0), progress.SourcePosition);
        Assert.Null(progress.PendingEvents);
        Assert.Null(progress.PendingEventsLowerBound);
        Assert.Null(progress.IsCaughtUp);
    }

    static async ValueTask AppendAsync(InMemoryEventStore store, string realm, string area, string resource, int count)
    {
        var aggregateId = Uuid.CreateVersion4();
        var stream = new EventStreamAddress(realm, area, resource);
        var raisedCount = count - 1;

        if (raisedCount > 0)
        {
            var events = Enumerable.Range(0, raisedCount).Select(index =>
                DomainEventSeed.Attach(new Changed(index), aggregateId, (ulong)index + 1)).ToArray();
            await store.AppendAsync(stream, 0, events);
        }


        var audit = DomainEventSeed.Attach(new Changed(raisedCount), aggregateId, (ulong)raisedCount, isAudit: true);
        await store.AppendAsync(stream, (ulong)raisedCount, [audit]);
    }


    sealed record Changed(int Value) : DomainEvent;
}
