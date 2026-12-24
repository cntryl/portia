namespace Cntryl.Portia;

/// <summary>Checks how partition work starts after a failed lease operation.</summary>
public sealed class FitzPartitionLeaseCompetitorTests
{
    /// <summary>
    ///     Each attempt has a distinct owner. A retry needs only one acquisition, even after an unknown outcome.
    /// </summary>
    [Theory]
    [InlineData("release failed")]
    [InlineData("grant unknown")]
    public async Task ShouldAcquireOnceGivenEarlierLeaseFailure(string failure)
    {
        // Arrange
        const string route = "lease://portia/fleet/again";
        var ct = TestContext.Current.CancellationToken;
        var client = DispatchProxy.Create<ILeaseClient, CountingLeaseClient>();
        var broker = (CountingLeaseClient)client;
        var competitor = new FitzPartitionLeaseCompetitor(client);
        broker.Fail = failure;
        var starts = 0;
        var first = await Record.ExceptionAsync(() => competitor.WithLeaseAsync(route, 30, _ => ValueTask.CompletedTask, ct: ct));

        // Act
        await competitor.WithLeaseAsync(route, 30, _ =>
        {
            starts++;
            return ValueTask.CompletedTask;
        }, ct: ct);

        // Assert
        Assert.Contains("timed out", Assert.IsType<LeaseException>(first).Message, StringComparison.Ordinal);
        Assert.Equal(1, starts);
        Assert.Equal(2, broker.Acquisitions);
    }

    // DispatchProxy derives from the type at runtime.
#pragma warning disable CA1852
    class CountingLeaseClient : DispatchProxy
    {
        internal string? Fail { get; set; }
        internal int Acquisitions { get; private set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => targetMethod?.Name switch
        {
            nameof(ILeaseClient.WithLeaseAsync) => HoldAsync((Func<CancellationToken, ValueTask>)args![2]!, (CancellationToken)args[4]!),
            _ => throw new NotSupportedException($"Unexpected lease call '{targetMethod?.Name}'.")
        };

        async Task HoldAsync(Func<CancellationToken, ValueTask> callback, CancellationToken ct)
        {
            var fail = Fail;
            Fail = null;
            Acquisitions++;

            if (fail == "grant unknown")
                throw new LeaseException("The acquisition timed out", "REQUEST_TIMEOUT");

            await callback(ct);

            if (fail == "release failed")
                throw new LeaseException("The release timed out", "REQUEST_TIMEOUT");
        }
    }
#pragma warning restore CA1852
}
