using Cntryl.Portia.Testing.FixtureWorker;

namespace Cntryl.Portia;

/// <summary>Exercises entry-point lifetimes without provider containers.</summary>
public sealed class PortiaAssemblyFixtureTests
{
    /// <summary>A stopped Worker can be started again under the same name.</summary>
    [Fact]
    public async Task ShouldRestartWorkerGivenDisposedHost()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = new PortiaXunitFixture();
        await using var test = await fixture.CreateTestAsync(new PortiaTestOptions { UseFitz = false }, ct);
        var first = await test.StartHostAsync<Program>("worker", ct: ct);
        var original = first.Services.GetRequiredService<WorkerState>();
        await original.Started.Task.WaitAsync(ct);
        await first.DisposeAsync();

        // Act
        await using var second = await test.StartHostAsync<Program>("worker", ct: ct);
        var restarted = second.Services.GetRequiredService<WorkerState>();
        await restarted.Started.Task.WaitAsync(ct);

        // Assert
        Assert.True(original.Stopped.Task.IsCompletedSuccessfully);
        Assert.NotSame(original, restarted);
        Assert.True(restarted.Started.Task.IsCompletedSuccessfully);
    }

    /// <summary>A failed host build releases its name after cleanup.</summary>
    [Fact]
    public async Task ShouldReleaseNameGivenPartialStartupFailure()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = new PortiaXunitFixture();
        await using var test = await fixture.CreateTestAsync(new PortiaTestOptions { UseFitz = false }, ct);
        var options = new PortiaHostOptions
        {
            ConfigureServices = _ => throw new InvalidOperationException("Failed test composition.")
        };

        // Act
        var error = await Record.ExceptionAsync(() => test.StartHostAsync<Program>("worker", options, ct).AsTask());

        // Assert
        Assert.Contains("Failed test composition.", Assert.IsType<InvalidOperationException>(error).Message,
            StringComparison.Ordinal);
        await using var retry = await test.StartHostAsync<Program>("worker", ct: ct);
    }

    /// <summary>A canceled late build keeps its environment permit until the entry point returns.</summary>
    [Fact]
    public async Task ShouldRetainPermitGivenCanceledHostStillBuilding()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var finishBuild = new ManualResetEventSlim();
        var building = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var fixture = new PortiaXunitFixture(1, TimeSpan.FromMinutes(1));
        var selection = new PortiaTestOptions { UseFitz = false };
        await using var test = await fixture.CreateTestAsync(selection, ct);
        var options = new PortiaHostOptions
        {
            ConfigureServices = _ =>
            {
                building.TrySetResult();
                finishBuild.Wait(ct);
            }
        };
        var starting = test.StartHostAsync<Program>("worker", options, cancel.Token).AsTask();
        await building.Task.WaitAsync(ct);

        // Act
        Task disposing;
        Task<PortiaTest> next;
        Exception? cancellation;
        bool permitHeld;

        try
        {
            await cancel.CancelAsync();
            cancellation = await Record.ExceptionAsync(() => starting.WaitAsync(TimeSpan.FromSeconds(5), ct));
            disposing = test.DisposeAsync().AsTask();
            next = fixture.CreateTestAsync(selection, ct).AsTask();
            permitHeld = !next.IsCompleted;
        }
        finally
        {
            finishBuild.Set();
        }

        await disposing.WaitAsync(ct);
        await using var recovered = await next.WaitAsync(ct);

        // Assert
        _ = Assert.IsAssignableFrom<OperationCanceledException>(cancellation);
        Assert.True(permitHeld);
    }

    /// <summary>Stopping a Worker keeps the API available.</summary>
    [Fact]
    public async Task ShouldKeepOtherHostRunningGivenWorkerDisposal()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = new PortiaXunitFixture();
        await using var test = await fixture.CreateTestAsync(new PortiaTestOptions { UseFitz = false }, ct);
        await using var worker = await test.StartHostAsync<Program>("worker", ct: ct);
        await using var api = await test.StartWebHostAsync<Cntryl.Portia.Testing.FixtureApp.Program>("api", ct: ct);
        using var client = api.CreateClient();

        // Act
        await worker.DisposeAsync();
        using var response = await client.GetAsync("/me", ct);

        // Assert
        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, response.StatusCode);
    }

    /// <summary>An independently stopped entry point reports its failure after relinquishing its host name.</summary>
    [Fact]
    public async Task ShouldReportExitGivenWorkerCrash()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = new PortiaXunitFixture();
        await using var test = await fixture.CreateTestAsync(new PortiaTestOptions { UseFitz = false }, ct);
        var worker = await test.StartHostAsync<Program>("worker", new PortiaHostOptions
        {
            Settings = new Dictionary<string, string> { ["TestWorker:FailAfterStart"] = "true" }
        }, ct);
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = worker.Services.GetRequiredService<Microsoft.Extensions.Hosting.IHostApplicationLifetime>()
            .ApplicationStopped.Register(() => stopped.TrySetResult());
        FailureTrigger.Fail.TrySetResult();
        await stopped.Task.WaitAsync(ct);

        // Act
        var error = await Record.ExceptionAsync(() => worker.DisposeAsync().AsTask());

        // Assert
        Assert.NotNull(error);
        Assert.True(error is InvalidOperationException, error.ToString());
        Assert.Contains("stopped before the test ended", error.Message, StringComparison.Ordinal);
        await using var recovered = await test.StartHostAsync<Program>("worker", ct: ct);
    }
}
