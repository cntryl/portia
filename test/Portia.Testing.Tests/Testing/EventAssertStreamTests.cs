namespace Cntryl.Portia;

/// <summary>Verifies the committed facts and exact length of one owner's stream.</summary>
public sealed class EventAssertStreamTests
{
    static readonly EventStreamAddress Stream = new("tenant", "ledger", "account");

    /// <summary>Matching facts are read in order and the end of the stream is checked.</summary>
    [Fact]
    public async Task ShouldAcceptGivenMatchingFactsInOrder()
    {
        // Arrange
        var reader = new FixedStreamReader(new(Stream, new ValueChanged(12), 0, EventCursor.Start),
            new(Stream, new Closed(), 1, EventCursor.Start));
        var ct = TestContext.Current.CancellationToken;

        // Act
        var failure = await Record.ExceptionAsync(() => EventAssert.StreamAsync(reader, Stream,
            [EventAssert.Expect<ValueChanged>(ev => ev.Value == 12), EventAssert.Expect<Closed>()], ct).AsTask());

        // Assert
        Assert.Null(failure);
    }

    /// <summary>Out-of-order facts identify the offset and both types.</summary>
    [Fact]
    public async Task ShouldNameBothTypesGivenFactsInWrongOrder()
    {
        // Arrange
        var reader = new FixedStreamReader(new(Stream, new Closed(), 0, EventCursor.Start),
            new(Stream, new ValueChanged(12), 1, EventCursor.Start));
        var ct = TestContext.Current.CancellationToken;

        // Act
        var failure = await Record.ExceptionAsync(() => EventAssert.StreamAsync(reader, Stream,
            [EventAssert.Expect<ValueChanged>(), EventAssert.Expect<Closed>()], ct).AsTask());

        // Assert
        var message = Assert.IsType<InvalidOperationException>(failure).Message;
        Assert.Contains("offset 0", message, StringComparison.Ordinal);
        Assert.Contains("expected ValueChanged, found Closed", message, StringComparison.Ordinal);
    }

    /// <summary>Missing and extra facts identify where the observed stream differs in length.</summary>
    [Theory]
    [InlineData(true, "expected length 1, found extra Closed at offset 1")]
    [InlineData(false, "expected length 1, reached the end at offset 0")]
    public async Task ShouldNameEndOrExtraRecordGivenDifferentLength(bool extra, string detail)
    {
        // Arrange
        var reader = extra
            ? new FixedStreamReader(new(Stream, new ValueChanged(12), 0, EventCursor.Start),
                new(Stream, new Closed(), 1, EventCursor.Start))
            : new FixedStreamReader();
        var ct = TestContext.Current.CancellationToken;

        // Act
        var failure = await Record.ExceptionAsync(() => EventAssert.StreamAsync(reader, Stream,
            [EventAssert.Expect<ValueChanged>()], ct).AsTask());

        // Assert
        var message = Assert.IsType<InvalidOperationException>(failure).Message;
        Assert.Contains(detail, message, StringComparison.Ordinal);
        Assert.Contains(Stream.ToString(), message, StringComparison.Ordinal);
    }

    /// <summary>A matching payload from another owner cannot satisfy the assertion.</summary>
    [Fact]
    public async Task ShouldNameOtherStreamGivenRecordFromWrongOwner()
    {
        // Arrange
        var other = new EventStreamAddress(Stream.Realm, Stream.Area, "other-account");
        var reader = new FixedStreamReader(new DomainEventRecord(other, new ValueChanged(12), 0, EventCursor.Start));
        var ct = TestContext.Current.CancellationToken;

        // Act
        var failure = await Record.ExceptionAsync(() => EventAssert.StreamAsync(reader, Stream,
            [EventAssert.Expect<ValueChanged>()], ct).AsTask());

        // Assert
        var message = Assert.IsType<InvalidOperationException>(failure).Message;
        Assert.Contains(Stream.ToString(), message, StringComparison.Ordinal);
        Assert.Contains(other.ToString(), message, StringComparison.Ordinal);
    }

    /// <summary>A wrong payload or physical position fails even when the type matches.</summary>
    [Theory]
    [InlineData(0, "ValueChanged did not match the predicate")]
    [InlineData(1, "expected offset 0, found offset 1")]
    public async Task ShouldRejectGivenPayloadOrOffsetMismatch(int offset, string detail)
    {
        // Arrange
        var reader = new FixedStreamReader(new DomainEventRecord(Stream, new ValueChanged(12), (ulong)offset, EventCursor.Start));
        var ct = TestContext.Current.CancellationToken;

        // Act
        var failure = await Record.ExceptionAsync(() => EventAssert.StreamAsync(reader, Stream,
            [EventAssert.Expect<ValueChanged>(ev => ev.Value == 13)], ct).AsTask());

        // Assert
        var message = Assert.IsType<InvalidOperationException>(failure).Message;
        Assert.Contains(detail, message, StringComparison.Ordinal);
    }

    /// <summary>Invalid expectations identify their offset before starting the stream read.</summary>
    [Fact]
    public async Task ShouldRejectMissingExpectationGivenNullAtOffsetOne()
    {
        // Arrange
        var reader = new FixedStreamReader(new(Stream, new ValueChanged(12), 0, EventCursor.Start),
            new(Stream, new Closed(), 1, EventCursor.Start));
        var ct = TestContext.Current.CancellationToken;

        // Act
        var failure = await Record.ExceptionAsync(() => EventAssert.StreamAsync(reader, Stream,
            [EventAssert.Expect<ValueChanged>(), null!], ct).AsTask());

        // Assert
        var argument = Assert.IsType<ArgumentException>(failure);
        Assert.Equal("expected", argument.ParamName);
        Assert.Contains("offset 1", argument.Message, StringComparison.Ordinal);
        Assert.False(reader.WasRead);
    }

    /// <summary>Cancellation takes precedence over a mismatch in a record already being read.</summary>
    [Fact]
    public async Task ShouldCancelGivenRecordArrivesAfterCancellation()
    {
        // Arrange
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var reader = new FixedStreamReader(ReadAfterCancellationAsync());

        // Act
        var failure = await Record.ExceptionAsync(() => EventAssert.StreamAsync(reader, Stream,
            [EventAssert.Expect<ValueChanged>()], cancellation.Token).AsTask());

        // Assert
        Assert.Equal(cancellation.Token, Assert.IsType<OperationCanceledException>(failure).CancellationToken);

        async IAsyncEnumerable<DomainEventRecord> ReadAfterCancellationAsync()
        {
            await cancellation.CancelAsync();
            yield return new DomainEventRecord(Stream, new Closed(), 0, EventCursor.Start);
        }
    }

    sealed record Closed : DomainEvent;

    sealed class FixedStreamReader(IAsyncEnumerable<DomainEventRecord> records) : IDomainEventReader
    {
        internal FixedStreamReader(params DomainEventRecord[] records) : this(records.ToAsyncEnumerable())
        {
        }

        internal bool WasRead { get; private set; }

        public IAsyncEnumerable<DomainEventRecord> ReadAsync(EventStreamAddress stream, ulong fromOffset, CancellationToken ct)
        {
            WasRead = true;
            return records;
        }

        public IAsyncEnumerable<DomainEventRecord> ReadAsync(EventStreamPattern pattern, EventCursor cursor, CancellationToken ct) =>
            throw new NotSupportedException();
    }
}
