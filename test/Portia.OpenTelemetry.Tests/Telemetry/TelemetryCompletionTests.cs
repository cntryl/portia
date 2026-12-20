using System.Collections.Concurrent;
using System.Data.Common;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Runtime.CompilerServices;

namespace Cntryl.Portia;

/// <summary>Verifies every timed operation completes with the outcome that actually ended it.</summary>
[Collection(TelemetryTestGroup.Name)]
public sealed class TelemetryCompletionTests
{
    /// <summary>Authorization records both requested and unexpected cancellation exactly once.</summary>
    /// <param name="requested">Whether the authorizer requests caller cancellation before throwing.</param>
    /// <param name="expectedOutcome">The bounded telemetry outcome.</param>
    [Theory]
    [InlineData(false, "fault")]
    [InlineData(true, "canceled")]
    public async Task ShouldCompleteAuthorizationGivenCancellation(bool requested, string expectedOutcome)
    {
        // Arrange
        using var measurements = new OutcomeMeasurements();
        using var cancellation = new CancellationTokenSource();
        var failure = new AuthorizationFailure(cancellation, requested);
        var handler = new RequestRegistration<AuthorizationProbe, AuthorizationProbeHandler>();
        var authorizer = new RequestAuthorizerRegistration<AuthorizationProbe, CancelingAuthorizer>();
        var services = new ServiceCollection()
            .AddSingleton(failure)
            .AddSingleton<AuthorizationProbeHandler>()
            .AddSingleton<CancelingAuthorizer>()
            .BuildServiceProvider();

        // Act
        var bus = new RequestBus(services, new RequestRegistry([handler], [authorizer], [], []));

        // Assert
        _ = await Assert.ThrowsAsync<OperationCanceledException>(() => bus.DispatchAsync(
            new AuthorizationProbe(), bus.CreateContext(RequestActor.System), cancellation.Token).AsTask());

        Assert.Equal(expectedOutcome, measurements.SingleOutcome("portia.authorization.duration"));
    }

    /// <summary>Every guard that runs records its duration with its component name and outcome.</summary>
    /// <param name="fails">Whether the guard fails with a conflict.</param>
    /// <param name="expectedOutcome">The bounded telemetry outcome.</param>
    [Theory]
    [InlineData(false, "success")]
    [InlineData(true, "conflict")]
    public async Task ShouldRecordGuardDurationWithComponentAndOutcomeGivenGuard(bool fails, string expectedOutcome)
    {
        // Arrange
        using var measurements = new OutcomeMeasurements();
        var bus = GuardBus(new GuardBehavior(fails ? GuardAction.Conflict : GuardAction.Pass),
            new RequestGuardRegistration<GuardTelemetryProbe, TelemetryOutcomeGuard>());

        // Act
        _ = await bus.DispatchAsync(new GuardTelemetryProbe(), bus.CreateContext(RequestActor.System), TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(expectedOutcome, measurements.SingleOutcome("portia.guard.duration",
            "portia.component.name", nameof(TelemetryOutcomeGuard)));
    }

    /// <summary>A guard records both requested and unexpected cancellation exactly once.</summary>
    /// <param name="requested">Whether the guard requests caller cancellation before throwing.</param>
    /// <param name="expectedOutcome">The bounded telemetry outcome.</param>
    [Theory]
    [InlineData(false, "fault")]
    [InlineData(true, "canceled")]
    public async Task ShouldCompleteGuardTelemetryGivenCancellation(bool requested, string expectedOutcome)
    {
        // Arrange
        using var measurements = new OutcomeMeasurements();
        using var cancellation = new CancellationTokenSource();

        // Act
        var bus = GuardBus(new GuardBehavior(GuardAction.Cancel, cancellation, requested),
            new RequestGuardRegistration<GuardTelemetryProbe, TelemetryCancelingGuard>());

        // Assert
        _ = await Assert.ThrowsAsync<OperationCanceledException>(() => bus.DispatchAsync(
            new GuardTelemetryProbe(), bus.CreateContext(RequestActor.System), cancellation.Token).AsTask());

        Assert.Equal(expectedOutcome, measurements.SingleOutcome("portia.guard.duration",
            "portia.component.name", nameof(TelemetryCancelingGuard)));
    }

    /// <summary>A guard returning an uninitialized result is recorded as a fault.</summary>
    [Fact]
    public async Task ShouldRecordFaultGuardTelemetryGivenUninitializedResult()
    {
        // Arrange
        using var measurements = new OutcomeMeasurements();

        // Act
        var bus = GuardBus(new GuardBehavior(GuardAction.Uninitialized),
            new RequestGuardRegistration<GuardTelemetryProbe, TelemetryUninitializedGuard>());

        // Assert
        _ = await Assert.ThrowsAsync<InvalidOperationException>(() => bus.DispatchAsync(
            new GuardTelemetryProbe(), bus.CreateContext(RequestActor.System), TestContext.Current.CancellationToken).AsTask());

        Assert.Equal("fault", measurements.SingleOutcome("portia.guard.duration",
            "portia.component.name", nameof(TelemetryUninitializedGuard)));
    }

    /// <summary>Guards after the first failure never run, so they record nothing.</summary>
    [Fact]
    public async Task ShouldNotRecordGuardTelemetryGivenGuardsAfterFirstFailure()
    {
        // Arrange
        using var measurements = new OutcomeMeasurements();
        var bus = GuardBus(new GuardBehavior(GuardAction.Conflict),
            new RequestGuardRegistration<GuardTelemetryProbe, TelemetryOutcomeGuard>(),
            new RequestGuardRegistration<GuardTelemetryProbe, TelemetrySkippedGuard>());

        // Act
        _ = await bus.DispatchAsync(new GuardTelemetryProbe(), bus.CreateContext(RequestActor.System), TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal("conflict", measurements.SingleOutcome("portia.guard.duration",
            "portia.component.name", nameof(TelemetryOutcomeGuard)));
        Assert.Equal(0, measurements.Count("portia.guard.duration", "portia.component.name",
            nameof(TelemetrySkippedGuard)));
    }

    /// <summary>A stream ended by a failed guard reports the guard's error as the request outcome.</summary>
    [Fact]
    public async Task ShouldRecordRequestOutcomeGivenStreamGuardFailure()
    {
        // Arrange
        using var measurements = new OutcomeMeasurements();
        var services = new ServiceCollection()
            .AddSingleton(new GuardBehavior(GuardAction.Conflict))
            .AddSingleton<GuardTelemetryStreamHandler>()
            .AddSingleton<TelemetryStreamGuard>()
            .BuildServiceProvider();

        // Act
        var bus = new RequestBus(services, new RequestRegistry(
            [new StreamRequestRegistration<GuardTelemetryStream, GuardTelemetryStreamHandler, int>()], [], [],
            [new RequestGuardRegistration<GuardTelemetryStream, TelemetryStreamGuard>()], []));

        // Assert
        _ = await Assert.ThrowsAsync<RequestGuardException>(async () =>
        {
            await foreach (var _ in bus.DispatchStreamAsync(new GuardTelemetryStream(),
                               bus.CreateContext(RequestActor.System), TestContext.Current.CancellationToken))
            {
            }
        });

        Assert.Equal("conflict", measurements.SingleOutcome("portia.request.duration",
            "portia.request.name", nameof(GuardTelemetryStream)));
        Assert.Equal("conflict", measurements.SingleOutcome("portia.guard.duration",
            "portia.component.name", nameof(TelemetryStreamGuard)));
    }

    /// <summary>A commit-time concurrency exception is a settled conflict while still propagating.</summary>
    [Fact]
    public async Task ShouldRecordRequestConflictGivenCommitConcurrency()
    {
        // Arrange
        using var measurements = new OutcomeMeasurements();
        var handler = new ConcurrencyTelemetryHandler();
        var services = new ServiceCollection()
            .AddSingleton(handler)
            .BuildServiceProvider();

        // Act
        var bus = new RequestBus(services, new RequestRegistry(
            [new RequestRegistration<ConcurrencyTelemetryProbe, ConcurrencyTelemetryHandler>()], [], [], []));

        // Assert
        var error = await Assert.ThrowsAsync<EventStreamConcurrencyException>(() => bus.DispatchAsync(
            new ConcurrencyTelemetryProbe(), bus.CreateContext(RequestActor.System), TestContext.Current.CancellationToken).AsTask());

        Assert.Contains("sensitive", error.Message, StringComparison.Ordinal);
        Assert.Equal(1, handler.Attempts);
        Assert.Equal("conflict", measurements.SingleOutcome("portia.request.duration",
            "portia.request.name", nameof(ConcurrencyTelemetryProbe)));
    }

    /// <summary>A stream commit race remains a non-disclosing conflict during move or disposal.</summary>
    /// <param name="onDispose">Whether the stream reports the conflict while being disposed.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldRecordRequestConflictGivenStreamCommitConcurrency(bool onDispose)
    {
        // Arrange
        using var measurements = new OutcomeMeasurements();
        using var listener = ListenToActivities(out var stopped);
        var services = new ServiceCollection()
            .AddSingleton(new StreamConcurrencyBehavior(onDispose))
            .AddSingleton<ConcurrencyTelemetryStreamHandler>()
            .BuildServiceProvider();
        var bus = new RequestBus(services, new RequestRegistry(
            [new StreamRequestRegistration<ConcurrencyTelemetryStream, ConcurrencyTelemetryStreamHandler, int>()],
            [], [], [], []));

        // Act
        var observed = 0;

        // Assert
        var error = await Assert.ThrowsAsync<EventStreamConcurrencyException>(async () =>
        {
            await foreach (var _ in bus.DispatchStreamAsync(new ConcurrencyTelemetryStream(),
                               bus.CreateContext(RequestActor.System), TestContext.Current.CancellationToken))
            {
                observed++;

                if (onDispose)
                    break;
            }
        });

        Assert.Contains("sensitive", error.Message, StringComparison.Ordinal);
        Assert.Equal(onDispose ? 1 : 0, observed);
        Assert.Equal("conflict", measurements.SingleOutcome("portia.request.duration",
            "portia.request.name", nameof(ConcurrencyTelemetryStream)));
        var execute = Assert.Single(stopped, activity =>
            activity.OperationName == PortiaTelemetry.ExecuteActivityName &&
            Equals(activity.GetTagItem("portia.request.name"), nameof(ConcurrencyTelemetryStream)));
        Assert.Equal("conflict", execute.GetTagItem("portia.outcome"));
        Assert.DoesNotContain(execute.Events, activityEvent => activityEvent.Name == "exception");
    }

    /// <summary>
    ///     A consumer that stops enumerating early cancels the rest of the stream rather than faulting it;
    ///     only a failure actually observed while the stream is disposed is a fault.
    /// </summary>
    /// <param name="disposeFails">Whether the handler's stream fails while being disposed.</param>
    /// <param name="expectedOutcome">The bounded telemetry outcome.</param>
    [Theory]
    [InlineData(false, "canceled")]
    [InlineData(true, "fault")]
    public async Task ShouldRecordCanceledGivenStreamStoppedEarlyByConsumer(bool disposeFails, string expectedOutcome)
    {
        // Arrange
        using var measurements = new OutcomeMeasurements();
        using var listener = ListenToActivities(out var stopped);
        var services = new ServiceCollection()
            .AddSingleton(new EarlyStopBehavior(disposeFails))
            .AddSingleton<EarlyStopTelemetryStreamHandler>()
            .BuildServiceProvider();

        // Act
        var bus = new RequestBus(services, new RequestRegistry(
            [new StreamRequestRegistration<EarlyStopTelemetryStream, EarlyStopTelemetryStreamHandler, int>()],
            [], [], [], []));

        // Assert
        if (disposeFails)
            _ = await Assert.ThrowsAsync<InvalidOperationException>(TakeFirstAsync);
        else
            await TakeFirstAsync();

        Assert.Equal(expectedOutcome, measurements.SingleOutcome("portia.request.duration",
            "portia.request.name", nameof(EarlyStopTelemetryStream)));
        var execute = Assert.Single(stopped, activity =>
            activity.OperationName == PortiaTelemetry.ExecuteActivityName &&
            Equals(activity.GetTagItem("portia.request.name"), nameof(EarlyStopTelemetryStream)));
        Assert.Equal(expectedOutcome, execute.GetTagItem("portia.outcome"));
        Assert.Equal(disposeFails ? ActivityStatusCode.Error : ActivityStatusCode.Unset, execute.Status);

        async Task TakeFirstAsync()
        {
            await foreach (var _ in bus.DispatchStreamAsync(new EarlyStopTelemetryStream(),
                               bus.CreateContext(RequestActor.System)))
            {
                break;
            }
        }
    }

    /// <summary>Cancellation state cannot turn an unrelated fault into cancellation.</summary>
    /// <param name="shape">The dispatch lifecycle stage.</param>
    /// <param name="cancel">Whether the fault also cancels the caller token.</param>
    /// <param name="cancellationException">Whether the failure is a cancellation exception.</param>
    [Theory]
    [InlineData("command", true, false)]
    [InlineData("query", true, false)]
    [InlineData("stream", true, false)]
    [InlineData("enumerator", true, false)]
    [InlineData("enumerator", true, true)]
    [InlineData("dispose", true, false)]
    [InlineData("preflight", true, false)]
    [InlineData("preflight", false, false)]
    [InlineData("preflight", true, true)]
    [InlineData("preflight", false, true)]
    [InlineData("command", true, true)]
    [InlineData("query", false, true)]
    [InlineData("stream", true, true)]
    [InlineData("dispose", true, true)]
    public async Task ShouldClassifyActualDispatchFailureGivenDispatchFailure(
        string shape,
        bool cancel,
        bool cancellationException
    )
    {
        // Arrange
        using var measurements = new OutcomeMeasurements();
        using var listener = ListenToActivities(out var stopped);
        using var cancellation = new CancellationTokenSource();
        var failure = new DispatchFailure(cancellation, cancel, cancellationException, shape);
        using var services = new ServiceCollection().AddSingleton(failure)
            .AddSingleton<FailureCommandHandler>().AddSingleton<FailureQueryHandler>()
            .AddSingleton<FailureStreamHandler>().AddSingleton<FailureStreamAuthorizer>().BuildServiceProvider();
        var bus = new RequestBus(services, new RequestRegistry(
            [
                new RequestRegistration<FailureCommand, FailureCommandHandler>(),
                new RequestRegistration<FailureQuery, FailureQueryHandler, int>(),
                new StreamRequestRegistration<FailureStream, FailureStreamHandler, int>()
            ],
            shape == "preflight" ? [new RequestAuthorizerRegistration<FailureStream, FailureStreamAuthorizer>()] : [],
            [], [], []));

        // Act
        var exception = await Record.ExceptionAsync(async () =>
        {
            var context = bus.CreateContext(RequestActor.System);

            if (shape == "command")
            {
                _ = await bus.DispatchAsync(new FailureCommand(), context, cancellation.Token);
            }
            else if (shape == "query")
            {
                _ = await bus.DispatchAsync(new FailureQuery(), context, cancellation.Token);
            }
            else
            {
                await foreach (var _ in bus.DispatchStreamAsync(new FailureStream(), context, cancellation.Token))
                {
                    if (shape == "dispose")
                        break;
                }
            }
        });

        // Assert
        Assert.Same(failure.Exception, exception);
        var expected = cancel && cancellationException ? "canceled" : "fault";
        Assert.Equal(expected, measurements.SingleOutcome("portia.request.duration"));
        Assert.Equal(2, measurements.Counts("portia.request.active", "portia.transport.name", "local"));
        Assert.Equal(0, measurements.Sum("portia.request.active", "portia.transport.name", "local"));
        var activity = Assert.Single(stopped, item => item.OperationName == PortiaTelemetry.ExecuteActivityName);
        Assert.Equal(expected, activity.GetTagItem("portia.outcome"));
        Assert.Equal(expected == "fault" ? ActivityStatusCode.Error : ActivityStatusCode.Unset, activity.Status);
        var events = activity.Events.Where(item => item.Name == "exception").ToArray();
        Assert.Equal(expected == "fault" ? 1 : 0, events.Length);

        if (expected == "fault")
        {
            Assert.Equal(failure.Exception.GetType().FullName,
                Assert.Single(events[0].Tags, item => item.Key == "exception.type").Value);
        }
    }

    /// <summary>A mapped database fault retains its exception event and completes the request as unavailable.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldRecordUnavailableWithProviderExceptionGivenTransientDatabaseFault(bool returnsValue)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        using var measurements = new OutcomeMeasurements();
        using var listener = ListenToActivities(out var stopped);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var exception = new TransientDatabaseFault();
        using var services = new ServiceCollection()
            .AddSingleton(new DispatchFailure(cancellation, false, false, "unary", exception))
            .AddSingleton<FailureCommandHandler>()
            .AddSingleton<FailureQueryHandler>()
            .BuildServiceProvider();
        var bus = new RequestBus(services, new RequestRegistry(
            [
                new RequestRegistration<FailureCommand, FailureCommandHandler>(),
                new RequestRegistration<FailureQuery, FailureQueryHandler, int>()
            ], [], [], []));
        var context = bus.CreateContext(RequestActor.System);

        // Act
        var error = returnsValue
            ? (await bus.DispatchAsync(new FailureQuery(), context, ct)).Error
            : (await bus.DispatchAsync(new FailureCommand(), context, ct)).Error;

        // Assert
        Assert.Equal(RequestErrorKind.Unavailable, error?.Kind);
        Assert.True(error?.IsTransient);
        Assert.Equal("unavailable", measurements.SingleOutcome("portia.request.duration"));
        var activity = Assert.Single(stopped, item => item.OperationName == PortiaTelemetry.ExecuteActivityName);
        Assert.Equal("unavailable", activity.GetTagItem("portia.outcome"));
        Assert.Equal(ActivityStatusCode.Error, activity.Status);
        var recorded = Assert.Single(activity.Events, item => item.Name == "exception");
        Assert.Contains(recorded.Tags, tag => tag.Key == "exception.message" && Equals(tag.Value, exception.Message));
    }

    sealed class TransientDatabaseFault() : DbException("Private provider detail")
    {
        public override bool IsTransient => true;
    }

    internal sealed record FailureCommand : IRequest;

    internal sealed record FailureQuery : IRequest<int>;

    internal sealed record FailureStream : IStreamRequest<int>;

    internal sealed class DispatchFailure(
        CancellationTokenSource source,
        bool cancel,
        bool cancellationException,
        string shape,
        Exception? exception = null)
    {
        public string Shape { get; } = shape;

        public Exception Exception { get; } = exception ?? (cancellationException
            ? new OperationCanceledException("unrelated or requested cancellation")
            : new IOException("sensitive fault detail"));

        public Exception Fail()
        {
            if (cancel)
                source.Cancel();

            return Exception;
        }
    }

    internal sealed class FailureCommandHandler(DispatchFailure failure) : IRequestHandler<FailureCommand>
    {
        public ValueTask<Result> HandleAsync(IRequestContext<FailureCommand> context, CancellationToken ct) =>
            ValueTask.FromException<Result>(failure.Fail());
    }

    internal sealed class FailureQueryHandler(DispatchFailure failure) : IRequestHandler<FailureQuery, int>
    {
        public ValueTask<Result<int>> HandleAsync(IRequestContext<FailureQuery> context, CancellationToken ct) =>
            ValueTask.FromException<Result<int>>(failure.Fail());
    }

    internal sealed class FailureStreamAuthorizer(DispatchFailure failure) : IRequestAuthorizer<FailureStream>
    {
        public ValueTask<Result> AuthorizeAsync(IRequestContext<FailureStream> context, CancellationToken ct) =>
            ValueTask.FromException<Result>(failure.Fail());
    }

    internal sealed class FailureStreamHandler(DispatchFailure failure) : IStreamRequestHandler<FailureStream, int>
    {
        public IAsyncEnumerable<int> HandleAsync(IRequestContext<FailureStream> context, CancellationToken ct) =>
            new FailureEnumerator(failure);
    }

    sealed class FailureEnumerator(DispatchFailure failure) : IAsyncEnumerable<int>, IAsyncEnumerator<int>
    {
        public int Current => 1;

        public IAsyncEnumerator<int> GetAsyncEnumerator(CancellationToken cancellationToken = default) =>
            failure.Shape == "enumerator" ? throw failure.Fail() : this;

        public ValueTask<bool> MoveNextAsync() => failure.Shape == "dispose"
            ? ValueTask.FromResult(true)
            : ValueTask.FromException<bool>(failure.Fail());

        public ValueTask DisposeAsync() => failure.Shape == "dispose"
            ? ValueTask.FromException(failure.Fail())
            : ValueTask.CompletedTask;
    }

    static RequestBus GuardBus(GuardBehavior behavior, params RequestGuardRegistration[] guards)
    {
        var services = new ServiceCollection()
            .AddSingleton(behavior)
            .AddSingleton<GuardTelemetryProbeHandler>()
            .AddSingleton<TelemetryOutcomeGuard>()
            .AddSingleton<TelemetryCancelingGuard>()
            .AddSingleton<TelemetryUninitializedGuard>()
            .AddSingleton<TelemetrySkippedGuard>()
            .BuildServiceProvider();
        return new RequestBus(services, new RequestRegistry(
            [new RequestRegistration<GuardTelemetryProbe, GuardTelemetryProbeHandler>()], [], [], guards, []));
    }

    /// <summary>An event reader's unrelated cancellation exception is an aggregate fault.</summary>
    [Fact]
    public async Task ShouldReportFaultGivenUnrequestedAggregateCancellation()
    {
        // Arrange
        using var measurements = new OutcomeMeasurements();

        // Act
        var repository = new AggregateRepository(new CancelingEventStore());

        // Assert
        _ = await Assert.ThrowsAsync<OperationCanceledException>(() =>
            repository.HydrateAsync(new TestAggregate(Uuid.CreateVersion4()), TestContext.Current.CancellationToken).AsTask());

        Assert.Equal("fault", measurements.SingleOutcome("portia.aggregate.operation.duration"));
    }

    /// <summary>A projector's unrelated cancellation exception is a processor fault.</summary>
    [Fact]
    public async Task ShouldReportFaultGivenUnrequestedProjectorCancellation()
    {
        // Arrange
        using var measurements = new OutcomeMeasurements();
        var source = await SourceWithOneEventAsync();

        // Act
        var runner = new ProjectorRunner(source);

        // Assert
        var failure = await Assert.ThrowsAsync<ProcessorFailureException>(() => runner.RunAsync(
            Host(new CancelingProjector(), "canceling-projector"), ProjectionCheckpoint.Start, ct: TestContext.Current.CancellationToken).AsTask());
        Assert.IsType<OperationCanceledException>(failure.InnerException);

        Assert.Equal("fault", measurements.SingleOutcome("portia.processor.batch.duration", "projector"));
    }

    /// <summary>A reactor's unrelated cancellation exception is a processor fault.</summary>
    [Fact]
    public async Task ShouldReportFaultGivenUnrequestedReactorCancellation()
    {
        // Arrange
        using var measurements = new OutcomeMeasurements();
        var source = await SourceWithOneEventAsync();

        // Act
        var runner = new ReactorRunner(source);

        // Assert
        var failure = await Assert.ThrowsAsync<ProcessorFailureException>(() => runner.RunAsync(
            Host(new CancelingReactor(), "canceling-reactor"), ProjectionCheckpoint.Start, ct: TestContext.Current.CancellationToken).AsTask());
        Assert.IsType<OperationCanceledException>(failure.InnerException);

        Assert.Equal("fault", measurements.SingleOutcome("portia.processor.batch.duration", "reactor"));
    }

    /// <summary>
    ///     Only a committed processor batch records lag and processed events, so a retried batch counts
    ///     its events once rather than once per attempt.
    /// </summary>
    /// <param name="runner">The processor-runner kind.</param>
    [Theory]
    [InlineData("projector")]
    [InlineData("reactor")]
    public async Task ShouldRecordLagAndEventCountOnlyGivenCommittedBatch(string runner)
    {
        // Arrange
        using var measurements = new OutcomeMeasurements();
        var source = await SourceWithOneEventAsync();
        var component = $"telemetry.flaky-{runner}";
        var projector = Host(new FlakyProjector(), component);
        var reactor = Host(new FlakyReactor(), component);

        // Act
        Func<Task> pass = runner == "projector"
            ? () => new ProjectorRunner(source).RunAsync(projector, ProjectionCheckpoint.Start).AsTask()
            : () => new ReactorRunner(source).RunAsync(reactor, ProjectionCheckpoint.Start).AsTask();

        // Assert
        var failure = await Assert.ThrowsAsync<ProcessorFailureException>(pass);
        Assert.IsType<InvalidOperationException>(failure.InnerException);

        Assert.Equal(0, measurements.Count("portia.processor.lag", "portia.component.name", component));
        Assert.Equal(0, measurements.Sum("portia.processor.event.count", "portia.component.name", component));

        await pass();

        Assert.Equal(1, measurements.Count("portia.processor.lag", "portia.component.name", component));
        Assert.Equal(1, measurements.Sum("portia.processor.event.count", "portia.component.name", component));
    }

    /// <summary>Fitz append telemetry preserves a confirmed commit when subsequent cleanup fails.</summary>
    /// <param name="failureStage">The append lifecycle stage that fails.</param>
    /// <param name="cancelBeforeFailure">Whether the caller token is canceled immediately before an I/O failure.</param>
    [Theory]
    [InlineData("begin", false)]
    [InlineData("append", true)]
    [InlineData("dispose", false)]
    public async Task ShouldCompleteFitzAppendTelemetryGivenFailure(string failureStage, bool cancelBeforeFailure)
    {
        // Arrange
        using var measurements = new OutcomeMeasurements();
        using var cancellation = new CancellationTokenSource();
        var streams = new FailingAppendStreams(failureStage, cancellation, cancelBeforeFailure);
        var serializer = TestJson.DomainSerializer(
            new DomainEventTypeCatalog().Register<ValueChanged>(1, "test.value.changed"));
        var store = new FitzEventStore(streams, serializer);
        var id = Uuid.CreateVersion4();
        var ev = new ValueChanged(1);
        ev.AttachMetadata(new DomainEventMetadata(Uuid.CreateVersion4(), id, 1, DateTimeOffset.UtcNow));

        // Act
        Task Append() => store.AppendAsync(
            new EventStreamAddress("test", "telemetry", id.ToString()), 0, [ev], cancellation.Token).AsTask();

        // Assert
        if (failureStage == "dispose")
            await Append();
        else
            _ = await Assert.ThrowsAsync<IOException>(Append);

        Assert.Equal(failureStage == "dispose" ? "success" : "fault",
            measurements.SingleOutcome("portia.event_store.operation.duration"));
    }

    static async ValueTask<InMemoryEventStore> SourceWithOneEventAsync()
    {
        var source = new InMemoryEventStore();
        var id = Uuid.CreateVersion4();
        var ev = new ValueChanged(1);
        ev.AttachMetadata(new DomainEventMetadata(Uuid.CreateVersion4(), id, 1, DateTimeOffset.UtcNow));
        await source.AppendAsync(new EventStreamAddress("test", "telemetry", id.ToString()), 0, [ev]);
        return source;
    }

    internal sealed record AuthorizationProbe : IRequest;

    internal sealed class AuthorizationProbeHandler : IRequestHandler<AuthorizationProbe>
    {
        public ValueTask<Result> HandleAsync(IRequestContext<AuthorizationProbe> context, CancellationToken ct) =>
            ValueTask.FromResult(Result.Success);
    }

    internal sealed record AuthorizationFailure(CancellationTokenSource Source, bool Requested);

    internal sealed record GuardTelemetryProbe : IRequest;

    internal sealed record ConcurrencyTelemetryProbe : IRequest;

    internal sealed class ConcurrencyTelemetryHandler : IRequestHandler<ConcurrencyTelemetryProbe>
    {
        public int Attempts { get; private set; }

        public ValueTask<Result> HandleAsync(
            IRequestContext<ConcurrencyTelemetryProbe> context,
            CancellationToken ct
        )
        {
            Attempts++;
            throw new EventStreamConcurrencyException("sensitive stream address");
        }
    }

    internal sealed record ConcurrencyTelemetryStream : IStreamRequest<int>;

    internal sealed record StreamConcurrencyBehavior(bool OnDispose);

    internal sealed class ConcurrencyTelemetryStreamHandler(StreamConcurrencyBehavior behavior)
        : IStreamRequestHandler<ConcurrencyTelemetryStream, int>
    {
        public IAsyncEnumerable<int> HandleAsync(
            IRequestContext<ConcurrencyTelemetryStream> context,
            CancellationToken ct
        ) => new ConcurrencyTelemetryStreamEnumerable(behavior.OnDispose);
    }

    sealed class ConcurrencyTelemetryStreamEnumerable(bool onDispose)
        : IAsyncEnumerable<int>, IAsyncEnumerator<int>
    {
        bool _moved;

        public int Current => 1;

        public IAsyncEnumerator<int> GetAsyncEnumerator(CancellationToken ct = default) => this;

        public ValueTask<bool> MoveNextAsync()
        {
            if (!onDispose)
                return ValueTask.FromException<bool>(Conflict());


            if (_moved)
                return ValueTask.FromResult(false);

            _moved = true;
            return ValueTask.FromResult(true);
        }

        public ValueTask DisposeAsync() => onDispose
            ? ValueTask.FromException(Conflict())
            : ValueTask.CompletedTask;

        static EventStreamConcurrencyException Conflict() =>
            new("sensitive Fitz stream address");
    }

    internal sealed class GuardTelemetryProbeHandler : IRequestHandler<GuardTelemetryProbe>
    {
        public ValueTask<Result> HandleAsync(IRequestContext<GuardTelemetryProbe> context, CancellationToken ct) =>
            ValueTask.FromResult(Result.Success);
    }

    internal enum GuardAction
    {
        Pass,
        Conflict,
        Cancel,
        Uninitialized
    }

    internal sealed record GuardBehavior(
        GuardAction Action,
        CancellationTokenSource? Source = null,
        bool Requested = false)
    {
        public ValueTask<Result> RunAsync(CancellationToken ct)
        {
            switch (Action)
            {
                case GuardAction.Conflict:
                    return ValueTask.FromResult(Result.Failure(new RequestError(RequestErrorKind.Conflict, "taken")));
                case GuardAction.Cancel:
                    if (Requested)
                        Source!.Cancel();
                    return ValueTask.FromException<Result>(new OperationCanceledException(ct));
                case GuardAction.Uninitialized:
                    return ValueTask.FromResult(default(Result));
                default:
                    return ValueTask.FromResult(Result.Success);
            }
        }
    }

    internal sealed class TelemetryOutcomeGuard(GuardBehavior behavior) : IRequestGuard<GuardTelemetryProbe>
    {
        public ValueTask<Result> GuardAsync(IRequestContext<GuardTelemetryProbe> context, CancellationToken ct) =>
            behavior.RunAsync(ct);
    }

    internal sealed class TelemetryCancelingGuard(GuardBehavior behavior) : IRequestGuard<GuardTelemetryProbe>
    {
        public ValueTask<Result> GuardAsync(IRequestContext<GuardTelemetryProbe> context, CancellationToken ct) =>
            behavior.RunAsync(ct);
    }

    internal sealed class TelemetryUninitializedGuard(GuardBehavior behavior) : IRequestGuard<GuardTelemetryProbe>
    {
        public ValueTask<Result> GuardAsync(IRequestContext<GuardTelemetryProbe> context, CancellationToken ct) =>
            behavior.RunAsync(ct);
    }

    internal sealed record GuardTelemetryStream : IStreamRequest<int>;

    internal sealed class GuardTelemetryStreamHandler : IStreamRequestHandler<GuardTelemetryStream, int>
    {
        public async IAsyncEnumerable<int> HandleAsync(
            IRequestContext<GuardTelemetryStream> context,
            [EnumeratorCancellation] CancellationToken ct
        )
        {
            yield return 1;
            await Task.CompletedTask;
        }
    }

    internal sealed class TelemetryStreamGuard(GuardBehavior behavior) : IRequestGuard<GuardTelemetryStream>
    {
        public ValueTask<Result> GuardAsync(IRequestContext<GuardTelemetryStream> context, CancellationToken ct) =>
            behavior.RunAsync(ct);
    }

    internal sealed class TelemetrySkippedGuard : IRequestGuard<GuardTelemetryProbe>
    {
        public ValueTask<Result> GuardAsync(IRequestContext<GuardTelemetryProbe> context, CancellationToken ct) =>
            ValueTask.FromResult(Result.Success);
    }

    internal sealed class CancelingAuthorizer(AuthorizationFailure failure) : IRequestAuthorizer<AuthorizationProbe>
    {
        public ValueTask<Result> AuthorizeAsync(IRequestContext<AuthorizationProbe> context, CancellationToken ct)
        {
            if (failure.Requested)
            {
                failure.Source.Cancel();
            }

            return ValueTask.FromException<Result>(new OperationCanceledException(ct));
        }
    }

    sealed class CancelingEventStore : IEventStore
    {
        public IAsyncEnumerable<DomainEventRecord> ReadAsync(
            EventStreamAddress stream,
            ulong fromOffset = 0,
            CancellationToken ct = default
        ) => new CancelingRecords();

        public IAsyncEnumerable<DomainEventRecord> ReadAsync(
            EventStreamPattern pattern,
            EventCursor cursor,
            CancellationToken ct = default
        ) => new CancelingRecords();

        public ValueTask AppendAsync(
            EventStreamAddress stream,
            ulong expectedStreamPosition,
            IReadOnlyList<DomainEvent> events,
            CancellationToken ct = default
        ) =>
            ValueTask.FromException(new OperationCanceledException());
    }

    sealed class CancelingRecords : IAsyncEnumerable<DomainEventRecord>, IAsyncEnumerator<DomainEventRecord>
    {
        public IAsyncEnumerator<DomainEventRecord> GetAsyncEnumerator(CancellationToken cancellationToken = default) =>
            this;

        public DomainEventRecord Current => throw new InvalidOperationException();

        public ValueTask<bool> MoveNextAsync() => ValueTask.FromException<bool>(new OperationCanceledException());

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    static readonly EventStreamPattern TelemetrySource = EventStreamPattern.ForPattern("test", "telemetry");

    static Projector Host(IProjector handler, string name) => handler switch
    {
        CancelingProjector canceling => TestProcessors.Projector(canceling, new RecordingProjectionTarget(),
            TelemetrySource, name),
        FlakyProjector flaky => TestProcessors.Projector(flaky, new RecordingProjectionTarget(), TelemetrySource,
            name),
        _ => throw new ArgumentOutOfRangeException(nameof(handler))
    };

    static Reactor Host(IReactor handler, string name) => handler switch
    {
        CancelingReactor canceling => TestProcessors.Reactor(canceling, new InMemoryProjectionCheckpointStore(),
            TelemetrySource, name),
        FlakyReactor flaky => TestProcessors.Reactor(flaky, new InMemoryProjectionCheckpointStore(), TelemetrySource,
            name),
        _ => throw new ArgumentOutOfRangeException(nameof(handler))
    };

    internal sealed class CancelingProjector : IProjectorHandler<ValueChanged>
    {
        public ValueTask<Result> HandleAsync(IProjectorContext<ValueChanged> context, CancellationToken ct) =>
            ValueTask.FromException<Result>(new OperationCanceledException());
    }

    internal sealed class CancelingReactor : IReactorHandler<ValueChanged>
    {
        public ValueTask<Result> HandleAsync(IReactorContext<ValueChanged> context, CancellationToken ct) =>
            ValueTask.FromException<Result>(new OperationCanceledException());
    }

    // Fails its first batch and succeeds on every retry, like a transient fault on a poison-free batch.
    internal sealed class FlakyProjector : IProjectorHandler<ValueChanged>
    {
        int _attempts;

        public ValueTask<Result> HandleAsync(IProjectorContext<ValueChanged> context, CancellationToken ct) =>
            ++_attempts == 1
                ? ValueTask.FromException<Result>(new InvalidOperationException("transient"))
                : ValueTask.FromResult(Result.Success);
    }

    internal sealed class FlakyReactor : IReactorHandler<ValueChanged>
    {
        int _attempts;

        public ValueTask<Result> HandleAsync(IReactorContext<ValueChanged> context, CancellationToken ct) =>
            ++_attempts == 1
                ? ValueTask.FromException<Result>(new InvalidOperationException("transient"))
                : ValueTask.FromResult(Result.Success);
    }

    internal sealed record EarlyStopTelemetryStream : IStreamRequest<int>;

    internal sealed record EarlyStopBehavior(bool DisposeFails);

    internal sealed class EarlyStopTelemetryStreamHandler(EarlyStopBehavior behavior)
        : IStreamRequestHandler<EarlyStopTelemetryStream, int>
    {
        public IAsyncEnumerable<int> HandleAsync(
            IRequestContext<EarlyStopTelemetryStream> context,
            CancellationToken ct
        ) => new EndlessTelemetryStream(behavior.DisposeFails);
    }

    // Never ends on its own, so only the consumer can stop it.
    sealed class EndlessTelemetryStream(bool disposeFails) : IAsyncEnumerable<int>, IAsyncEnumerator<int>
    {
        public int Current { get; private set; }

        public IAsyncEnumerator<int> GetAsyncEnumerator(CancellationToken ct = default) => this;

        public ValueTask<bool> MoveNextAsync()
        {
            Current++;
            return ValueTask.FromResult(true);
        }

        public ValueTask DisposeAsync() => disposeFails
            ? ValueTask.FromException(new InvalidOperationException("dispose failed"))
            : ValueTask.CompletedTask;
    }

    sealed class FailingAppendStreams(
        string failureStage,
        CancellationTokenSource cancellation,
        bool cancelBeforeFailure) : IStreamClient
    {
        public Task<IStreamSession> BeginAsync(
            string route,
            ReadOnlyMemory<byte>? ingestMetadata = null,
            CancellationToken ct = default
        ) => failureStage == "begin"
            ? Task.FromException<IStreamSession>(new IOException("begin failed"))
            : Task.FromResult<IStreamSession>(new FailingAppendSession(failureStage, cancellation,
                cancelBeforeFailure));

        public IAsyncEnumerable<StreamReadBatch> ReadAsync(
            string route,
            ulong startOffset,
            StreamReadMode mode,
            StreamReadOptions? options = null,
            CancellationToken ct = default
        ) => throw new NotSupportedException();

        public Task<StreamRecord?> PeekAsync(string route, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<StreamMetadata> MetadataAsync(string route, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<StreamSubscription> SubscribeAsync(string pattern, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    sealed class FailingAppendSession(
        string failureStage,
        CancellationTokenSource cancellation,
        bool cancelBeforeFailure) : IStreamSession
    {
        public Task<ulong?> AppendAsync(
            ulong expectedOffset,
            ReadOnlyMemory<byte> body,
            ReadOnlyMemory<byte>? metadata = null,
            string? discriminator = null,
            CancellationToken ct = default
        )
        {
            if (failureStage != "append")
            {
                return Task.FromResult<ulong?>(expectedOffset);
            }

            if (cancelBeforeFailure)
            {
                cancellation.Cancel();
            }

            return Task.FromException<ulong?>(new IOException("append failed"));
        }

        public Task CommitAsync(StreamCommitMode mode, CancellationToken ct = default) => Task.CompletedTask;

        public Task RollbackAsync(CancellationToken ct = default) => Task.CompletedTask;

        public ValueTask DisposeAsync() => failureStage == "dispose"
            ? ValueTask.FromException(new IOException("dispose failed"))
            : ValueTask.CompletedTask;
    }

    sealed class OutcomeMeasurements : IDisposable
    {
        readonly MeterListener _listener;
        readonly List<(string Name, long Value, KeyValuePair<string, object?>[] Tags)> _counts = [];
        readonly List<(string Name, KeyValuePair<string, object?>[] Tags)> _measurements = [];

        public OutcomeMeasurements()
        {
            _listener = new MeterListener
            {
                InstrumentPublished = (instrument, listener) =>
                {
                    if (instrument.Meter.Name == PortiaTelemetry.SourceName)
                    {
                        listener.EnableMeasurementEvents(instrument);
                    }
                }
            };
            _listener.SetMeasurementEventCallback<double>((instrument, _, tags, _) =>
                _measurements.Add((instrument.Name, tags.ToArray())));
            _listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
                _counts.Add((instrument.Name, value, tags.ToArray())));
            _listener.Start();
        }

        public void Dispose() => _listener.Dispose();

        public string SingleOutcome(string name, string tagKey, string tagValue)
        {
            var measurement = Assert.Single(_measurements, item => item.Name == name &&
                                                                   item.Tags.Any(tag => tag.Key == tagKey &&
                                                                       Equals(tag.Value, tagValue)));
            return Assert.IsType<string>(Assert.Single(measurement.Tags,
                tag => tag.Key == "portia.outcome").Value);
        }

        public int Count(string name, string tagKey, string tagValue) => _measurements.Count(item =>
            item.Name == name && item.Tags.Any(tag => tag.Key == tagKey && Equals(tag.Value, tagValue)));

        public int Counts(string name, string tagKey, string tagValue) => _counts.Count(item =>
            item.Name == name && item.Tags.Any(tag => tag.Key == tagKey && Equals(tag.Value, tagValue)));

        public long Sum(string name, string tagKey, string tagValue) => _counts.Where(item =>
                item.Name == name && item.Tags.Any(tag => tag.Key == tagKey && Equals(tag.Value, tagValue)))
            .Sum(item => item.Value);

        public string SingleOutcome(string name, string? runner = null)
        {
            var measurement = Assert.Single(_measurements, item => item.Name == name &&
                                                                   (runner is null || item.Tags.Any(tag =>
                                                                       tag.Key == "portia.runner.name" &&
                                                                       Equals(tag.Value, runner))));
            return Assert.IsType<string>(Assert.Single(measurement.Tags,
                tag => tag.Key == "portia.outcome").Value);
        }
    }

    static ActivityListener ListenToActivities(out ConcurrentQueue<Activity> stopped)
    {
        var activities = new ConcurrentQueue<Activity>();
        stopped = activities;
        var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == PortiaTelemetry.SourceName,
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = activities.Enqueue
        };
        ActivitySource.AddActivityListener(listener);
        return listener;
    }
}
