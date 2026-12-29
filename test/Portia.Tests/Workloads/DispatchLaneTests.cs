namespace Cntryl.Portia;

/// <summary>Which of the parked workloads runs next.</summary>
public sealed class DispatchLaneTests
{
    /// <summary>Lane identity preserves dependency boundaries independently of their order.</summary>
    [Fact]
    public void ShouldDistinguishDependencySetsGivenANameContainsANewline()
    {
        // Arrange
        var gate = new WorkerAdmission(1, TimeProvider.System);

        // Act
        var single = new DispatchTurn(gate, ["a\nb"]).Lane;
        var pair = new DispatchTurn(gate, ["a", "b"]).Lane;
        var reversed = new DispatchTurn(gate, ["b", "a"]).Lane;

        // Assert
        Assert.NotEqual(single, pair);
        Assert.Equal(pair, reversed);
    }

    /// <summary>Workloads that get new events all the time cannot keep an idle one from its turn.</summary>
    [Fact]
    public void ShouldReachIdleWorkGivenOthersAlwaysHaveNewEvents()
    {
        // Arrange
        var lane = new DispatchLane<string>();
        string[] busy = ["busy-1", "busy-2", "busy-3"];
        string[] idle = ["idle-1", "idle-2"];

        foreach (var name in busy)
            lane.Promote(lane.Add(name));

        foreach (var name in idle)
            _ = lane.Add(name);

        var order = new List<string>();

        // Act
        for (var turn = 0; turn < 8; turn++)
        {
            var next = lane.Next()!;
            DispatchLane<string>.Remove(next);
            order.Add(next.Value);

            if (busy.Contains(next.Value))
                lane.Promote(lane.Add(next.Value));
        }

        // Assert
        Assert.Equal(["busy-1", "busy-2", "busy-3", "idle-1", "busy-1", "busy-2", "busy-3", "idle-2"], order);
    }

    /// <summary>Repeated events for a waiting workload do not add places, so the lane never outgrows the shard.</summary>
    [Fact]
    public void ShouldKeepOnePlaceGivenRepeatedEvents()
    {
        // Arrange
        var lane = new DispatchLane<string>();
        var place = lane.Add("busy");

        // Act
        for (var index = 0; index < 100; index++)
            lane.Promote(place);

        DispatchLane<string>.Remove(place);

        // Assert
        Assert.Null(lane.Next());
    }
}
