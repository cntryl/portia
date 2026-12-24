using System.Runtime.CompilerServices;

namespace Cntryl.Portia;

/// <summary>
///     Event appends get their own connection only where the process stays within two connections, so reads
///     do not wait behind commits.
/// </summary>
public sealed class FitzAppendConnectionTests
{
    static readonly Uri Endpoint = new("ws://127.0.0.1:1/ws");
    static readonly EventStreamAddress Stream = new("tenant", "orders", "one");

    /// <summary>A process without fleet coordination has room for a separate append connection.</summary>
    [Fact]
    public async Task ShouldUseDedicatedAppendClientGivenOwnedConnectionWithoutFleetCoordination()
    {
        // Arrange
        var services = new ServiceCollection();
        _ = services.AddPortia().AddFitz(new ClientConfig(Endpoint));
        await using var provider = services.BuildServiceProvider();

        // Act
        var connection = provider.GetRequiredService<FitzApplicationConnection>();

        // Assert
        Assert.NotNull(connection.Appends);
    }

    /// <summary>A fleet worker already has a coordination connection and must not open a third.</summary>
    [Fact]
    public async Task ShouldAppendOnApplicationClientGivenFleetCoordination()
    {
        // Arrange
        var services = new ServiceCollection();
        _ = services.AddPortia().AddFitz(new ClientConfig(Endpoint), static fitz => fitz
            .UseFleet(new FleetRunOptions { MembershipSelector = "lease://appends/portia-members/*" })
            .AddProcessorStatusReader());
        await using var provider = services.BuildServiceProvider();

        // Act
        var connection = provider.GetRequiredService<FitzApplicationConnection>();

        // Assert
        Assert.NotSame(connection.Client, connection.Coordination);
        Assert.Null(connection.Appends);
    }

    /// <summary>Portia opens no connection of its own beside a borrowed client.</summary>
    [Fact]
    public async Task ShouldAppendOnBorrowedClientGivenBorrowedConnection()
    {
        // Arrange
        await using var client = new FitzClient(new ClientConfig(Endpoint));
        var services = new ServiceCollection();
        _ = services.AddPortia().AddFitz(client);
        await using var provider = services.BuildServiceProvider();

        // Act
        var connection = provider.GetRequiredService<FitzApplicationConnection>();

        // Assert
        Assert.Null(connection.Appends);
    }

    /// <summary>An application that connects Fitz itself keeps the one connection it controls.</summary>
    [Fact]
    public async Task ShouldAppendOnApplicationClientGivenApplicationOwnsConnecting()
    {
        // Arrange
        var services = new ServiceCollection();
        _ = services.AddPortia().AddFitz(new ClientConfig(Endpoint)).RemoveRequiredDependency("fitz");
        await using var provider = services.BuildServiceProvider();

        // Act
        var connection = provider.GetRequiredService<FitzApplicationConnection>();

        // Assert
        Assert.Null(connection.Appends);
    }

    /// <summary>
    ///     Many processes can be refused by the same broker, so one process must not dial again with every write.
    /// </summary>
    [Fact]
    public async Task ShouldSpreadAttemptsGivenBrokerKeepsRefusing()
    {
        // Arrange
        var clock = new ManualTestClock();
        var logger = new CapturingLogger();
        var attempts = 0;
        await using var appends = new FitzAppendConnection(() => new FitzClient(new ClientConfig(Endpoint)
        {
            TransportFactory = settings =>
            {
                _ = Interlocked.Increment(ref attempts);
                throw new IOException($"{settings.Url} refused the connection.");
            }
        }), clock, logger);

        // Act
        await WriteUntilRefusedAsync(appends, logger, 1);
        await WriteOftenAsync(appends);
        var first = Volatile.Read(ref attempts);
        clock.Advance(FitzAppendConnection.InitialRetryDelay / 4);
        await WriteOftenAsync(appends);
        var early = Volatile.Read(ref attempts);
        clock.Advance(FitzAppendConnection.InitialRetryDelay);
        await WriteUntilRefusedAsync(appends, logger, 2);
        var second = Volatile.Read(ref attempts);

        // Assert
        Assert.Equal((1, 1, 2), (first, early, second));
        Assert.Null(appends.Current);
    }

    /// <summary>A client that Fitz rejected never connects again, so a later attempt needs a new one.</summary>
    [Fact]
    public async Task ShouldReplaceTheClientGivenItWasClosedForGood()
    {
        // Arrange
        var clock = new ManualTestClock();
        var logger = new CapturingLogger();
        var created = new List<FitzClient>();
        await using var appends = new FitzAppendConnection(() =>
        {
            var client = new FitzClient(new ClientConfig(Endpoint));
            created.Add(client);
            client.DisposeAsync().AsTask().GetAwaiter().GetResult();
            return client;
        }, clock, logger);
        await WriteUntilRefusedAsync(appends, logger, 1);
        clock.Advance(FitzAppendConnection.MaximumRetryDelay);

        // Act
        await WriteUntilRefusedAsync(appends, logger, 2);

        // Assert
        Assert.Equal(2, created.Distinct().Count());
    }

    /// <summary>Stopping the host must not wait for a broker that never answers.</summary>
    [Fact]
    public async Task ShouldStopPromptlyGivenAttemptStillRunning()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var dialing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var appends = new FitzAppendConnection(() => new FitzClient(new ClientConfig(Endpoint)
        {
            TokenProvider = async token =>
            {
                _ = dialing.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return "";
            }
        }), TimeProvider.System, null);
        appends.Open();
        await dialing.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

        // Act
        var error = await Record.ExceptionAsync(() => appends.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));

        // Assert
        Assert.Null(error);
        Assert.Null(appends.Current);
    }

    /// <summary>Appends use their own connection and ordinary reads stay on the application's.</summary>
    [Fact]
    public async Task ShouldKeepReadsOffTheAppendConnectionGivenSeparateConnections()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var records = new List<StreamRecord>();
        var reads = new Connection(records);
        var appends = new Connection(records);
        var store = Store(reads, appends);

        // Act
        await store.AppendAsync(Stream, 0, [Event()], ct);
        var stored = await store.ReadAsync(Stream, 0, ct).ToListAsync(ct);

        // Assert
        _ = Assert.Single(stored);
        Assert.Equal(["begin", "append", "commit"], appends.Calls);
        Assert.Equal(["read"], reads.Calls.Distinct());
    }

    /// <summary>Only the append connection orders a confirmation read behind the commit it has to settle.</summary>
    [Fact]
    public async Task ShouldConfirmOnTheAppendConnectionGivenLostCommitReply()
    {
        // Arrange
        var records = new List<StreamRecord>();
        var reads = new Connection(records);
        var appends = new Connection(records) { LosesCommitReply = true };
        var store = Store(reads, appends);

        // Act
        await store.AppendAsync(Stream, 0, [Event()], TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(["begin", "append", "commit", "rollback", "read"], appends.Calls);
        Assert.Empty(reads.Calls);
    }

    static FitzEventStore Store(Connection reads, Connection appends) => new(reads, Serializer(), null,
        TimeProvider.System, () => appends);

    // Asks as a series of writes does until that many attempts have failed, however long each one takes.
    static async Task WriteUntilRefusedAsync(FitzAppendConnection appends, CapturingLogger logger, int attempts)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));

        while (logger.Entries.Count < attempts)
        {
            appends.Open();
            await Task.Delay(TimeSpan.FromMilliseconds(1), deadline.Token);
        }
    }

    // Asks repeatedly, as a series of writes does, and leaves time for any attempt that starts to finish.
    static async Task WriteOftenAsync(FitzAppendConnection appends)
    {
        for (var write = 0; write < 20; write++)
        {
            appends.Open();
            await Task.Delay(TimeSpan.FromMilliseconds(5), TestContext.Current.CancellationToken);
        }
    }

    static JsonDomainEventSerializer Serializer() => TestJson.DomainSerializer(
        new DomainEventTypeCatalog().Register<ValueChanged>(1, "test.value.changed"));

    static ValueChanged Event() => DomainEventSeed.Attach(new ValueChanged(7), Uuid.CreateVersion4(), 1);

    // Two connections to one broker: each records its own calls, and both see the same committed records.
    sealed class Connection(List<StreamRecord> records) : IStreamClient, IStreamSession
    {
        readonly List<StreamRecord> _pending = [];

        public List<string> Calls { get; } = [];

        public bool LosesCommitReply { get; init; }

        public Task<IStreamSession> BeginAsync(
            string route,
            ReadOnlyMemory<byte>? ingestMetadata = null,
            CancellationToken ct = default
        )
        {
            Calls.Add("begin");
            return Task.FromResult<IStreamSession>(this);
        }

        public Task<ulong?> AppendAsync(
            ulong expectedOffset,
            ReadOnlyMemory<byte> body,
            ReadOnlyMemory<byte>? metadata = null,
            string? discriminator = null,
            CancellationToken ct = default
        )
        {
            Calls.Add("append");
            _pending.Add(new StreamRecord(Stream.ToString(), expectedOffset, 0, 0, null, body, metadata, 0));
            return Task.FromResult<ulong?>(expectedOffset);
        }

        public Task CommitAsync(StreamCommitMode mode, CancellationToken ct = default)
        {
            Calls.Add("commit");
            records.AddRange(_pending);
            return LosesCommitReply ? throw new IOException("The commit reply was lost.") : Task.CompletedTask;
        }

        public Task RollbackAsync(CancellationToken ct = default)
        {
            Calls.Add("rollback");
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public async IAsyncEnumerable<StreamReadBatch> ReadAsync(
            string route,
            ulong startOffset,
            StreamReadMode mode,
            StreamReadOptions? options = null,
            [EnumeratorCancellation] CancellationToken ct = default
        )
        {
            Calls.Add("read");
            await Task.CompletedTask;
            var items = records.Where(record => record.Offset >= startOffset)
                .Select(record => new StreamReadItem(route, StreamReadItemKind.Event, record)).ToArray();
            yield return new StreamReadBatch(items, startOffset, startOffset + (ulong)items.Length, true);
        }

        public Task<StreamRecord?> PeekAsync(string route, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<StreamMetadata> MetadataAsync(string route, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<StreamSubscription> SubscribeAsync(string pattern, CancellationToken ct = default) => throw new NotSupportedException();
    }
}
