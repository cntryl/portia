namespace Cntryl.Portia;

/// <summary>Checks the separate append connection against a real broker.</summary>
[Collection(FitzBrokerCollectionDefinition.Name)]
[Trait("Category", "BrokerIntegration")]
public sealed class FitzAppendConnectionIntegrationTests(FitzBrokerFixture broker)
{
    /// <summary>The connection opens with the first append, so a process that never appends keeps one.</summary>
    [Fact]
    public async Task ShouldOpenTheAppendConnectionGivenFirstAppend()
    {
        // Arrange
        using var deadline = Deadline();
        var ct = deadline.Token;
        await using var client = await broker.CreateClientAsync();
        await using var provider = Build(client.Config);
        await provider.GetRequiredService<PortiaDependencyStartup>().RunOrJoinAsync(ct);
        var connection = provider.GetRequiredService<FitzApplicationConnection>();
        var store = provider.GetRequiredService<IEventStore>();
        var stream = Stream();
        _ = await store.ReadAsync(stream, 0, ct).ToListAsync(ct);
        var afterRead = connection.Appends!.Current;

        // Act
        await store.AppendAsync(stream, 0, [Event(1)], ct);
        var opened = await OpenedAsync(connection, ct);

        // Assert
        Assert.Null(afterRead);
        Assert.NotSame(connection.Client, opened);
    }

    /// <summary>The host closes the connection it opened, so a stopped process holds nothing at the broker.</summary>
    [Fact]
    public async Task ShouldCloseTheAppendConnectionGivenDisposedHost()
    {
        // Arrange
        using var deadline = Deadline();
        var ct = deadline.Token;
        await using var client = await broker.CreateClientAsync();
        await using var provider = Build(client.Config);
        await provider.GetRequiredService<PortiaDependencyStartup>().RunOrJoinAsync(ct);
        await provider.GetRequiredService<IEventStore>().AppendAsync(Stream(), 0, [Event(1)], ct);
        var opened = await OpenedAsync(provider.GetRequiredService<FitzApplicationConnection>(), ct);

        // Act
        await provider.DisposeAsync();

        // Assert
        Assert.Equal(ConnectionState.Closed, opened.State);
    }

    /// <summary>
    ///     The separate connection only makes reads faster. A broker that refuses it, for example at its
    ///     connection limit, must not cost the application its writes.
    /// </summary>
    [Fact]
    public async Task ShouldWriteGivenBrokerRefusesASecondConnection()
    {
        // Arrange
        using var deadline = Deadline();
        var ct = deadline.Token;
        var connections = 0;
        await using var client = await broker.CreateClientAsync();
        await using var provider = Build(new ClientConfig(client.Config.Url)
        {
            Timeout = TimeSpan.FromSeconds(3),
            TransportFactory = settings => Interlocked.Increment(ref connections) == 1
                ? TransportResolver.Resolve(settings with { TransportFactory = null })
                : throw new IOException("The connection limit was reached.")
        });
        await provider.GetRequiredService<PortiaDependencyStartup>().RunOrJoinAsync(ct);
        var store = provider.GetRequiredService<IEventStore>();
        var stream = Stream();

        // Act
        await store.AppendAsync(stream, 0, [Event(1)], ct);
        await store.AppendAsync(stream, 1, [Event(2)], ct);
        var stored = await store.ReadAsync(stream, 0, ct).CountAsync(ct);

        // Assert
        Assert.Equal(2, stored);
    }

    /// <summary>A read that starts after an append returns sees its events, although they use different connections.</summary>
    [Fact]
    public async Task ShouldReadEveryConfirmedAppendGivenConcurrentWriters()
    {
        // Arrange
        const int Writers = 16;
        const int Appends = 15;
        using var deadline = Deadline();
        var ct = deadline.Token;
        await using var client = await broker.CreateClientAsync();
        await using var provider = Build(client.Config);
        await provider.GetRequiredService<PortiaDependencyStartup>().RunOrJoinAsync(ct);
        var store = provider.GetRequiredService<IEventStore>();
        await store.AppendAsync(Stream(), 0, [Event(1)], ct);
        _ = await OpenedAsync(provider.GetRequiredService<FitzApplicationConnection>(), ct);

        // Act
        var seen = await Task.WhenAll(Enumerable.Range(0, Writers).Select(async _ =>
        {
            var stream = Stream();
            var counts = new List<int>();

            for (var index = 0; index < Appends; index++)
            {
                await store.AppendAsync(stream, (ulong)index, [Event((ulong)index + 1)], ct);
                counts.Add(await store.ReadAsync(stream, 0, ct).CountAsync(ct));
            }

            return counts;
        }));

        // Assert
        Assert.All(seen, static counts => Assert.Equal(Enumerable.Range(1, Appends), counts));
    }

    static async Task<FitzClient> OpenedAsync(FitzApplicationConnection connection, CancellationToken ct)
    {
        while (true)
        {
            if (connection.Appends!.Current is { } open)
                return open;

            await Task.Delay(TimeSpan.FromMilliseconds(10), ct);
        }
    }

    static CancellationTokenSource Deadline()
    {
        var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        return deadline;
    }

    static EventStreamAddress Stream() => new("append-connection", "orders", Uuid.CreateVersion4().ToString());

    static ValueChanged Event(ulong position) =>
        DomainEventSeed.Attach(new ValueChanged(7), Uuid.CreateVersion4(), position);

    static ServiceProvider Build(ClientConfig settings)
    {
        var services = new ServiceCollection();
        _ = services.AddSingleton<IDomainEventSerializer>(TestJson.DomainSerializer(
            new DomainEventTypeCatalog().Register<ValueChanged>(1, "test.value.changed")));
        _ = services.AddPortia().AddFitz(settings);
        return services.BuildServiceProvider();
    }
}
