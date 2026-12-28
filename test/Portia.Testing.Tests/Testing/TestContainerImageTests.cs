namespace Cntryl.Portia;

/// <summary>Checks image resolution across concurrent starts and fixture lifetimes.</summary>
public sealed class TestContainerImageTests
{
    /// <summary>A failed registry request leaves the next start free to try again.</summary>
    [Fact]
    public async Task ShouldRetryGivenFailedPull()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        using var image = new TestContainerImage("registry.example/fitz:latest");
        var failure = new InvalidOperationException("Registry unavailable.");

        // Act
        var error = await Record.ExceptionAsync(() => image.TryResolveAsync(_ => Task.FromException<string>(failure), ct));
        var recovered = await image.TryResolveAsync(_ => Task.FromResult("sha256:recovered"), ct);

        // Assert
        Assert.Same(failure, error);
        Assert.True(recovered);
        Assert.Equal("sha256:recovered", image.Id);
    }

    /// <summary>Each start controls its own wait for the image.</summary>
    [Fact]
    public async Task ShouldKeepFirstPullRunningGivenCanceledWaiter()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        using var image = new TestContainerImage("registry.example/cassie:latest");
        var pulled = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var first = image.TryResolveAsync(token => pulled.Task.WaitAsync(token), ct);
        var waiting = image.TryResolveAsync(_ => Task.FromResult("sha256:second"), cancel.Token);

        // Act
        await cancel.CancelAsync();
        var error = await Record.ExceptionAsync(() => waiting);
        pulled.SetResult("sha256:first");
        var resolved = await first;

        // Assert
        _ = Assert.IsAssignableFrom<OperationCanceledException>(error);
        Assert.True(resolved);
        Assert.Equal("sha256:first", image.Id);
    }

    /// <summary>A canceled start cannot publish an image to another test.</summary>
    [Fact]
    public async Task ShouldRetryGivenCanceledFirstStart()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        using var image = new TestContainerImage("registry.example/fitz:latest");
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var pulled = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = image.TryResolveAsync(_ => pulled.Task, cancel.Token);
        var waiting = image.TryResolveAsync(_ => Task.FromResult("sha256:retry"), ct);

        // Act
        await cancel.CancelAsync();
        pulled.SetResult("sha256:abandoned");
        var error = await Record.ExceptionAsync(() => first);
        var recovered = await waiting;

        // Assert
        _ = Assert.IsAssignableFrom<OperationCanceledException>(error);
        Assert.True(recovered);
        Assert.Equal("sha256:retry", image.Id);
    }

    /// <summary>Only the fixture that resolved an image reuses it.</summary>
    [Fact]
    public async Task ShouldRefreshGivenNewFixture()
    {
        // Arrange
        const string reference = "registry.example/fitz:latest";
        var ct = TestContext.Current.CancellationToken;
        using var first = new TestContainerImage(reference);
        using var next = new TestContainerImage(reference);

        // Act
        var initial = await first.TryResolveAsync(_ => Task.FromResult("sha256:first"), ct);
        var repeated = await first.TryResolveAsync(_ => Task.FromResult("sha256:second"), ct);
        var refreshed = await next.TryResolveAsync(_ => Task.FromResult("sha256:second"), ct);

        // Assert
        Assert.True(initial);
        Assert.False(repeated);
        Assert.True(refreshed);
        Assert.Equal("sha256:first", first.Id);
        Assert.Equal("sha256:second", next.Id);
    }
}
