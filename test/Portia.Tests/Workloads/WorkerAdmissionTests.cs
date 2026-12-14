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
}
