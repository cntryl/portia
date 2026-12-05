namespace Cntryl.Portia;

/// <summary>Opt-in retry evaluates work in a new scope and preserves its final outcome.</summary>
public sealed class PortiaRetryTests
{
    /// <summary>Each attempt re-evaluates the work with new scoped dependencies.</summary>
    [Fact]
    public async Task ShouldReevaluateInFreshScopesGivenContentionAndTransientFailure()
    {
        // Arrange
        await using var services = new ServiceCollection().AddScoped<Attempt>().BuildServiceProvider();
        var scopes = new List<Attempt>();

        // Act
        var result = await PortiaRetry.RunAsync(services, (scope, _) =>
        {
            if (scopes.Count > 0)
                Assert.True(scopes[^1].Disposed);

            scopes.Add(scope.GetRequiredService<Attempt>());
            return scopes.Count switch
            {
                1 => throw new EventStreamConcurrencyException("Another writer committed."),
                2 => ValueTask.FromResult(Result.Failure(RequestError.Unavailable("Provider busy."))),
                _ => ValueTask.FromResult(Result.Success)
            };
        }, new PortiaRetryOptions { InitialDelay = TimeSpan.Zero }, ct: TestContext.Current.CancellationToken);

        // Assert
        Assert.True(result.IsSuccess);
        Assert.Equal(3, scopes.Distinct().Count());
        Assert.All(scopes, static scope => Assert.True(scope.Disposed));
    }

    /// <summary>Exhaustion returns the last original failure.</summary>
    [Fact]
    public async Task ShouldPreserveLastErrorGivenTransientFailuresThroughExhaustion()
    {
        // Arrange
        await using var services = new ServiceCollection().BuildServiceProvider();
        var errors = Enumerable.Range(1, 3).Select(index => RequestError.Unavailable($"Attempt {index}")).ToArray();
        var attempts = 0;

        // Act
        var result = await PortiaRetry.RunAsync(services,
            (_, _) => ValueTask.FromResult(Result.Failure(errors[attempts++])),
            new PortiaRetryOptions { InitialDelay = TimeSpan.Zero }, ct: TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(3, attempts);
        Assert.Same(errors[^1], result.Error);
    }

    /// <summary>Validation stays terminal even if the originating handler marked it transient.</summary>
    [Fact]
    public async Task ShouldSurfaceValidationImmediatelyGivenTransientValidationError()
    {
        // Arrange
        await using var services = new ServiceCollection().BuildServiceProvider();
        var refusal = RequestError.Validation("The supplied account is invalid.", isTransient: true);
        var attempts = 0;

        // Act
        var result = await PortiaRetry.RunAsync(services, (_, _) =>
        {
            attempts++;
            return ValueTask.FromResult(Result.Failure(refusal));
        }, new PortiaRetryOptions { InitialDelay = TimeSpan.Zero }, ct: TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(1, attempts);
        Assert.Same(refusal, result.Error);
    }

    /// <summary>An unknown commit must be reconciled by the caller.</summary>
    [Fact]
    public async Task ShouldSurfaceUnknownCommitImmediatelyGivenLostCommitReply()
    {
        // Arrange
        await using var services = new ServiceCollection().BuildServiceProvider();
        var unknown = new EventStreamCommitUnknownException("Reply lost.", new TimeoutException());
        var attempts = 0;

        // Act
        var error = await Record.ExceptionAsync(() => PortiaRetry.RunAsync(services, (_, _) =>
        {
            attempts++;
            throw unknown;
        }, new PortiaRetryOptions { InitialDelay = TimeSpan.Zero }, ct: TestContext.Current.CancellationToken).AsTask());

        // Assert
        Assert.Equal(1, attempts);
        Assert.Same(unknown, error);
    }

    /// <summary>Persistent contention uses the host clock and surfaces the last original conflict.</summary>
    [Fact]
    public async Task ShouldSurfaceLastConflictGivenTheRetryBudgetIsExhausted()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var clock = new ManualTestClock();
        await using var services = new ServiceCollection().AddSingleton<TimeProvider>(clock).BuildServiceProvider();
        var errors = Enumerable.Range(1, 3).Select(attempt => new EventStreamConcurrencyException($"Attempt {attempt}")).ToArray();
        var attempts = 0;

        // Act
        var failure = await Record.ExceptionAsync(async () =>
        {
            var operation = PortiaRetry.RunAsync(services, (_, _) => throw errors[attempts++], ct: ct).AsTask();
            clock.Advance(await clock.WaitForDelayAsync(ct));
            clock.Advance(await clock.WaitForDelayAsync(ct));
            await operation.WaitAsync(ct);
        });

        // Assert
        Assert.Equal(3, attempts);
        Assert.Same(errors[^1], failure);
    }

    /// <summary>A cleanup exception preserves the unknown commit and cannot trigger another attempt.</summary>
    [Fact]
    public async Task ShouldPreserveUnknownCommitGivenDisposalAlsoThrowsContention()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var unknown = new EventStreamCommitUnknownException("Commit reply lost.", new TimeoutException());
        var cleanup = new EventStreamConcurrencyException("Scope cleanup failed.");
        await using var services = new ServiceCollection()
            .AddScoped(_ => new FailedDisposal(cleanup)).BuildServiceProvider();
        var attempts = 0;

        // Act
        var failure = await Record.ExceptionAsync(() => PortiaRetry.RunAsync(services, (scope, _) =>
        {
            attempts++;
            scope.GetRequiredService<FailedDisposal>();
            throw unknown;
        }, new PortiaRetryOptions { InitialDelay = TimeSpan.Zero }, ct: ct).AsTask());

        // Assert
        Assert.Equal(1, attempts);
        Assert.Same(unknown, failure);
        Assert.Same(cleanup, failure?.Data["Portia.CleanupException"]);
    }

    sealed class Attempt : IDisposable
    {
        public bool Disposed { get; private set; }

        public void Dispose() => Disposed = true;
    }

    sealed class FailedDisposal(Exception failure) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => ValueTask.FromException(failure);
    }
}
