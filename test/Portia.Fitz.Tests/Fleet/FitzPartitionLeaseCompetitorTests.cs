namespace Cntryl.Portia;

/// <summary>Checks how partition work starts when this connection can still hold an earlier lease.</summary>
public sealed class FitzPartitionLeaseCompetitorTests
{
    /// <summary>
    ///     The broker grants a lease again to the connection that already holds it, without extending it. Work
    ///     that started on that remainder would keep running after the lease expired and another worker took it.
    /// </summary>
    [Theory]
    [InlineData("release failed")]
    [InlineData("grant unknown")]
    public async Task ShouldStartWorkOnFullTermGivenEarlierLeaseStillHeld(string failure)
    {
        // Arrange
        const string route = "lease://portia/fleet/again";
        var ct = TestContext.Current.CancellationToken;
        var client = DispatchProxy.Create<ILeaseClient, IdempotentLeaseClient>();
        var broker = (IdempotentLeaseClient)client;
        var competitor = new FitzPartitionLeaseCompetitor(client);
        broker.Fail = failure;
        var starts = new List<bool>();
        var first = await Record.ExceptionAsync(() => competitor.WithLeaseAsync(route, 30, _ => ValueTask.CompletedTask, ct: ct));

        // Act
        await competitor.WithLeaseAsync(route, 30, _ =>
        {
            starts.Add(broker.FullTerm);
            return ValueTask.CompletedTask;
        }, ct: ct);

        // Assert
        _ = Assert.IsType<LeaseException>(first);
        Assert.True(Assert.Single(starts));
        Assert.False(broker.Held);
    }

    // DispatchProxy derives from the type at runtime.
#pragma warning disable CA1852
    /// <summary>One connection's view of a broker that treats a repeated acquisition as already done.</summary>
    class IdempotentLeaseClient : DispatchProxy
    {
        internal string? Fail { get; set; }
        internal bool Held { get; private set; }
        internal bool FullTerm { get; private set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => targetMethod?.Name switch
        {
            nameof(ILeaseClient.WithLeaseAsync) => HoldAsync((Func<CancellationToken, ValueTask>)args![2]!, (CancellationToken)args[4]!),
            _ => throw new NotSupportedException($"Unexpected lease call '{targetMethod?.Name}'.")
        };

        async Task HoldAsync(Func<CancellationToken, ValueTask> callback, CancellationToken ct)
        {
            var fail = Fail;
            Fail = null;
            FullTerm = !Held;
            Held = true;

            if (fail == "grant unknown")
                throw new LeaseException("The acquisition timed out", "REQUEST_TIMEOUT");

            await callback(ct);

            if (fail == "release failed")
                throw new LeaseException("The release timed out", "REQUEST_TIMEOUT");

            Held = false;
        }
    }
#pragma warning restore CA1852
}
