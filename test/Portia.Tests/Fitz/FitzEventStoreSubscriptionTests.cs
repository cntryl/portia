using System.Runtime.CompilerServices;
using System.Threading.Channels;

namespace Cntryl.Portia;

/// <summary>
///     Covers <see cref="IDomainEventSubscription" />'s cancellation contract as the Fitz adapter
///     implements it: the token passed to <see cref="IDomainEventSubscription.WaitAsync" /> cancels
///     that wait, while the subscription itself signals until it is disposed.
/// </summary>
public sealed class FitzEventStoreSubscriptionTests
{
    static readonly EventStreamPattern Pattern = EventStreamPattern.ForPattern("tenant", "orders", "one");

    /// <summary>
    ///     Verifies a caller that bounds one wait still receives the next commit. Portia's own worker
    ///     loop wraps every wait in a poll-interval backstop, so a timed-out wait that tore the
    ///     subscription down would leave the workload notified exactly once and polling thereafter.
    /// </summary>
    [Fact]
    public async Task ShouldKeepSignallingGivenCallerCancelledOneWait()
    {
        // Arrange
        var commits = Channel.CreateUnbounded<StreamCommitEvent>();
        var client = new SubscribingStreamClient(commits.Reader);
        var store = new FitzEventStore(client, TestJson.DomainSerializer(new DomainEventTypeCatalog()));

        // Act
        await using var subscription = await store.SubscribeAsync(Pattern, TestContext.Current.CancellationToken);

        // Assert
        using (var backstop = new CancellationTokenSource(TimeSpan.FromMilliseconds(50)))
        {
            _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await subscription.WaitAsync(backstop.Token));
        }

        Assert.Equal(0, client.Unsubscribes);
        _ = commits.Writer.TryWrite(new StreamCommitEvent(Pattern.ToString(), 0));

        using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await subscription.WaitAsync(wait.Token);
    }

    /// <summary>Patterns of one tenant realm share one broker subscription, so subscriptions scale with tenants, not areas.</summary>
    [Fact]
    public async Task ShouldShareOneRealmSubscriptionGivenPatternsInOneRealm()
    {
        // Arrange
        var commits = Channel.CreateUnbounded<StreamCommitEvent>();
        var client = new SubscribingStreamClient(commits.Reader);
        var store = new FitzEventStore(client, TestJson.DomainSerializer(new DomainEventTypeCatalog()));

        // Act
        await using var orders = await store.SubscribeAsync(EventStreamPattern.ForPattern("tenant", "orders"),
            TestContext.Current.CancellationToken);
        await using var accounts = await store.SubscribeAsync(EventStreamPattern.ForPattern("tenant", "accounts"),
            TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(["stream://tenant/*/*"], client.Subscribed);
    }

    /// <summary>A commit wakes only the patterns its concrete stream matches.</summary>
    [Fact]
    public async Task ShouldWakeOnlyMatchingPatternGivenCommitInOneArea()
    {
        // Arrange
        var commits = Channel.CreateUnbounded<StreamCommitEvent>();
        var client = new SubscribingStreamClient(commits.Reader);
        var store = new FitzEventStore(client, TestJson.DomainSerializer(new DomainEventTypeCatalog()));
        await using var orders = await store.SubscribeAsync(EventStreamPattern.ForPattern("tenant", "orders"),
            TestContext.Current.CancellationToken);
        await using var accounts = await store.SubscribeAsync(EventStreamPattern.ForPattern("tenant", "accounts"),
            TestContext.Current.CancellationToken);
        var ordersWoken = orders.WaitAsync(TestContext.Current.CancellationToken).AsTask();
        using var idle = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        var accountsWoken = accounts.WaitAsync(idle.Token).AsTask();

        // Act
        _ = commits.Writer.TryWrite(new StreamCommitEvent("stream://tenant/orders/one", 0));

        // Assert
        await ordersWoken.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => accountsWoken);
    }

    /// <summary>A typed Fitz notification gap wakes every affected pattern to reconcile durable state.</summary>
    [Fact]
    public async Task ShouldWakeAllPatternsGivenCommitNotificationGap()
    {
        // Arrange
        var commits = Channel.CreateUnbounded<StreamCommitEvent>();
        var client = new SubscribingStreamClient(commits.Reader);
        var store = new FitzEventStore(client, TestJson.DomainSerializer(new DomainEventTypeCatalog()));
        await using var orders = await store.SubscribeAsync(EventStreamPattern.ForPattern("tenant", "orders"),
            TestContext.Current.CancellationToken);
        await using var accounts = await store.SubscribeAsync(EventStreamPattern.ForPattern("tenant", "accounts"),
            TestContext.Current.CancellationToken);
        var ordersWoken = orders.WaitAsync(TestContext.Current.CancellationToken).AsTask();
        var accountsWoken = accounts.WaitAsync(TestContext.Current.CancellationToken).AsTask();

        // Act
        _ = commits.Writer.TryWrite(new StreamCommitEvent("stream://tenant/orders/one", 0)
        {
            NotificationGap = new StreamNotificationGap(StreamNotificationGapReason.SequenceDiscontinuity, 4, 6)
        });

        // Assert
        await ordersWoken.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await accountsWoken.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
    }

    /// <summary>
    ///     Fitz restores subscriptions silently after a reconnect, so commits made while disconnected raise
    ///     no notification. A reconnect is a gap: every subscription is woken to re-read durable state.
    /// </summary>
    [Fact]
    public async Task ShouldWakeSubscriptionGivenClientReconnected()
    {
        // Arrange
        var commits = Channel.CreateUnbounded<StreamCommitEvent>();
        var client = new SubscribingStreamClient(commits.Reader);
        var store = new FitzEventStore(client, TestJson.DomainSerializer(new DomainEventTypeCatalog()));
        var state = new StrongBox<Cntryl.Fitz.ConnectionState>(Cntryl.Fitz.ConnectionState.Authenticated);
        using var watcher = store.WatchConnection(() => state.Value, TimeSpan.FromMilliseconds(5));
        await using var subscription = await store.SubscribeAsync(Pattern, TestContext.Current.CancellationToken);
        state.Value = Cntryl.Fitz.ConnectionState.Reconnecting;
        await Task.Delay(50, TestContext.Current.CancellationToken);

        // Act
        state.Value = Cntryl.Fitz.ConnectionState.Authenticated;

        // Assert
        using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await subscription.WaitAsync(wait.Token);
    }

    /// <summary>A connection that stays up raises no gap wakeups.</summary>
    [Fact]
    public async Task ShouldNotWakeSubscriptionGivenStableConnection()
    {
        // Arrange
        var commits = Channel.CreateUnbounded<StreamCommitEvent>();
        var client = new SubscribingStreamClient(commits.Reader);
        var store = new FitzEventStore(client, TestJson.DomainSerializer(new DomainEventTypeCatalog()));
        using var watcher = store.WatchConnection(() => Cntryl.Fitz.ConnectionState.Authenticated,
            TimeSpan.FromMilliseconds(5));
        await using var subscription = await store.SubscribeAsync(Pattern, TestContext.Current.CancellationToken);
        using var idle = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        // Act
        var error = await Record.ExceptionAsync(async () => await subscription.WaitAsync(idle.Token));

        // Assert
        _ = Assert.IsAssignableFrom<OperationCanceledException>(error);
    }

    /// <summary>
    ///     Verifies disposal still ends the subscription, so a cancelled wait no longer being terminal
    ///     does not leave the underlying Fitz subscription running for the life of the process.
    /// </summary>
    [Fact]
    public async Task ShouldReleaseUnderlyingSubscriptionGivenActiveSubscriptionWhenDisposed()
    {
        // Arrange
        var commits = Channel.CreateUnbounded<StreamCommitEvent>();
        var client = new SubscribingStreamClient(commits.Reader);
        var store = new FitzEventStore(client, TestJson.DomainSerializer(new DomainEventTypeCatalog()));

        // Act
        var subscription = await store.SubscribeAsync(Pattern, TestContext.Current.CancellationToken);

        // Assert
        using (var backstop = new CancellationTokenSource(TimeSpan.FromMilliseconds(50)))
        {
            _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await subscription.WaitAsync(backstop.Token));
        }

        await subscription.DisposeAsync();

        Assert.Equal(1, client.Unsubscribes);
    }

    /// <summary>
    ///     Verifies disposal after a retained wait faulted still releases the underlying subscription
    ///     and does not rethrow the fault the caller already observed from that wait.
    /// </summary>
    [Fact]
    public async Task ShouldReleaseUnderlyingSubscriptionGivenFaultedWaitWhenDisposed()
    {
        // Arrange
        var commits = Channel.CreateUnbounded<StreamCommitEvent>();
        var client = new SubscribingStreamClient(commits.Reader);
        var store = new FitzEventStore(client, TestJson.DomainSerializer(new DomainEventTypeCatalog()));

        // Act
        var subscription = await store.SubscribeAsync(Pattern, TestContext.Current.CancellationToken);

        // Assert
        using (var backstop = new CancellationTokenSource(TimeSpan.FromMilliseconds(50)))
        {
            _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await subscription.WaitAsync(backstop.Token));
        }

        _ = commits.Writer.TryComplete(new IOException("broker connection lost"));
        _ = await Assert.ThrowsAsync<IOException>(async () => await subscription.WaitAsync(TestContext.Current.CancellationToken));

        await subscription.DisposeAsync();

        Assert.Equal(1, client.Unsubscribes);
    }

    /// <summary>
    ///     Verifies a wait consumes every commit notification already buffered. A workload that
    ///     keeps finding work does not wait between passes, so without draining, its commits
    ///     accumulate until Fitz ends the subscription at the bound of its buffer.
    /// </summary>
    [Fact]
    public async Task ShouldDrainBufferedCommitsGivenSubscriptionWhenWaitingEachRound()
    {
        // Arrange
        var client = new BoundedStreamClient(4);
        var store = new FitzEventStore(client, TestJson.DomainSerializer(new DomainEventTypeCatalog()));
        await using var subscription = await store.SubscribeAsync(Pattern, TestContext.Current.CancellationToken);

        // Act
        for (var round = 0; round < 5; round++)
        {
            client.Commit(3);
            using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await subscription.WaitAsync(wait.Token);
        }

        // Assert
        Assert.Equal(0, client.Overflows);
        using var idle = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await subscription.WaitAsync(idle.Token));
    }

    /// <summary>
    ///     Verifies an overflowed subscription is a wake-up, not a failure: the caller re-reads
    ///     durable state after any wake-up, so the lost notifications cost nothing once the
    ///     subscription is replaced — whereas a fault is logged and costs a poll interval.
    /// </summary>
    [Fact]
    public async Task ShouldResubscribeGivenOverflowedSubscriptionWhenWaiting()
    {
        // Arrange
        var client = new BoundedStreamClient(2);
        var store = new FitzEventStore(client, TestJson.DomainSerializer(new DomainEventTypeCatalog()));
        await using var subscription = await store.SubscribeAsync(Pattern, TestContext.Current.CancellationToken);
        client.Commit(3);

        // Act
        using (var wait = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
            await subscription.WaitAsync(wait.Token);

        // Assert
        Assert.Equal(2, client.Subscriptions);
        Assert.Equal(1, client.Unsubscribes);
        using (var idle = new CancellationTokenSource(TimeSpan.FromMilliseconds(50)))
        {
            _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await subscription.WaitAsync(idle.Token));
        }

        client.Commit(1);
        using var next = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await subscription.WaitAsync(next.Token);
    }

    /// <summary>
    ///     Verifies disposal that finishes while a replacement subscription is still being established
    ///     neither faults the waiter nor leaves the replacement subscribed.
    /// </summary>
    [Fact]
    public async Task ShouldReleaseReplacementGivenDisposedWhileResubscribing()
    {
        // Arrange
        var client = new GatedResubscribeClient();
        var store = new FitzEventStore(client, TestJson.DomainSerializer(new DomainEventTypeCatalog()));
        var subscription = await store.SubscribeAsync(Pattern, TestContext.Current.CancellationToken);
        client.Overflow();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var wait = subscription.WaitAsync(deadline.Token).AsTask();
        await client.ReplacementRequested.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        // Act
        await subscription.DisposeAsync();
        client.ReleaseReplacement();
        var failure = await Record.ExceptionAsync(() => wait.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));

        // Assert
        Assert.Null(failure);
        Assert.Equal(1, client.ReplacementUnsubscribes);
    }

    // The second subscription is held until released, as a slow broker would hold it.
    sealed class GatedResubscribeClient : IStreamClient
    {
        readonly Channel<StreamCommitEvent> _first = Channel.CreateBounded<StreamCommitEvent>(1);
        readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int _replacementUnsubscribes;
        int _subscriptions;

        public TaskCompletionSource ReplacementRequested { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int ReplacementUnsubscribes => Volatile.Read(ref _replacementUnsubscribes);

        public void Overflow() => _ = _first.Writer.TryComplete(
            new SubscriptionBackpressureException("The local subscription buffer is full"));

        public void ReleaseReplacement() => _release.TrySetResult();

        public async Task<StreamSubscription> SubscribeAsync(string pattern, CancellationToken ct = default)
        {
            if (Interlocked.Increment(ref _subscriptions) == 1)
            {
                return new StreamSubscription(pattern, _first.Reader.ReadAllAsync(CancellationToken.None),
                    static _ => ValueTask.CompletedTask);
            }

            _ = ReplacementRequested.TrySetResult();
            await _release.Task.ConfigureAwait(false);
            var replacement = Channel.CreateUnbounded<StreamCommitEvent>();
            return new StreamSubscription(pattern, replacement.Reader.ReadAllAsync(CancellationToken.None),
                token =>
                {
                    _ = Interlocked.Increment(ref _replacementUnsubscribes);
                    _ = replacement.Writer.TryComplete();
                    return ValueTask.CompletedTask;
                });
        }

        public IAsyncEnumerable<StreamReadBatch> ReadAsync(
            string route,
            ulong startOffset,
            StreamReadMode mode,
            StreamReadOptions? options = null,
            CancellationToken ct = default
        ) => throw new NotSupportedException();

        public Task<IStreamSession> BeginAsync(
            string route,
            ReadOnlyMemory<byte>? ingestMetadata = null,
            CancellationToken ct = default
        ) => throw new NotSupportedException();

        public Task<StreamRecord?> PeekAsync(string route, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<StreamMetadata> MetadataAsync(string route, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    // Buffers commit notifications per subscription and ends one with
    // SubscriptionBackpressureException on overflow, as Fitz's own stream subscription does.
    sealed class BoundedStreamClient(int capacity) : IStreamClient
    {
        readonly Lock _gate = new();
        Channel<StreamCommitEvent>? _commits;
        ulong _offset;
        int _overflows;
        int _subscriptions;
        int _unsubscribes;

        public int Overflows => Volatile.Read(ref _overflows);
        public int Subscriptions => Volatile.Read(ref _subscriptions);
        public int Unsubscribes => Volatile.Read(ref _unsubscribes);

        public void Commit(int count)
        {
            lock (_gate)
            {
                for (var index = 0; index < count; index++)
                {
                    if (_commits!.Writer.TryWrite(new StreamCommitEvent(Pattern.ToString(), _offset++)))
                        continue;

                    _ = Interlocked.Increment(ref _overflows);
                    _ = _commits.Writer.TryComplete(
                        new SubscriptionBackpressureException("The local subscription buffer is full"));
                }
            }
        }

        public Task<StreamSubscription> SubscribeAsync(string pattern, CancellationToken ct = default)
        {
            var commits = Channel.CreateBounded<StreamCommitEvent>(capacity);
            lock (_gate)
                _commits = commits;
            _ = Interlocked.Increment(ref _subscriptions);
            return Task.FromResult(new StreamSubscription(pattern,
                commits.Reader.ReadAllAsync(CancellationToken.None), Unsubscribe));
        }

        ValueTask Unsubscribe(CancellationToken ct)
        {
            _ = Interlocked.Increment(ref _unsubscribes);
            return ValueTask.CompletedTask;
        }

        public IAsyncEnumerable<StreamReadBatch> ReadAsync(
            string route,
            ulong startOffset,
            StreamReadMode mode,
            StreamReadOptions? options = null,
            CancellationToken ct = default
        ) => throw new NotSupportedException();

        public Task<IStreamSession> BeginAsync(
            string route,
            ReadOnlyMemory<byte>? ingestMetadata = null,
            CancellationToken ct = default
        ) => throw new NotSupportedException();

        public Task<StreamRecord?> PeekAsync(string route, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<StreamMetadata> MetadataAsync(string route, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    sealed class SubscribingStreamClient(ChannelReader<StreamCommitEvent> commits) : IStreamClient
    {
        int _unsubscribes;

        public int Unsubscribes => Volatile.Read(ref _unsubscribes);

        public System.Collections.Concurrent.ConcurrentQueue<string> Subscribed { get; } = new();

        public Task<StreamSubscription> SubscribeAsync(string pattern, CancellationToken ct = default)
        {
            Subscribed.Enqueue(pattern);
            return Task.FromResult(new StreamSubscription(pattern, Read(ct), Unsubscribe, Task.CompletedTask));
        }

        public IAsyncEnumerable<StreamReadBatch> ReadAsync(
            string route,
            ulong startOffset,
            StreamReadMode mode,
            StreamReadOptions? options = null,
            CancellationToken ct = default
        ) => throw new NotSupportedException();

        public Task<IStreamSession> BeginAsync(
            string route,
            ReadOnlyMemory<byte>? ingestMetadata = null,
            CancellationToken ct = default
        ) => throw new NotSupportedException();

        public Task<StreamRecord?> PeekAsync(string route, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<StreamMetadata> MetadataAsync(string route, CancellationToken ct = default) =>
            throw new NotSupportedException();

        ValueTask Unsubscribe(CancellationToken ct)
        {
            _ = Interlocked.Increment(ref _unsubscribes);
            return ValueTask.CompletedTask;
        }

        async IAsyncEnumerable<StreamCommitEvent> Read([EnumeratorCancellation] CancellationToken ct)
        {
            await foreach (var commit in commits.ReadAllAsync(ct).ConfigureAwait(false))
                yield return commit;
        }
    }
}
