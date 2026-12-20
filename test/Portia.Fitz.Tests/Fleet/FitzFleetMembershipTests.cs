namespace Cntryl.Portia;

/// <summary>Verifies direct Fitz fleet membership.</summary>
public sealed class FitzFleetMembershipTests
{
    /// <summary>Hosted coordination keeps its Fitz lease plumbing out of the package API.</summary>
    [Fact]
    public void ShouldHideLeasePlumbingGivenFitzPackageAssembly()
    {
        // Arrange
        Type[] coordination = [typeof(FitzPartitionLeaseCompetitor), typeof(IPartitionLeaseCompetitor),
            typeof(FitzFleetMembership), typeof(IFleetMembership), typeof(InMemoryLeaseClient), typeof(FleetPartitionRunner)];

        // Act
        var publicTypes = coordination.Where(type => type.IsVisible).ToArray();

        // Assert
        Assert.Empty(publicTypes);
    }

    /// <summary>
    ///     Membership without a worker ID is refused: registering under an ID generated here would leave
    ///     the caller unable to find itself in the inventory it is handed.
    /// </summary>
    [Fact]
    public async Task ShouldRejectMembershipGivenMissingWorkerId()
    {
        // Arrange
        var membership = new FitzFleetMembership(DispatchProxy.Create<ILeaseClient, UnusedLeaseClient>());
        var options = new FleetRunOptions { MembershipSelector = "lease://portia/members/*" };

        // Act
        var exception = await Record.ExceptionAsync(() => membership.RunAsync(options, (_, _) => Task.CompletedTask, TestContext.Current.CancellationToken));

        // Assert
        var error = Assert.IsType<ArgumentException>(exception);
        Assert.Contains(nameof(FleetRunOptions.WorkerId), error.Message, StringComparison.Ordinal);
    }

    /// <summary>Stopping the worker cancels its callback while preserving renewable membership for cleanup.</summary>
    [Fact]
    public async Task ShouldKeepMembershipLeaseGivenCooperativeWorkerShutdown()
    {
        // Arrange
        var client = DispatchProxy.Create<ILeaseClient, ObservedMembershipLease>();
        var lease = (ObservedMembershipLease)client;
        var membership = new FitzFleetMembership(client);
        var options = SingleWorkerMembership.Options(TimeSpan.FromSeconds(10)) with { WorkerId = "worker" };
        var ct = TestContext.Current.CancellationToken;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopping = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var run = membership.RunAsync(options, async (_, token) =>
        {
            using var registration = token.Register(() => stopping.TrySetResult());
            started.SetResult();
            await finish.Task;
        }, lifetime.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

        // Act
        bool scopeActive;

        try
        {
            await lifetime.CancelAsync();
            await stopping.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            scopeActive = !lease.ScopeToken.IsCancellationRequested && !run.IsCompleted;
        }
        finally
        {
            finish.SetResult();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(TimeSpan.FromSeconds(5), ct));
        }

        // Assert
        Assert.True(scopeActive);
        Assert.True(lease.Observer.Disposed);
    }

    // DispatchProxy derives from the type at runtime.
#pragma warning disable CA1852
    class ObservedMembershipLease : DispatchProxy
    {
        internal CancellationToken ScopeToken { get; private set; }
        internal Inventory Observer { get; } = new();

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => targetMethod?.Name switch
        {
            nameof(ILeaseClient.WithLeaseAsync) => HoldAsync(
                (Func<LeaseAuthority, CancellationToken, ValueTask>)args![2]!, (CancellationToken)args[4]!),
            nameof(ILeaseClient.ObserveAsync) => Task.FromResult<ILeaseInventoryObserver>(Observer),
            _ => throw new NotSupportedException($"Unexpected lease call '{targetMethod?.Name}'.")
        };

        async Task HoldAsync(Func<LeaseAuthority, CancellationToken, ValueTask> callback, CancellationToken token)
        {
            ScopeToken = token;
            await callback(default, token);
            token.ThrowIfCancellationRequested();
        }
    }
#pragma warning restore CA1852

    sealed class Inventory : ILeaseInventoryObserver
    {
        internal bool Disposed { get; private set; }
        public IReadOnlyDictionary<string, LeaseListItem> View => throw new NotSupportedException();
        public bool IsReady => throw new NotSupportedException();
        public IAsyncEnumerable<LeaseInventoryUpdate> Updates => throw new NotSupportedException();

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }
}
