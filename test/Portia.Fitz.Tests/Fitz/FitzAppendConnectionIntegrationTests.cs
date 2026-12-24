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
        var afterRead = connection.Appends.State;

        // Act
        await store.AppendAsync(stream, 0, [Event(1)], ct);
        var afterAppend = connection.Appends.State;
        await provider.DisposeAsync();
        var afterDisposal = connection.Appends.State;

        // Assert
        Assert.Equal(ConnectionState.Disconnected, afterRead);
        Assert.Equal(ConnectionState.Authenticated, afterAppend);
        Assert.Equal(ConnectionState.Closed, afterDisposal);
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
