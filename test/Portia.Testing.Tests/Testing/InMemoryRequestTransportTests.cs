namespace Cntryl.Portia;

/// <summary>Tests the fixture's broker-free transport boundaries.</summary>
public sealed class InMemoryRequestTransportTests
{
    /// <summary>Reject an invalid replacement without disturbing the existing schedule.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ShouldPreservePriorScheduleGivenMissingHandoffCapability(bool queueOnly)
    {
        // Arrange
        var registered = queueOnly ? RequestTransportId.Queue : RequestTransportId.Schedule;
        var missing = queueOnly ? RequestTransportId.Schedule : RequestTransportId.Queue;
        var route = new RequestRouteAttribute("test", "shared", "action", "run");
        await using var provider = new ServiceCollection().BuildServiceProvider();
        var scheduler = new InMemoryRequestTransports(provider.GetRequiredService<IServiceScopeFactory>(), [
            new(typeof(IdentifiedCommand), [RequestTransportId.Schedule], route,
                new DiscriminatorAttribute("test.shared.existing-schedule")),
            new(typeof(UniversalAction), [registered], route, new DiscriminatorAttribute("test.shared.action"))
        ]);
        var spec = new RequestScheduleSpec("0 * * * *");
        var ct = TestContext.Current.CancellationToken;
        var id = await scheduler.EnsureAsync(new IdentifiedCommand(Uuid.CreateVersion4()),
            new RequestScheduleOptions(spec, RequestActor.System), ct);
        var prior = scheduler.Schedules[id];
        var replacement = spec with { EnqueueOnFiring = true };

        // Act
        var error = await Record.ExceptionAsync(() => scheduler.EnsureAsync(new UniversalAction(2),
            new RequestScheduleOptions(replacement, RequestActor.System), ct).AsTask());

        // Assert
        Assert.Equal(missing, Assert.IsType<InvalidRequestTransportException>(error).Transport);
        Assert.Same(prior, Assert.Single(scheduler.Schedules).Value);
    }

    /// <summary>Queue and notice publication preserve logical request identity.</summary>
    [Fact]
    public async Task ShouldCaptureIdentityGivenQueueAndNoticePublications()
    {
        // Arrange
        await using var app = new ApplicationFixture(builder => builder.AddRequestHandler<UniversalActionHandler>());
        var queue = app.Services.GetRequiredService<IRequestQueuePublisher>();
        var notice = app.Services.GetRequiredService<INoticeRequestSender>();
        var observed = app.Services.GetRequiredService<InMemoryRequestTransports>();
        var request = new UniversalAction(42);
        var metadata = RequestMetadata.FromRequest(request);
        var ct = TestContext.Current.CancellationToken;

        // Act
        await queue.EnqueueAsync(request, new RequestQueueOptions { Metadata = metadata }, ct);
        await notice.PublishAsync(request, new RequestNoticeOptions { Metadata = metadata }, ct);

        // Assert
        Assert.Same(metadata, Assert.Single(observed.Queued).Metadata);
        Assert.Same(metadata, Assert.Single(observed.Notices).Metadata);
    }

    /// <summary>Ensuring a definition keeps one cancellation identity.</summary>
    [Fact]
    public async Task ShouldPreserveCancellationIdentityGivenAnIdenticalSchedule()
    {
        // Arrange
        await using var app = new ApplicationFixture(builder => builder.AddRequestHandler<UniversalActionHandler>());
        var scheduler = app.Services.GetRequiredService<IRequestScheduler>();
        var observed = app.Services.GetRequiredService<InMemoryRequestTransports>();
        var request = new UniversalAction(42);
        var spec = new RequestScheduleSpec("0 * * * *");
        var actor = RequestActor.System;
        var ct = TestContext.Current.CancellationToken;
        var first = await scheduler.EnsureAsync(request, new RequestScheduleOptions(spec, actor), ct);
        var metadata = observed.Schedules[first].Metadata;

        // Act
        var second = await scheduler.EnsureAsync(request, new RequestScheduleOptions(spec, actor), ct);

        // Assert
        Assert.Equal(first, second);
        Assert.Equal(metadata, Assert.Single(observed.Schedules).Value.Metadata);
    }
}
