namespace Cntryl.Portia;

/// <summary>Checks that a projection write refers to one open batch on the owning store.</summary>
public sealed class ProjectionWriteBatchTests
{
    static readonly CheckpointIdentity Identity = new("order-summary", EventStreamPattern.ForPattern("tenant", "orders"));

    /// <summary>Each batch keeps its own state even when another batch belongs to the same store.</summary>
    [Fact]
    public void ShouldResolveExactStateGivenTwoBatchesForOneStore()
    {
        // Arrange
        var owner = new object();
        var firstState = new object();
        var secondState = new object();
        var first = new ProjectionWriteBatch(Identity, owner, firstState);
        var second = new ProjectionWriteBatch(Identity, owner, secondState);

        // Act
        var fromFirst = first.GetState<object>(owner);
        var fromSecond = second.GetState<object>(owner);

        // Assert
        Assert.Same(firstState, fromFirst);
        Assert.Same(secondState, fromSecond);
    }

    /// <summary>A separate store cannot use a live batch for the same projection identity.</summary>
    [Fact]
    public void ShouldRejectWriteGivenAnotherStore()
    {
        // Arrange
        var owner = new object();
        var batch = new ProjectionWriteBatch(Identity, owner, new object());

        // Act
        var failure = Record.Exception(() => { _ = batch.GetState<object>(new object()); });

        // Assert
        Assert.Contains("store", Assert.IsType<ArgumentException>(failure).Message, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>A closed batch rejects a saved write capability.</summary>
    [Fact]
    public void ShouldRejectSavedWriterGivenClosedBatch()
    {
        // Arrange
        var owner = new object();
        var batch = new ProjectionWriteBatch(Identity, owner, new object());
        batch.Close(owner);

        // Act
        var failure = Record.Exception(() => { _ = batch.GetState<object>(owner); });

        // Assert
        Assert.Contains("closed", Assert.IsType<ObjectDisposedException>(failure).Message, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Cancellation ends the write capability before the caller can stage more changes.</summary>
    [Fact]
    public void ShouldRejectWriteGivenCanceledBatch()
    {
        // Arrange
        var owner = new object();
        using var cancellation = new CancellationTokenSource();
        var batch = new ProjectionWriteBatch(Identity, owner, new object(), cancellation.Token);
        cancellation.Cancel();

        // Act
        var failure = Record.Exception(() => { _ = batch.GetState<object>(owner); });

        // Assert
        Assert.Equal(cancellation.Token, Assert.IsType<OperationCanceledException>(failure).CancellationToken);
    }
}
