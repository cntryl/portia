using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;

namespace Cntryl.Portia.Consumer;

public sealed class QueueConsumerContractTests
{
    [Theory]
    [InlineData(4)]
    [InlineData(30)]
    public async Task ShouldUseNativeNackWithVisibilityDelayGivenConfiguredAbandonment(int leaseSeconds)
    {
        // Arrange
        var serializer = ConsumerJson.CreateSerializer();
        var item = new Reserved(Serialize(serializer, new ScopeRequest(Uuid.CreateVersion4())))
        { SupportsNack = true };
        var consumer = new FitzRequestQueueConsumer(new QueueClient([item]), serializer,
            "queue://consumer/scopes/delivery", ConsumerJson.Catalog(), (ulong)leaseSeconds,
            timeProvider: new ManualClock());

        // Act
        await using var reader = consumer.ReadAsync(TestContext.Current.CancellationToken).GetAsyncEnumerator(TestContext.Current.CancellationToken);

        // Assert
        Assert.True(await reader.MoveNextAsync());

        await reader.Current.AbandonAsync(TestContext.Current.CancellationToken);

        Assert.Equal(1, item.Nacks);
        Assert.Equal(TimeSpan.FromSeconds(leaseSeconds), item.NackDelay);
        Assert.Equal(0, item.Completions);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(7)]
    public async Task ShouldUseNativeNackWithRequestedDelayGivenExplicitRetry(int seconds)
    {
        // Arrange
        var serializer = ConsumerJson.CreateSerializer();
        var item = new Reserved(Serialize(serializer, new ScopeRequest(Uuid.CreateVersion4())))
        { SupportsNack = true };
        var consumer = new FitzRequestQueueConsumer(new QueueClient([item]), serializer,
            "queue://consumer/scopes/delivery", ConsumerJson.Catalog(), timeProvider: new ManualClock());

        // Act
        await using var reader = consumer.ReadAsync(TestContext.Current.CancellationToken).GetAsyncEnumerator(TestContext.Current.CancellationToken);

        // Assert
        Assert.True(await reader.MoveNextAsync());

        await reader.Current.RetryAsync(TimeSpan.FromSeconds(seconds), TestContext.Current.CancellationToken);

        Assert.Equal(1, item.Nacks);
        Assert.Equal(TimeSpan.FromSeconds(seconds), item.NackDelay);
        Assert.Equal(0, item.Completions);
    }

    [Fact]
    public async Task ShouldFallBackToExpiryGivenUnsupportedNativeNackAndDefaultAbandonment()
    {
        // Arrange
        var serializer = ConsumerJson.CreateSerializer();
        var implicitItem = new Reserved(Serialize(serializer, new ScopeRequest(Uuid.CreateVersion4())));
        var explicitItem = new Reserved(Serialize(serializer, new ScopeRequest(Uuid.CreateVersion4())));
        var queue = new QueueClient([implicitItem, explicitItem]);
        var consumer = new FitzRequestQueueConsumer(queue, serializer,
            "queue://consumer/scopes/delivery", ConsumerJson.Catalog(), timeProvider: new ManualClock());

        // Act
        await using var reader = consumer.ReadAsync(TestContext.Current.CancellationToken).GetAsyncEnumerator(TestContext.Current.CancellationToken);

        // Assert
        Assert.True(await reader.MoveNextAsync());
        await reader.Current.AbandonAsync(TestContext.Current.CancellationToken);
        Assert.Equal(1, implicitItem.NackCalls);
        Assert.Equal(0, implicitItem.Nacks);
        Assert.Equal(0, implicitItem.Completions);

        Assert.True(await reader.MoveNextAsync());
        _ = await Assert.ThrowsAsync<NotSupportedException>(() =>
            reader.Current.RetryAsync(TimeSpan.FromSeconds(7), TestContext.Current.CancellationToken).AsTask());
        Assert.Equal(1, explicitItem.NackCalls);
        Assert.Equal(0, explicitItem.Nacks);
        Assert.Equal(0, explicitItem.Completions);
        Assert.Equal(0, queue.Enqueues);
    }

    [Fact]
    public async Task ShouldStopRenewalBeforeNackGivenRetryToAvoidExtendRacingReleasedLease()
    {
        // Arrange
        var clock = new ManualClock();
        var serializer = ConsumerJson.CreateSerializer();
        var item = new Reserved(Serialize(serializer, new ScopeRequest(Uuid.CreateVersion4())))
        { SupportsNack = true, BlockNack = true, CloseOnNack = true };
        var consumer = new FitzRequestQueueConsumer(new QueueClient([item]), serializer,
            "queue://consumer/scopes/delivery", ConsumerJson.Catalog(), 4, timeProvider: clock);

        // Act
        await using var reader = consumer.ReadAsync(TestContext.Current.CancellationToken).GetAsyncEnumerator(TestContext.Current.CancellationToken);

        // Assert
        Assert.True(await reader.MoveNextAsync());
        _ = await clock.WaitForDelayAsync(TestContext.Current.CancellationToken);
        var retry = reader.Current.RetryAsync(TimeSpan.FromSeconds(7), TestContext.Current.CancellationToken).AsTask();
        await item.NackStarted.Task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);

        try
        {
            clock.Advance(TimeSpan.FromSeconds(2));
        }
        finally
        {
            _ = item.ReleaseNack.TrySetResult();
            await retry;
        }


        Assert.Equal(0, item.Extensions);
        Assert.Equal(1, item.Nacks);
        Assert.False(reader.Current.ReservationCancellation.IsCancellationRequested);
    }

    [Fact]
    public async Task ShouldNotNackGivenFailedAcknowledgment()
    {
        // Arrange
        var serializer = ConsumerJson.CreateSerializer();
        var item = new Reserved(Serialize(serializer, new ScopeRequest(Uuid.CreateVersion4())))
        { SupportsNack = true, FailCompletion = true };
        var consumer = new FitzRequestQueueConsumer(new QueueClient([item]), serializer,
            "queue://consumer/scopes/delivery", ConsumerJson.Catalog(), timeProvider: new ManualClock());

        // Act
        await using var reader = consumer.ReadAsync(TestContext.Current.CancellationToken).GetAsyncEnumerator(TestContext.Current.CancellationToken);

        // Assert
        Assert.True(await reader.MoveNextAsync());
        _ = await Assert.ThrowsAsync<IOException>(() => reader.Current.CompleteAsync(TestContext.Current.CancellationToken).AsTask());

        _ = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            reader.Current.RetryAsync(TimeSpan.Zero, TestContext.Current.CancellationToken).AsTask());

        Assert.Equal(0, item.NackCalls);
        Assert.Equal(0, item.Completions);
    }

    [Fact]
    public async Task ShouldNotNackGivenLostReservationWhenExplicitRetry()
    {
        // Arrange
        var clock = new ManualClock();
        var serializer = ConsumerJson.CreateSerializer();
        var item = new Reserved(Serialize(serializer, new ScopeRequest(Uuid.CreateVersion4())))
        { SupportsNack = true, FailExtension = true };
        var consumer = new FitzRequestQueueConsumer(new QueueClient([item]), serializer,
            "queue://consumer/scopes/delivery", ConsumerJson.Catalog(), 4, timeProvider: clock);

        // Act
        await using var reader = consumer.ReadAsync(TestContext.Current.CancellationToken).GetAsyncEnumerator(TestContext.Current.CancellationToken);

        // Assert
        Assert.True(await reader.MoveNextAsync());
        var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var observed = reader.Current.ReservationCancellation.Register(lost.SetResult);
        _ = await clock.WaitForDelayAsync(TestContext.Current.CancellationToken);
        clock.Advance(TimeSpan.FromSeconds(2));
        await lost.Task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);

        _ = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            reader.Current.RetryAsync(TimeSpan.Zero, TestContext.Current.CancellationToken).AsTask());

        Assert.Equal(0, item.NackCalls);
        Assert.Equal(0, item.Completions);
    }

    static ReadOnlyMemory<byte> Serialize(JsonRequestSerializer serializer, ScopeRequest request)
        => serializer.Serialize(request, null, RequestMetadata.Create(), null);

    [Fact]
    public async Task ShouldPreserveDelayAndRejectLifetimeGivenQueuePublicationOptions()
    {
        // Arrange
        var queue = new QueueClient([]);
        var delay = TimeSpan.FromSeconds(3);

        // Act
        _ = await queue.EnqueueAsync("queue://consumer/scopes/delivery", ReadOnlyMemory<byte>.Empty,
            new QueueEnqueueOptions(Delay: delay), TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(1, queue.Enqueues);
        Assert.Equal(delay, queue.EnqueueDelay);
        await Assert.ThrowsAsync<NotSupportedException>(() => queue.EnqueueAsync(
            "queue://consumer/scopes/delivery", ReadOnlyMemory<byte>.Empty,
            new QueueEnqueueOptions(TimeToLive: TimeSpan.FromHours(1)), TestContext.Current.CancellationToken));
        Assert.Equal(1, queue.Enqueues);
    }

    [Fact]
    public async Task ShouldNotAcknowledgeOrDisposeReservationGivenUnsupportedNativeNack()
    {
        // Arrange
        var item = new Reserved(ReadOnlyMemory<byte>.Empty);

        // Act
        var error = await Record.ExceptionAsync(() => item.NackAsync(ct: TestContext.Current.CancellationToken));

        // Assert
        _ = Assert.IsType<NotSupportedException>(error);
        Assert.Equal(0, item.Completions);
        Assert.Equal(0, item.Disposals);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldRenewAndThenStopGivenActiveReservationAfterAcknowledgmentOrAbandonment(bool acknowledge)
    {
        // Arrange
        var clock = new ManualClock();
        var serializer = ConsumerJson.CreateSerializer();
        var item = new Reserved(Serialize(serializer, new ScopeRequest(Uuid.CreateVersion4())));
        var consumer = new FitzRequestQueueConsumer(new QueueClient([item]), serializer,
            "queue://consumer/scopes/delivery",
            ConsumerJson.Catalog(), 4, timeProvider: clock);

        // Act
        await using var reader = consumer.ReadAsync(TestContext.Current.CancellationToken).GetAsyncEnumerator(TestContext.Current.CancellationToken);

        // Assert
        Assert.True(await reader.MoveNextAsync());
        Assert.Equal(TimeSpan.FromSeconds(2), await clock.WaitForDelayAsync(TestContext.Current.CancellationToken));
        clock.Advance(TimeSpan.FromSeconds(2));
        await item.Extended.Task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        _ = await clock.WaitForDelayAsync(TestContext.Current.CancellationToken);

        if (acknowledge)
            await reader.Current.CompleteAsync(TestContext.Current.CancellationToken);
        else
            await reader.Current.AbandonAsync(TestContext.Current.CancellationToken);


        clock.Advance(TimeSpan.FromDays(1));
        Assert.Equal(1, item.Extensions);
        Assert.Equal(acknowledge ? 1 : 0, item.Completions);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldReleaseFitzItemGivenSettledReservation(bool acknowledge)
    {
        // Arrange
        var serializer = ConsumerJson.CreateSerializer();
        var item = new Reserved(Serialize(serializer, new ScopeRequest(Uuid.CreateVersion4())));
        var consumer = new FitzRequestQueueConsumer(new QueueClient([item]), serializer,
            "queue://consumer/scopes/delivery", ConsumerJson.Catalog(), 4, timeProvider: new ManualClock());

        // Act
        var reader = consumer.ReadAsync(TestContext.Current.CancellationToken).GetAsyncEnumerator(TestContext.Current.CancellationToken);

        // Assert
        Assert.True(await reader.MoveNextAsync());

        if (acknowledge)
            await reader.Current.CompleteAsync(TestContext.Current.CancellationToken);
        else
            await reader.Current.AbandonAsync(TestContext.Current.CancellationToken);


        await reader.DisposeAsync();

        Assert.Equal(1, item.Disposals);
    }

    // Renewal cannot overlap the acknowledgment against a real Fitz item: COMPLETE moves the item
    // to "completing", after which EXTEND fails locally with ITEM_CLOSED, and an EXTEND already on
    // the wire can reach the broker after COMPLETE retired the lease token. Either way the renewal
    // loop would report a fault and signal a lost reservation for a delivery being acknowledged.
    // So acknowledgment stops renewal first. The last renewal left at least half a lease, and a
    // COMPLETE has to fit inside the lease regardless, since Fitz rejects it once the token expires.
    [Fact]
    public async Task ShouldStopRenewalGivenAcknowledgmentToAvoidRacingCompletion()
    {
        // Arrange
        var clock = new ManualClock();
        var serializer = ConsumerJson.CreateSerializer();
        var item = new Reserved(Serialize(serializer, new ScopeRequest(Uuid.CreateVersion4())))
        { BlockCompletion = true, CloseOnCompletion = true };
        var consumer = new FitzRequestQueueConsumer(new QueueClient([item]), serializer,
            "queue://consumer/scopes/delivery",
            ConsumerJson.Catalog(), 4, timeProvider: clock);

        // Act
        await using var reader = consumer.ReadAsync(TestContext.Current.CancellationToken).GetAsyncEnumerator(TestContext.Current.CancellationToken);

        // Assert
        Assert.True(await reader.MoveNextAsync());
        var delivery = reader.Current;
        _ = await clock.WaitForDelayAsync(TestContext.Current.CancellationToken);
        var complete = delivery.CompleteAsync(TestContext.Current.CancellationToken).AsTask();
        await item.CompletionStarted.Task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);

        try
        {
            clock.Advance(TimeSpan.FromSeconds(2));
        }
        finally
        {
            _ = item.ReleaseCompletion.TrySetResult();
            await complete;
        }


        Assert.Equal(0, item.Extensions);
        Assert.Equal(1, item.Completions);
        Assert.False(delivery.ReservationCancellation.IsCancellationRequested);
    }

    // A wake-up only says "reserve again", so one that arrives while a reserve is already due is
    // redundant. Draining them before every reserve keeps a consumer that never runs dry from
    // filling the bounded subscription buffer, which Fitz ends with SubscriptionBackpressureException.
    [Fact]
    public async Task ShouldDrainWakeUpsGivenBusyConsumerToAvoidOverflow()
    {
        // Arrange
        var serializer = ConsumerJson.CreateSerializer();
        var queue = new WakingQueueClient(4);

        for (var index = 0; index < 3; index++)
            queue.Enqueue(new Reserved(Serialize(serializer, new ScopeRequest(Uuid.CreateVersion4()))));

        var consumer = new FitzRequestQueueConsumer(queue, serializer, "queue://consumer/scopes/delivery",
            ConsumerJson.Catalog(), 4, timeProvider: new ManualClock());

        // Act
        await using var reader = consumer.ReadAsync(TestContext.Current.CancellationToken).GetAsyncEnumerator(TestContext.Current.CancellationToken);

        // Assert
        for (var round = 0; round < 12; round++)
        {
            Assert.True(await reader.MoveNextAsync());
            await reader.Current.CompleteAsync(TestContext.Current.CancellationToken);
            queue.Enqueue(new Reserved(Serialize(serializer, new ScopeRequest(Uuid.CreateVersion4()))));
        }

        await DrainAndWakeAsync(reader, queue, serializer, 3);

        Assert.Equal(1, queue.Subscriptions);
        Assert.Equal(0, queue.Overflows);
    }

    // A burst larger than the buffer can still arrive while one delivery runs. Losing wake-ups is
    // harmless when the next step is a reserve anyway, so the overflow resubscribes and reserves
    // rather than ending the read loop with an error.
    [Fact]
    public async Task ShouldResubscribeAndReserveGivenWakeUpOverflow()
    {
        // Arrange
        var serializer = ConsumerJson.CreateSerializer();
        var queue = new WakingQueueClient(2);
        queue.Enqueue(new Reserved(Serialize(serializer, new ScopeRequest(Uuid.CreateVersion4()))));
        var consumer = new FitzRequestQueueConsumer(queue, serializer, "queue://consumer/scopes/delivery",
            ConsumerJson.Catalog(), 4, timeProvider: new ManualClock());

        // Act
        await using var reader = consumer.ReadAsync(TestContext.Current.CancellationToken).GetAsyncEnumerator(TestContext.Current.CancellationToken);

        // Assert
        Assert.True(await reader.MoveNextAsync());

        for (var index = 0; index < 5; index++)
            queue.Enqueue(new Reserved(Serialize(serializer, new ScopeRequest(Uuid.CreateVersion4()))));

        await reader.Current.CompleteAsync(TestContext.Current.CancellationToken);

        await DrainAndWakeAsync(reader, queue, serializer, 5);

        Assert.Equal(2, queue.Subscriptions);
        Assert.True(queue.SubscribedBeforeEveryReserve);
    }

    // Consumes the ready items, then proves the consumer is parked on a live subscription: with the
    // backstop clock never advanced, only the next enqueue's wake-up can deliver the following item.
    static async Task DrainAndWakeAsync(
        IAsyncEnumerator<IQueuedRequest> reader,
        WakingQueueClient queue,
        JsonRequestSerializer serializer,
        int ready
    )
    {
        for (var index = 0; index < ready; index++)
        {
            Assert.True(await reader.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
            await reader.Current.CompleteAsync();
        }

        var parked = queue.Parked;
        var next = reader.MoveNextAsync().AsTask();
        await parked.WaitAsync(TimeSpan.FromSeconds(5));
        queue.Enqueue(new Reserved(Serialize(serializer, new ScopeRequest(Uuid.CreateVersion4()))));
        Assert.True(await next.WaitAsync(TimeSpan.FromSeconds(5)));
        await reader.Current.CompleteAsync();
    }

    [Fact]
    public async Task ShouldCancelDeliveryWithoutAcknowledgingGivenRenewalLoss()
    {
        // Arrange
        var clock = new ManualClock();
        var serializer = ConsumerJson.CreateSerializer();
        var failed = new Reserved(Serialize(serializer, new ScopeRequest(Uuid.CreateVersion4(), 2)))
        { FailExtension = true };
        var success = new Reserved(Serialize(serializer, new ScopeRequest(Uuid.CreateVersion4())));
        var queue = new QueueClient([failed, success]);
        var services = ConsumerHost.CreateServices();
        _ = services.AddAccounts();
        _ = services.AddScoped<IRequestActorValidator, DeliveryScopeTests.ScopeValidator>();
        _ = services.AddScoped<IQueuedRequestTerminalHandler, TestTerminalHandler>();
        _ = services.AddSingleton<IRequestQueueConsumer>(new FitzRequestQueueConsumer(queue, serializer,
            "queue://consumer/scopes/delivery",
            ConsumerJson.Catalog(), 4, timeProvider: clock));
        _ = services.AddPortiaQueueRunner();
        await using var provider = ConsumerHost.Build(services);
        using var cancellation = new CancellationTokenSource();

        // Act
        var run = provider.GetRequiredService<QueueRunner>().RunAsync(cancellation.Token);

        // Assert
        try
        {
            await provider.GetRequiredService<ConsumerHost.Effects>().WaitForAsync("nested");
            _ = await clock.WaitForDelayAsync(TestContext.Current.CancellationToken);
            _ = await clock.WaitForDelayAsync(TestContext.Current.CancellationToken);
            clock.Advance(TimeSpan.FromSeconds(2));
            await queue.Idle.Task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
            Assert.Equal(0, failed.Completions);
            Assert.Equal(0, failed.NackCalls);
            Assert.Equal(1, success.Completions);
            Assert.Equal(0, queue.Enqueues);
            Assert.All(provider.GetRequiredService<ConsumerHost.Effects>().Scopes.Values, Assert.True);
            Assert.All(provider.GetRequiredService<ConsumerHost.Effects>().Scopes.Values, Assert.True);
        }
        finally
        {
            cancellation.Cancel();

            try
            {
                await run;
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
            }
        }
    }

    [Fact]
    public async Task ShouldCleanUpReservationGivenFailingCancellationCallback()
    {
        // Arrange
        var clock = new ManualClock();
        var serializer = ConsumerJson.CreateSerializer();
        var failed = new Reserved(Serialize(serializer, new ScopeRequest(Uuid.CreateVersion4())))
        { FailExtension = true };
        var success = new Reserved(Serialize(serializer, new ScopeRequest(Uuid.CreateVersion4())));
        var consumer = new FitzRequestQueueConsumer(new QueueClient([failed, success]), serializer,
            "queue://consumer/scopes/delivery", ConsumerJson.Catalog(), 4, timeProvider: clock);

        // Act
        await using var reader = consumer.ReadAsync(TestContext.Current.CancellationToken).GetAsyncEnumerator(TestContext.Current.CancellationToken);

        // Assert
        Assert.True(await reader.MoveNextAsync());
        var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var failingCallback = reader.Current.ReservationCancellation.Register(() =>
            throw new IOException("Application cancellation callback failed"));
        using var observed = reader.Current.ReservationCancellation.Register(lost.SetResult);
        _ = await clock.WaitForDelayAsync(TestContext.Current.CancellationToken);
        _ = await clock.WaitForDelayAsync(TestContext.Current.CancellationToken);
        clock.Advance(TimeSpan.FromSeconds(2));
        await lost.Task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        await reader.Current.AbandonAsync(TestContext.Current.CancellationToken);
        Assert.Equal(0, failed.NackCalls);
        Assert.True(await reader.MoveNextAsync());
        await reader.Current.CompleteAsync(TestContext.Current.CancellationToken);
        Assert.Equal(0, failed.Completions);
        Assert.Equal(1, success.Completions);
    }

    [Fact]
    public async Task ShouldSubscribeBeforeReserveAndReportNoAttemptGivenImmediateReserve()
    {
        // Arrange
        var serializer = ConsumerJson.CreateSerializer();
        var item = new Reserved(Serialize(serializer, new ScopeRequest(Uuid.CreateVersion4())));
        var queue = new QueueClient([item]);
        var consumer = new FitzRequestQueueConsumer(queue, serializer, "queue://consumer/scopes/delivery",
            ConsumerJson.Catalog());

        // Act
        await using var reader = consumer.ReadAsync(TestContext.Current.CancellationToken).GetAsyncEnumerator(TestContext.Current.CancellationToken);

        // Assert
        Assert.True(await reader.MoveNextAsync());
        Assert.True(queue.SubscribedBeforeReserve);
        Assert.Equal((0, 1), (queue.WaitSeconds, queue.BatchSize));
        Assert.Equal(0U, reader.Current.Attempt);
        Assert.False(reader.Current.SupportsDurableAttempts);
        await reader.Current.CompleteAsync(TestContext.Current.CancellationToken);
        Assert.Equal(1, item.Completions);
        Assert.Equal(0, queue.Enqueues);
    }

    [Fact]
    public async Task ShouldLeaveUnacknowledgedGivenMalformedUnexpectedOrTerminalFailures()
    {
        // Arrange
        var serializer = ConsumerJson.CreateSerializer();
        var malformed = new Reserved("{"u8.ToArray());
        var failed = new Reserved(Serialize(serializer, new ScopeRequest(Uuid.CreateVersion4(), 1)));
        var terminal = new Reserved(Serialize(serializer, new ScopeRequest(Uuid.CreateVersion4(), 3)));
        var success = new Reserved(Serialize(serializer, new ScopeRequest(Uuid.CreateVersion4())));
        var queue = new QueueClient([malformed, failed, terminal, success]);
        var terminalHandler = new TerminalHandler();
        var services = ConsumerHost.CreateServices();
        _ = services.AddAccounts();
        _ = services.AddScoped<IRequestActorValidator, DeliveryScopeTests.ScopeValidator>();
        _ = services.AddSingleton<IRequestQueueConsumer>(new FitzRequestQueueConsumer(queue, serializer,
            "queue://consumer/scopes/delivery", ConsumerJson.Catalog()));
        _ = services.AddSingleton<IQueuedRequestTerminalHandler>(terminalHandler);
        _ = services.AddPortiaQueueRunner();
        await using var provider = ConsumerHost.Build(services);
        using var cancellation = new CancellationTokenSource();

        // Act
        var run = provider.GetRequiredService<QueueRunner>().RunAsync(cancellation.Token);

        // Assert
        try
        {
            var completed = await Task.WhenAny(queue.Idle.Task, run).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            await completed;
            Assert.Same(queue.Idle.Task, completed);
            Assert.Equal(0, malformed.Completions);
            Assert.Equal(0, failed.Completions);
            Assert.Equal(0, terminal.Completions);
            Assert.Equal(1, success.Completions);
            Assert.Collection(terminalHandler.Contexts,
                malformedContext =>
                {
                    Assert.Equal(QueuedRequestTerminalReason.DeserializationFailure, malformedContext.Reason);
                    Assert.Null(malformedContext.Request);
                    Assert.Null(malformedContext.Metadata);
                },
                terminalContext =>
                {
                    Assert.Equal(QueuedRequestTerminalReason.PermanentFailure, terminalContext.Reason);
                    Assert.Equal("Terminal rejection", terminalContext.Error?.Message);
                });
            Assert.Equal(0, queue.Enqueues);
        }
        finally
        {
            cancellation.Cancel();

            try
            {
                await run;
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
            }
        }
    }

    [Fact]
    public async Task ShouldRetainEnvelopeUnacknowledgedGivenTransportMismatch()
    {
        // Arrange
        var registration = new RequestTransportRegistration(typeof(ScopeRequest),
            [new RequestTransportId("callable")],
            new RequestRouteAttribute("consumer", "scopes", "delivery", "run"),
            new DiscriminatorAttribute("consumer.scopes.scope-request"));
        var serializer = new JsonRequestSerializer([registration], ConsumerJson.Options());
        var metadata = RequestMetadata.Create();
        var request = new ScopeRequest(Uuid.CreateVersion4());
        var item = new Reserved(serializer.Serialize(request, null, metadata, null));
        var queue = new QueueClient([item]);
        var terminalHandler = new TerminalHandler();
        var services = ConsumerHost.CreateServices();
        _ = services.AddAccounts();
        _ = services.AddScoped<IRequestActorValidator, DeliveryScopeTests.ScopeValidator>();
        _ = services.AddSingleton<IRequestQueueConsumer>(new FitzRequestQueueConsumer(queue, serializer,
            "queue://consumer/scopes/delivery", new RequestTransportCatalog([registration])));
        _ = services.AddSingleton<IQueuedRequestTerminalHandler>(terminalHandler);
        _ = services.AddPortiaQueueRunner();
        await using var provider = ConsumerHost.Build(services);
        using var cancellation = new CancellationTokenSource();

        // Act
        var run = provider.GetRequiredService<QueueRunner>().RunAsync(cancellation.Token);

        // Assert
        try
        {
            var completed = await Task.WhenAny(queue.Idle.Task, run).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            await completed;

            Assert.Same(queue.Idle.Task, completed);
            var failure = Assert.Single(terminalHandler.Contexts);
            Assert.Equal(QueuedRequestTerminalReason.InvalidTransport, failure.Reason);
            Assert.Equal(request, Assert.IsType<ScopeRequest>(failure.Request));
            Assert.Equal(metadata, failure.Metadata);
            _ = Assert.IsType<InvalidRequestTransportException>(failure.Exception);
            Assert.Equal(0, item.Completions);
            Assert.Empty(provider.GetRequiredService<ConsumerHost.Effects>().Items);
        }
        finally
        {
            cancellation.Cancel();

            try
            {
                await run;
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
            }
        }
    }

    sealed class TerminalHandler : IQueuedRequestTerminalHandler
    {
        public List<QueuedRequestFailureContext> Contexts { get; } = [];

        public ValueTask HandleAsync(QueuedRequestFailureContext context, CancellationToken ct = default)
        {
            Contexts.Add(context);
            return ValueTask.CompletedTask;
        }
    }

    internal sealed class QueueClient(IQueueReservedItem[] items) : IQueueClient
    {
        int _reads;
        public int? WaitSeconds { get; private set; }
        public int BatchSize { get; private set; }
        public int Enqueues { get; private set; }
        public TimeSpan? EnqueueDelay { get; private set; }
        public bool Subscribed { get; private set; }
        public bool SubscribedBeforeReserve { get; private set; }
        public TaskCompletionSource Idle { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<ulong> EnqueueAsync(
            string route,
            ReadOnlyMemory<byte> body,
            TimeSpan? delay = null,
            CancellationToken ct = default
        )
        {
            Enqueues++;
            EnqueueDelay = delay;
            return Task.FromResult(0UL);
        }

        public Task<ulong> EnqueueAsync(
            string route,
            ReadOnlyMemory<byte> body,
            QueueEnqueueOptions options,
            CancellationToken ct = default
        )
        {
            ArgumentNullException.ThrowIfNull(options);
            ct.ThrowIfCancellationRequested();
            return options.TimeToLive is not null
                ? Task.FromException<ulong>(
                    new NotSupportedException("This fixture does not implement message lifetime."))
                : EnqueueAsync(route, body, options.Delay, ct);
        }

        public async Task<IQueueReservedItem[]> ReserveAsync(
            string route,
            TimeSpan lease,
            int batchSize = 1,
            TimeSpan? wait = null,
            CancellationToken ct = default
        )
        {
            SubscribedBeforeReserve = Subscribed;
            WaitSeconds = wait is null ? null : (int)wait.Value.TotalSeconds;
            BatchSize = batchSize;

            if (Interlocked.Increment(ref _reads) == 1)
                return items;

            _ = Idle.TrySetResult();

            if (wait == TimeSpan.Zero)
            {
                return [];
            }


            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return [];
        }

        public Task<QueueSubscription> SubscribeAsync(string pattern, CancellationToken ct = default)
        {
            Subscribed = true;
            return Task.FromResult(new QueueSubscription(pattern, Wait(ct), _ => ValueTask.CompletedTask));
        }

        static async IAsyncEnumerable<QueueAvailabilityEvent> Wait(
            [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            yield break;
        }
    }

    // Delivers availability notifications through a bounded buffer that ends with
    // SubscriptionBackpressureException on overflow, as Fitz's own queue subscription does.
    internal sealed class WakingQueueClient(int capacity) : IQueueClient
    {
        readonly Lock _gate = new();
        readonly Queue<IQueueReservedItem> _ready = [];
        Channel<QueueAvailabilityEvent>? _notifications;
        TaskCompletionSource _parked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int _overflows;
        int _subscriptions;

        public int Subscriptions => Volatile.Read(ref _subscriptions);
        public int Overflows => Volatile.Read(ref _overflows);
        public bool SubscribedBeforeEveryReserve { get; private set; } = true;

        // Completes at the next reserve that finds the queue empty.
        public Task Parked
        {
            get
            {
                lock (_gate)
                    return _parked.Task;
            }
        }

        public void Enqueue(IQueueReservedItem item)
        {
            Channel<QueueAvailabilityEvent>? notifications;
            lock (_gate)
            {
                _ready.Enqueue(item);
                notifications = _notifications;
            }

            if (notifications is not null &&
                !notifications.Writer.TryWrite(new QueueAvailabilityEvent(item.Route, 1, 0, 0)))
            {
                _ = Interlocked.Increment(ref _overflows);
                _ = notifications.Writer.TryComplete(
                    new SubscriptionBackpressureException("The local subscription buffer is full"));
            }
        }

        public Task<ulong> EnqueueAsync(
            string route,
            ReadOnlyMemory<byte> body,
            TimeSpan? delay = null,
            CancellationToken ct = default
        ) => throw new NotSupportedException();

        public Task<ulong> EnqueueAsync(
            string route,
            ReadOnlyMemory<byte> body,
            QueueEnqueueOptions options,
            CancellationToken ct = default
        )
        {
            ArgumentNullException.ThrowIfNull(options);
            return Task.FromException<ulong>(
                new NotSupportedException("This fixture accepts already reserved items only."));
        }

        public Task<IQueueReservedItem[]> ReserveAsync(
            string route,
            TimeSpan lease,
            int batchSize = 1,
            TimeSpan? wait = null,
            CancellationToken ct = default
        )
        {
            lock (_gate)
            {
                SubscribedBeforeEveryReserve &= _notifications is not null;

                if (_ready.TryDequeue(out var item))
                    return Task.FromResult<IQueueReservedItem[]>([item]);

                _ = _parked.TrySetResult();
                _parked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                return Task.FromResult<IQueueReservedItem[]>([]);
            }
        }

        public Task<QueueSubscription> SubscribeAsync(string pattern, CancellationToken ct = default)
        {
            // Fitz hands a wake-up to a waiting read on the thread pool; handing it over inline keeps
            // the count of wake-ups buffered at each pass deterministic instead of scheduler-bound.
            var notifications = Channel.CreateBounded<QueueAvailabilityEvent>(
                new BoundedChannelOptions(capacity) { AllowSynchronousContinuations = true });
            lock (_gate)
                _notifications = notifications;
            _ = Interlocked.Increment(ref _subscriptions);
            return Task.FromResult(new QueueSubscription(pattern,
                notifications.Reader.ReadAllAsync(CancellationToken.None),
                _ => ValueTask.CompletedTask));
        }
    }

    internal sealed class Reserved(ReadOnlyMemory<byte> body) : IQueueReservedItem
    {
        public int Completions { get; private set; }
        public int Extensions { get; private set; }
        public TaskCompletionSource Extended { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool FailExtension { get; init; }
        public bool BlockCompletion { get; init; }
        public bool FailCompletion { get; init; }
        public bool SupportsNack { get; init; }
        public bool BlockNack { get; init; }
        public bool CloseOnNack { get; init; }
        public int NackCalls { get; private set; }
        public int Nacks { get; private set; }
        public TimeSpan? NackDelay { get; private set; }
        public TaskCompletionSource NackStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseNack { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        // Mirrors Fitz's QueueReservedItem: once COMPLETE starts, EXTEND fails with ITEM_CLOSED.
        public bool CloseOnCompletion { get; init; }
        bool _closed;

        public TaskCompletionSource CompletionStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource ReleaseCompletion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public string Route => "queue://consumer/scopes/delivery";
        public ReadOnlyMemory<byte> Body => body;

        public async Task NackAsync(TimeSpan visibilityDelay = default, CancellationToken ct = default)
        {
            NackCalls++;

            if (!SupportsNack)
                throw new NotSupportedException("This fixture does not implement native queue NACK.");


            if (_closed)
                throw new QueueException("Queue item is completing or closed", "ITEM_CLOSED");

            ct.ThrowIfCancellationRequested();

            if (CloseOnNack)
                Volatile.Write(ref _closed, true);

            NackDelay = visibilityDelay;
            _ = NackStarted.TrySetResult();

            if (BlockNack)
                await ReleaseNack.Task.WaitAsync(ct);

            Nacks++;
        }

        public Task ExtendAsync(TimeSpan lease, CancellationToken ct = default)
        {
            if (Volatile.Read(ref _closed))
                return Task.FromException(new QueueException("Queue item is completing or closed", "ITEM_CLOSED"));

            Extensions++;
            _ = Extended.TrySetResult();
            return FailExtension
                ? Task.FromException(new IOException("Reservation renewal disconnected"))
                : Task.CompletedTask;
        }

        public async Task CompleteAsync(CancellationToken ct = default)
        {
            if (CloseOnCompletion)
                Volatile.Write(ref _closed, true);

            _ = CompletionStarted.TrySetResult();

            if (BlockCompletion)
                await ReleaseCompletion.Task.WaitAsync(ct);

            if (FailCompletion)
                throw new IOException("The acknowledgment outcome is unknown.");

            Completions++;
        }

        public Task CompleteWithTokenAsync(ulong token, CancellationToken ct = default) => CompleteAsync(ct);

        public int Disposals { get; private set; }

        public ValueTask DisposeAsync()
        {
            Disposals++;
            return ValueTask.CompletedTask;
        }
    }
}
