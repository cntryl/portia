namespace Cntryl.Portia;

/// <summary>Qualifies native queue publication controls and logical request identity.</summary>
public sealed class FitzRequestQueuePublisherOptionsTests
{
    /// <summary>Publication controls reach Fitz while the request, credential, and logical metadata remain intact.</summary>
    [Theory]
    [InlineData(0, 1)]
    [InlineData(3, 2)]
    [InlineData(4, null)]
    public async Task ShouldForwardDelayAndLifetimeWithoutChangingEnvelopeGivenNativeOptions(int seconds, int? hours)
    {
        // Arrange
        var queue = new PublicationQueue();
        var serializer = TestJson.Serializer(RequestTransportId.Queue, typeof(UniversalAction));
        var publisher = new FitzRequestQueuePublisher(queue, serializer);
        var request = new UniversalAction(42);
        var metadata = new RequestMetadata(Uuid.CreateVersion4(), Uuid.CreateVersion4(), Uuid.CreateVersion4());
        var options = new RequestQueueOptions(TimeSpan.FromSeconds(seconds), hours is { } value ? (uint)value : null)
        {
            ActorToken = "actor-token",
            Metadata = metadata
        };

        // Act
        await publisher.EnqueueAsync(request, options, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal("queue://test/shared/action", queue.Route);
        Assert.Equal(new QueueEnqueueOptions(options.Delay,
            options.TtlHours is { } ttl ? TimeSpan.FromHours(ttl) : null), queue.Options);
        Assert.Equal(1, queue.Accepted);
        Assert.Equal(0, queue.DefaultCalls);
        var envelope = serializer.DeserializeEnvelope(queue.Body);
        Assert.Equal(request, envelope.Request);
        Assert.Equal(metadata, envelope.Metadata);
        Assert.Equal("actor-token", envelope.ActorToken);
        Assert.DoesNotContain("actor-token", options.ToString(), StringComparison.Ordinal);
    }

    /// <summary>A generated descriptor for another transport cannot authorize queue publication.</summary>
    [Fact]
    public async Task ShouldRejectBeforeTouchingQueueGivenNoQueueCapability()
    {
        // Arrange
        var queue = new PublicationQueue();
        var serializer = TestJson.Serializer(RequestTransportId.Queue, typeof(UniversalAction));
        var registration = new RequestTransportRegistration(typeof(UniversalAction), [RequestTransportId.Callable],
            new RequestRouteAttribute("test", "shared", "action", "run"), new DiscriminatorAttribute("test.shared.universal-action"));
        var publisher = new FitzRequestQueuePublisher(queue, serializer, new RequestTransportCatalog([registration]));
        var request = new UniversalAction(1);
        var ct = TestContext.Current.CancellationToken;

        // Act
        var failure = await Record.ExceptionAsync(() => publisher.EnqueueAsync(request, ct: ct).AsTask());

        // Assert
        var error = Assert.IsType<InvalidOperationException>(failure);
        Assert.Contains("does not declare transport 'queue'", error.Message, StringComparison.Ordinal);
        Assert.Equal(0, queue.Accepted);
    }

    /// <summary>The publisher keeps an explicitly identified operation when no metadata is supplied.</summary>
    [Fact]
    public async Task ShouldPreserveTypedOperationIdentityGivenPublishingWithOptions()
    {
        // Arrange
        var queue = new PublicationQueue();
        var serializer = TestJson.Serializer(RequestTransportId.Queue, typeof(IdentifiedCommand));
        var publisher = new FitzRequestQueuePublisher(queue, serializer);
        var request = new IdentifiedCommand(Uuid.CreateVersion4());

        // Act
        await publisher.EnqueueAsync(request, new RequestQueueOptions(TtlHours: 1) { ActorToken = "actor-token" },
            TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(request.CommandId, serializer.DeserializeEnvelope(queue.Body).Metadata.RequestId);
    }

    /// <summary>The parent-context helper preserves correlation and causation through the options path.</summary>
    [Fact]
    public async Task ShouldPreserveParentContextGivenPublishingWithOptions()
    {
        // Arrange
        var queue = new PublicationQueue();
        var serializer = TestJson.Serializer(RequestTransportId.Queue, typeof(UniversalAction));
        var publisher = new FitzRequestQueuePublisher(queue, serializer);
        var parent = new RequestContext<UniversalAction>(new UniversalAction(1));
        var options = new RequestQueueOptions(TimeSpan.FromSeconds(2), 1) { ActorToken = "actor-token" };

        // Act
        await publisher.EnqueueChildAsync(new UniversalAction(2), parent, options, TestContext.Current.CancellationToken);

        // Assert
        var metadata = serializer.DeserializeEnvelope(queue.Body).Metadata;
        Assert.Equal(parent.CorrelationId, metadata.CorrelationId);
        Assert.Equal(parent.CauseId, metadata.CausationId);
        Assert.NotEqual(parent.RequestId, metadata.RequestId);
    }

    /// <summary>Invalid durations and lifetimes fail before the provider can enqueue anything.</summary>
    [Theory]
    [InlineData(-1000, 1)]
    [InlineData(1, 1)]
    [InlineData(0, 0)]
    public async Task ShouldRejectBeforeTouchingQueueGivenInvalidOptions(int milliseconds, int hours)
    {
        // Arrange
        var queue = new PublicationQueue();
        var publisher =
            new FitzRequestQueuePublisher(queue, TestJson.Serializer(RequestTransportId.Queue, typeof(UniversalAction)));
        var options = new RequestQueueOptions(TimeSpan.FromMilliseconds(milliseconds), (uint)hours);

        // Act
        var failure = await Record.ExceptionAsync(() => publisher.EnqueueAsync(new UniversalAction(1), options, TestContext.Current.CancellationToken).AsTask());

        // Assert
        _ = Assert.IsType<ArgumentOutOfRangeException>(failure);
        Assert.Equal(0, queue.OptionCalls);
        Assert.Equal(0, queue.DefaultCalls);
    }

    /// <summary>Cancellation before publication cannot reach either provider enqueue operation.</summary>
    [Fact]
    public async Task ShouldLeavePublicationUndispatchedGivenAlreadyCancelled()
    {
        // Arrange
        var queue = new PublicationQueue();
        var publisher =
            new FitzRequestQueuePublisher(queue, TestJson.Serializer(RequestTransportId.Queue, typeof(UniversalAction)));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        // Act
        var failure = await Record.ExceptionAsync(() =>
            publisher.EnqueueAsync(new UniversalAction(1), new RequestQueueOptions(TtlHours: 1), cancellation.Token).AsTask());

        // Assert
        _ = Assert.IsAssignableFrom<OperationCanceledException>(failure);
        Assert.Equal(0, queue.OptionCalls);
        Assert.Equal(0, queue.DefaultCalls);
    }

    /// <summary>Unavailable requested capability does not fall back to an enqueue without the requested lifetime.</summary>
    [Fact]
    public async Task ShouldPropagateFailureWithoutFallbackGivenUnavailableNativeCapability()
    {
        // Arrange
        var queue = new PublicationQueue { SupportsLifetime = false };
        var publisher =
            new FitzRequestQueuePublisher(queue, TestJson.Serializer(RequestTransportId.Queue, typeof(UniversalAction)));

        // Act
        var failure = await Record.ExceptionAsync(() =>
            publisher.EnqueueAsync(new UniversalAction(1), new RequestQueueOptions(TtlHours: 1),
                TestContext.Current.CancellationToken).AsTask());

        // Assert
        _ = Assert.IsType<NotSupportedException>(failure);
        Assert.Equal(1, queue.OptionCalls);
        Assert.Equal(0, queue.Accepted);
        Assert.Equal(0, queue.DefaultCalls);
    }

    /// <summary>Omitting delivery controls preserves the broker's default publication behavior.</summary>
    [Fact]
    public async Task ShouldUseProviderDefaultsGivenNoDeliveryControls()
    {
        // Arrange
        var queue = new PublicationQueue();
        var publisher =
            new FitzRequestQueuePublisher(queue, TestJson.Serializer(RequestTransportId.Queue, typeof(UniversalAction)));

        // Act
        await publisher.EnqueueAsync(new UniversalAction(1), ct: TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(1, queue.DefaultCalls);
        Assert.Equal(0, queue.OptionCalls);
        Assert.Equal(1, queue.Accepted);
    }

    sealed class PublicationQueue : IQueueClient
    {
        internal bool SupportsLifetime { get; init; } = true;
        internal int DefaultCalls { get; private set; }
        internal int OptionCalls { get; private set; }
        internal int Accepted { get; private set; }
        internal string? Route { get; private set; }
        internal ReadOnlyMemory<byte> Body { get; private set; }
        internal QueueEnqueueOptions? Options { get; private set; }

        public Task<ulong> EnqueueAsync(
            string route,
            ReadOnlyMemory<byte> body,
            TimeSpan? delay = null,
            CancellationToken ct = default
        )
        {
            DefaultCalls++;
            return Accept(route, body, new QueueEnqueueOptions(delay));
        }

        public Task<ulong> EnqueueAsync(
            string route,
            ReadOnlyMemory<byte> body,
            QueueEnqueueOptions options,
            CancellationToken ct = default
        )
        {
            OptionCalls++;

            if (options.TimeToLive is not null && !SupportsLifetime)
                return Task.FromException<ulong>(new NotSupportedException("Queue TTL capability was not negotiated."));

            return Accept(route, body, options);
        }

        Task<ulong> Accept(string route, ReadOnlyMemory<byte> body, QueueEnqueueOptions options)
        {
            Route = route;
            Body = body;
            Options = options;
            Accepted++;
            return Task.FromResult(1UL);
        }

        public Task<IQueueReservedItem[]> ReserveAsync(
            string route,
            TimeSpan lease,
            int batchSize = 1,
            TimeSpan? wait = null,
            CancellationToken ct = default
        ) => throw new NotSupportedException();

        public Task<QueueSubscription> SubscribeAsync(string pattern, CancellationToken ct = default)
            => throw new NotSupportedException();
    }
}
