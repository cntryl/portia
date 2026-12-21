namespace Cntryl.Portia;

/// <summary>Checks the scale benchmark against independently committed broker state.</summary>
[Collection(FitzBrokerCollectionDefinition.Name)]

[Trait("Category", "BrokerIntegration")]
public sealed class PatternScaleDurabilityTests(FitzBrokerFixture broker)
{
    /// <summary>Reads the native projection progress record alongside the reactor checkpoint.</summary>
    [Fact]
    public async Task ShouldVerifyCommittedProgressGivenAProjectorAndAReactor()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var client = await broker.CreateClientAsync();
        var shape = new ScaleShape($"probe-{Guid.NewGuid():N}"[..20], 1, 1, 1, 1);
        var tenant = shape.Tenant(0);
        var area = shape.Area(0);
        var probe = Guid.NewGuid();
        var aggregate = Uuid.CreateVersion4();
        var observations = new ScaleObservations();
        using var errors = new ExceptionCountingLoggerProvider();
        await using var host = new ScaleHost(client, shape, observations, new ScaleCounters(), errors);
        await host.StartAsync(ct);
        await host.Events.AppendAsync(new EventStreamAddress(tenant, area, aggregate.ToString()), 0,
            [DomainEventSeed.Attach(new ScaleBenchmarkEvent(probe), aggregate, 1)], ct);
        var durability = new PatternScaleDurability(client, shape, false, host.Events);

        // Act
        await durability.VerifyAsync(tenant, area, probe, TimeSpan.FromSeconds(30), ct);

        // Assert
        Assert.Equal(2, durability.EffectCount);
    }

    /// <summary>Checkpoint advancement cannot stand in for a missing reactor effect.</summary>
    [Fact]
    public async Task ShouldRejectMissingEffectGivenAdvancedReactorCheckpoint()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var client = await broker.CreateClientAsync();
        var shape = new ScaleShape($"probe-{Guid.NewGuid():N}"[..20], 0, 1, 1, 1);
        var tenant = shape.Tenant(0);
        var area = shape.Area(0);
        var probe = Guid.NewGuid();
        var aggregate = Uuid.CreateVersion4();
        var events = new FitzEventStore(client.Stream, new JsonDomainEventSerializer(
            new DomainEventTypeCatalog().Register<ScaleBenchmarkEvent>(1, "benchmark.scale_event"),
            null, ScaleBenchmarkJsonContext.Default.Options));
        await events.AppendAsync(new EventStreamAddress(tenant, area, aggregate.ToString()), 0,
            [DomainEventSeed.Attach(new ScaleBenchmarkEvent(probe), aggregate, 1)], ct);
        var pattern = EventStreamPattern.ForPattern(tenant, area);
        var tail = await events.GetTailCursorAsync(pattern, ct);
        var checkpoints = new FitzKvCheckpointStore(client.Kv, shape.CheckpointRoute);
        await checkpoints.SaveAsync(new CheckpointIdentity("scale-reactor-0", pattern), new ProjectionCheckpoint(tail), ct);
        var durability = new PatternScaleDurability(client, shape, false, events);

        // Act
        var error = await Record.ExceptionAsync(() =>
            durability.VerifyAsync(tenant, area, probe, TimeSpan.FromSeconds(1), ct));

        // Assert
        Assert.Contains("effect", Assert.IsType<InvalidOperationException>(error).Message, StringComparison.Ordinal);
    }

    /// <summary>Each matching reactor must commit its own marker before reporting completion.</summary>
    [Fact]
    public async Task ShouldCommitAnEffectPerReactorGivenAnAcknowledgedProbe()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var client = await broker.CreateClientAsync();
        var shape = new ScaleShape($"probe-{Guid.NewGuid():N}"[..20], 0, 2, 1, 1);
        var observations = new ScaleObservations();
        var tenant = shape.Tenant(0);
        var probe = Guid.NewGuid();
        var reported = observations.Track(probe, 2);
        var aggregate = Uuid.CreateVersion4();
        using var errors = new ExceptionCountingLoggerProvider();
        await using var host = new ScaleHost(client, shape, observations, new ScaleCounters(), errors);
        await host.StartAsync(ct);

        // Act
        await host.Events.AppendAsync(new EventStreamAddress(tenant, shape.Area(0), aggregate.ToString()), 0,
            [DomainEventSeed.Attach(new ScaleBenchmarkEvent(probe), aggregate, 1)], ct);
        // Assert
        await reported.Done.WaitAsync(TimeSpan.FromSeconds(30), ct);
        var effects = await client.Kv.GetBatchAsync([
            new KvGetBatchRequest($"kv://{tenant}/scale/effects-0", probe.ToByteArray()),
            new KvGetBatchRequest($"kv://{tenant}/scale/effects-1", probe.ToByteArray())
        ], ct);
        Assert.Equal(2, effects.Count);
        Assert.All(effects, result => Assert.True(result is KvFound found && found.Value.Span.SequenceEqual("applied"u8)));
        _ = await host.StopAsync();
    }
}
