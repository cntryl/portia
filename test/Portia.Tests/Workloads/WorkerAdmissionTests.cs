namespace Cntryl.Portia;

/// <summary>Worker admission reserves each required dependency together.</summary>
public sealed class WorkerAdmissionTests
{
    /// <summary>A saturated communications provider cannot hold a storage permit while queued.</summary>
    [Fact]
    public async Task ShouldSkipBlockedDependencyGivenIndependentDemand()
    {
        // Arrange
        var gate = new WorkerAdmission(8, new ManualTestClock());
        var ct = TestContext.Current.CancellationToken;
        var held = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => gate.EnterAsync(["sms"], false, ct)));
        var blocked = gate.EnterAsync(["sms", "events"], false, ct);

        // Act
        var readers = Enumerable.Range(0, 4).Select(_ => gate.EnterAsync(["events"], false, ct)).ToArray();

        // Assert
        Assert.False(blocked.IsCompleted);
        Assert.All(readers, reader => Assert.True(reader.IsCompletedSuccessfully));

        foreach (var permit in held.Concat(await Task.WhenAll(readers)))
            permit.Dispose();

        (await blocked).Dispose();
    }

    /// <summary>One burst drains to half and recovers one permit after cooldown.</summary>
    [Fact]
    public async Task ShouldDrainAndRecoverGivenConcurrentCapacityFailures()
    {
        // Arrange
        var clock = new ManualTestClock();
        var gate = new WorkerAdmission(8, clock);
        var ct = TestContext.Current.CancellationToken;
        Task<WorkerAdmission.Permit> Enter() => gate.EnterAsync(["events"], false, ct);
        var held = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Enter()));
        var queue = Enumerable.Range(0, 4).Select(_ => Enter()).ToArray();

        // Act
        held[0].Pressure("events");
        held[0].Dispose();
        held[1].Pressure("events");
        held[1].Dispose();
        var draining = queue.Count(task => task.IsCompleted);
        held[2].Dispose();
        held[3].Dispose();
        await Task.WhenAll(queue.Take(2)).WaitAsync(TimeSpan.FromSeconds(2), ct);
        var reduced = queue.Count(task => task.IsCompleted);
        clock.Advance(TimeSpan.FromSeconds(3));
        (await queue[0]).Succeed();
        (await queue[0]).Dispose();

        // Assert
        Assert.Equal(0, draining);
        Assert.Equal(2, reduced);
        await Task.WhenAll(queue).WaitAsync(TimeSpan.FromSeconds(2), ct);

        foreach (var permit in await Task.WhenAll(queue))
            permit.Dispose();
    }
}
