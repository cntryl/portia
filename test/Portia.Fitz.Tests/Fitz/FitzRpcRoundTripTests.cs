using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Runtime.CompilerServices;
using System.Security.Claims;

namespace Cntryl.Portia;

/// <summary>
///     Proves the RPC path actually round-trips end to end: <see cref="FitzRemoteRequestSender" />
///     sending a request all the way through <see cref="FitzRpcRequestServer" />, the same
///     <see cref="IRequestBus" /> dispatch every other transport uses, and back — not just that each
///     side compiles against the shared contract in isolation. <see cref="InMemoryRpcClient" /> stands in
///     for the real Fitz broker, wiring a registered worker directly to a caller's <c>CallAsync</c>.
/// </summary>
public sealed class FitzRpcRoundTripTests
{
    const string RpcGetValueRoute = "rpc://test/rpc/value/get";
    const string RpcChangeValueRoute = "rpc://test/rpc/value/change";
    static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(5);

    /// <summary>
    ///     Verifies that a result-bearing request sent over RPC reaches its handler and the result
    ///     comes back correctly deserialized.
    /// </summary>
    [Fact]
    public async Task ShouldRoundTripResultGivenResultBearingRequestOverRpc()
    {
        // Arrange
        var rpc = new InMemoryRpcClient();
        var serializer = TestJson.Serializer(typeof(RpcGetValue));
        using var busHost = TestRequestBus.Create();
        var server = new FitzRpcRequestServer(rpc, busHost.ScopeFactory);
        await using var registration = await server.RegisterAsync<RpcGetValue, int>(TestContext.Current.CancellationToken);
        var sender = new FitzRemoteRequestSender(rpc, serializer, serializer);

        // Act
        var resultOutcome = await sender.SendForResultAsync<RpcGetValue, int>(new RpcGetValue(), ct: TestContext.Current.CancellationToken);

        // Assert
        var completed = Assert.IsType<RemoteRequestOutcome<int>.Completed>(resultOutcome).Result;
        Assert.True(completed.IsSuccess);
        Assert.Equal(7, completed.Value);
    }

    /// <summary>An outbound RPC request requires the callable capability on its catalog entry.</summary>
    [Fact]
    public async Task ShouldRejectBeforeTransportGivenNonCallableRpcDescriptor()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var rpc = new InMemoryRpcClient();
        var dispatched = 0;
        await using var worker = await rpc.RegisterWorkerAsync(RpcGetValueRoute, (_, _, _) =>
        {
            dispatched++;
            return ValueTask.CompletedTask;
        }, ct: ct);
        var serializer = TestJson.Serializer(typeof(RpcGetValue));
        var sender = new FitzRemoteRequestSender(rpc, serializer, serializer,
            TestJson.Catalog(RequestTransportId.Queue, typeof(RpcGetValue)));

        // Act
        var failure = await Record.ExceptionAsync(() => sender.SendForResultAsync<RpcGetValue, int>(new RpcGetValue(), ct: ct).AsTask());

        // Assert
        Assert.Contains("callable", Assert.IsType<InvalidOperationException>(failure).Message, StringComparison.Ordinal);
        Assert.Equal(0, dispatched);
    }

    /// <summary>Pre-cancelled sends stay undispatched and remain visible in send telemetry.</summary>
    [Fact]
    public async Task ShouldRecordTelemetryGivenPreCancelledOutcomeSends()
    {
        // Arrange
        var rpc = new InMemoryRpcClient();
        var serializer = TestJson.Serializer(typeof(RpcGetValue));
        var changeSerializer = TestJson.Serializer(typeof(RpcChangeValue));
        var dispatched = 0;
        var changeDispatched = 0;
        await using var worker = await rpc.RegisterWorkerAsync(RpcGetValueRoute, (_, _, _) =>
        {
            Interlocked.Increment(ref dispatched);
            return ValueTask.CompletedTask;
        }, ct: TestContext.Current.CancellationToken);
        await using var changeWorker = await rpc.RegisterWorkerAsync(RpcChangeValueRoute, (_, _, _) =>
        {
            Interlocked.Increment(ref changeDispatched);
            return ValueTask.CompletedTask;
        }, ct: TestContext.Current.CancellationToken);
        using var telemetry = new SendTelemetryCapture();
        var sender = new FitzRemoteRequestSender(rpc, serializer, serializer);
        var noResultSender = new FitzRemoteRequestSender(rpc, changeSerializer, changeSerializer);
        using var parent = new Activity("test.pre-cancelled-rpc-send").Start();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        var outcome = await sender.SendForResultAsync<RpcGetValue, int>(new RpcGetValue(), ct: cancellation.Token);

        // Act
        var noResultOutcome = await noResultSender.SendAsync(new RpcChangeValue(1), ct: cancellation.Token);

        // Assert
        _ = Assert.IsType<RemoteRequestOutcome<int>.NotDispatched>(outcome);
        _ = Assert.IsType<RemoteRequestOutcome.NotDispatched>(noResultOutcome);
        Assert.Equal(0, dispatched);
        Assert.Equal(0, changeDispatched);
        telemetry.AssertPreCancelledSends(parent.SpanId.ToString(), "test.rpc.get-value", "test.rpc.change-value");
    }

    /// <summary>A forwarded cancellation is reported without claiming that the remote handler observed it.</summary>
    [Fact]
    public async Task ShouldReportCancellationForwardedGivenFitzForwardsCancellation()
    {
        // Arrange
        var rpc = new InMemoryRpcClient();
        var serializer = TestJson.Serializer(typeof(RpcGetValue));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var worker = await rpc.RegisterWorkerAsync(RpcGetValueRoute, async (_, _, ct) =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
        }, ct: TestContext.Current.CancellationToken);
        var sender = new FitzRemoteRequestSender(rpc, serializer, serializer);
        using var cancellation = new CancellationTokenSource();
        var sending = sender.SendForResultAsync<RpcGetValue, int>(new RpcGetValue(), ct: cancellation.Token).AsTask();

        await started.Task.WaitAsync(HangGuard, TestContext.Current.CancellationToken);
        cancellation.Cancel();

        // Act
        var outcome = await sending.WaitAsync(HangGuard, TestContext.Current.CancellationToken);

        // Assert
        _ = Assert.IsType<RemoteRequestOutcome<int>.CancellationForwarded>(outcome);
    }

    /// <summary>A Fitz call with no final response and no observed cancellation has an unknown outcome.</summary>
    [Fact]
    public async Task ShouldReportUnknownOutcomeGivenRpcCallEndingWithoutFinalResponse()
    {
        // Arrange
        var rpc = new InMemoryRpcClient();
        var serializer = TestJson.Serializer(typeof(RpcGetValue));
        await using var worker = await rpc.RegisterWorkerAsync(RpcGetValueRoute,
            (_, _, _) => ValueTask.CompletedTask, ct: TestContext.Current.CancellationToken);
        var sender = new FitzRemoteRequestSender(rpc, serializer, serializer);

        // Act
        var outcome = await sender.SendForResultAsync<RpcGetValue, int>(new RpcGetValue(), ct: TestContext.Current.CancellationToken);

        // Assert
        _ = Assert.IsType<RemoteRequestOutcome<int>.OutcomeUnknown>(outcome);
    }

    /// <summary>Transport failures after lazy RPC enumeration starts leave the remote outcome unknown.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldReportUnknownOutcomeGivenTransportFailureAfterDispatch(bool connectionDrop)
    {
        // Arrange
        var serializer = TestJson.Serializer(typeof(RpcGetValue));
        var dispatched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Exception exception = connectionDrop
            ? new IOException("Connection dropped.")
            : new TimeoutException("RPC timed out.");
        var rpc = new ScriptedRpcClient(new RpcCall(ThrowAfterDispatch(dispatched, exception),
            Task.FromResult(RpcCancellationOutcome.ConnectionClosed)));
        var sender = new FitzRemoteRequestSender(rpc, serializer, serializer);

        // Act
        var outcome = await sender.SendForResultAsync<RpcGetValue, int>(new RpcGetValue(), ct: TestContext.Current.CancellationToken);

        // Assert
        _ = Assert.IsType<RemoteRequestOutcome<int>.OutcomeUnknown>(outcome);
        Assert.True(dispatched.Task.IsCompletedSuccessfully);
    }

    /// <summary>Losing an assigned worker leaves its business outcome unknown.</summary>
    [Fact]
    public async Task ShouldReportUnknownOutcomeGivenAssignedWorkerDisappears()
    {
        // Arrange
        var serializer = TestJson.Serializer(typeof(RpcGetValue));
        var brokerError = new RpcException("The assigned worker left.", "RPC_WORKER_NOT_FOUND",
            null, FitzErrorCodes.RpcWorkerNotFound);
        var dispatched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var rpc = new ScriptedRpcClient(new RpcCall(ThrowAfterDispatch(dispatched, brokerError),
            Task.FromResult(RpcCancellationOutcome.NotRequested)));
        var sender = new FitzRemoteRequestSender(rpc, serializer, serializer);

        // Act
        var outcome = await sender.SendForResultAsync<RpcGetValue, int>(new RpcGetValue(),
            ct: TestContext.Current.CancellationToken);

        // Assert
        _ = Assert.IsType<RemoteRequestOutcome<int>.OutcomeUnknown>(outcome);
        Assert.True(dispatched.Task.IsCompletedSuccessfully);
    }

    /// <summary>An operation cancellation unrelated to the caller token remains an exception.</summary>
    [Fact]
    public async Task ShouldThrowGivenRpcEnumerationCanceledWithoutCallerCancellation()
    {
        // Arrange
        var serializer = TestJson.Serializer(typeof(RpcGetValue));
        var rpc = new ScriptedRpcClient(new RpcCall(ThrowAfterDispatch(new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously),
                new OperationCanceledException("Transport canceled.")),
            Task.FromResult(RpcCancellationOutcome.Unconfirmed)));

        // Act
        var sender = new FitzRemoteRequestSender(rpc, serializer, serializer);

        // Assert
        var exception = await Assert.ThrowsAsync<OperationCanceledException>(() =>
            sender.SendForResultAsync<RpcGetValue, int>(new RpcGetValue(), ct: TestContext.Current.CancellationToken).AsTask());

        Assert.Equal("Transport canceled.", exception.Message);
    }

    /// <summary>A response frame followed by interrupted enumeration does not prove completion.</summary>
    [Fact]
    public async Task ShouldReportUnknownOutcomeGivenCallerCancellationAfterResponseFrame()
    {
        // Arrange
        var serializer = TestJson.Serializer(typeof(RpcGetValue));
        var response = serializer.SerializeResult(Result<int>.Success(7));
        var responseReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var rpc = new ScriptedRpcClient(new RpcCall(YieldResponseThenWait(response, responseReceived, TestContext.Current.CancellationToken),
            Task.FromResult(RpcCancellationOutcome.Forwarded)));
        var sender = new FitzRemoteRequestSender(rpc, serializer, serializer);
        using var cancellation = new CancellationTokenSource();
        var sending = sender.SendForResultAsync<RpcGetValue, int>(new RpcGetValue(), ct: cancellation.Token).AsTask();

        await responseReceived.Task.WaitAsync(HangGuard, TestContext.Current.CancellationToken);
        cancellation.Cancel();

        // Act
        var outcome = await sending.WaitAsync(HangGuard, TestContext.Current.CancellationToken);

        // Assert
        _ = Assert.IsType<RemoteRequestOutcome<int>.OutcomeUnknown>(outcome);
    }

    /// <summary>
    ///     Verifies that a no-result request sent over RPC reaches its handler.
    /// </summary>
    [Fact]
    public async Task ShouldRoundTripRequestGivenNoResultRequestOverRpc()
    {
        // Arrange
        var rpc = new InMemoryRpcClient();
        var serializer = TestJson.Serializer(typeof(RpcChangeValue));
        var handler = new RpcChangeValueHandler();
        using var busHost = TestRequestBus.Create(rpcChangeValueHandler: handler);
        var server = new FitzRpcRequestServer(rpc, busHost.ScopeFactory);
        await using var registration = await server.RegisterAsync<RpcChangeValue>(TestContext.Current.CancellationToken);
        var sender = new FitzRemoteRequestSender(rpc, serializer, serializer);

        // Act
        var resultOutcome = await sender.SendAsync(new RpcChangeValue(99), ct: TestContext.Current.CancellationToken);

        // Assert
        var completed = Assert.IsType<RemoteRequestOutcome.Completed>(resultOutcome).Result;
        Assert.True(completed.IsSuccess);
        Assert.Equal(99, handler.LastValue);
    }

    /// <summary>
    ///     Verifies that a request whose carried actor token fails re-validation on the receiving
    ///     side never reaches its handler — the same "always honor expiration" guarantee the queue
    ///     path has, enforced here at the point the RPC call is actually received, not just sent.
    /// </summary>
    [Fact]
    public async Task ShouldRejectRequestGivenActorTokenFailingRevalidationOnReceipt()
    {
        // Arrange
        var rpc = new InMemoryRpcClient();
        var serializer = TestJson.Serializer(typeof(RpcChangeValue));
        var handler = new RpcChangeValueHandler();
        using var busHost =
            TestRequestBus.Create(rpcChangeValueHandler: handler, actorValidator: new RejectingActorValidator());
        var server = new FitzRpcRequestServer(rpc, busHost.ScopeFactory);
        await using var registration = await server.RegisterAsync<RpcChangeValue>(TestContext.Current.CancellationToken);
        var sender = new FitzRemoteRequestSender(rpc, serializer, serializer);

        // Act
        var resultOutcome = await sender.SendAsync(new RpcChangeValue(1), new RemoteRequestOptions { ActorToken = "any-token" }, TestContext.Current.CancellationToken);

        // Assert
        var completed = Assert.IsType<RemoteRequestOutcome.Completed>(resultOutcome).Result;
        Assert.False(completed.IsSuccess);
        Assert.Equal(RequestErrorKind.Unauthorized, completed.Error.Kind);
        Assert.Equal("Token expired.", completed.Error.Message);
        Assert.Null(handler.LastValue);
    }

    /// <summary>The generated RPC registration serves the explicitly selected request and its typed result.</summary>
    [Fact]
    public async Task ShouldDispatchRequestGivenGeneratedRpcWorkerRegistration()
    {
        // Arrange
        var rpc = new InMemoryRpcClient();
        var serializer = TestJson.Serializer(typeof(RpcGetValue));
        using var busHost = TestRequestBus.Create(register: application =>
            _ = application.AddRequestActorPolicy<RpcGetValue>(RequestActorPolicy.Public));
        var server = new FitzRpcRequestServer(rpc, busHost.ScopeFactory);

        // No server.RegisterAsync<RpcGetValue, int>() call anywhere — this alone must cover it.
        await using var registration = await server.RegisterRequestsAsync([typeof(RpcGetValue)], TestContext.Current.CancellationToken);

        var sender = new FitzRemoteRequestSender(rpc, serializer, serializer);

        // Act
        var resultOutcome = await sender.SendForResultAsync<RpcGetValue, int>(new RpcGetValue(), ct: TestContext.Current.CancellationToken);

        // Assert
        var completed = Assert.IsType<RemoteRequestOutcome<int>.Completed>(resultOutcome).Result;
        Assert.True(completed.IsSuccess);
        Assert.Equal(7, completed.Value);
    }


    sealed class RejectingActorValidator : IRequestActorValidator
    {
        public ValueTask<Result<ClaimsPrincipal>> ValidateAsync(string? token, CancellationToken ct = default) =>
            ValueTask.FromResult(Result<ClaimsPrincipal>.Failure(
                new RequestError(RequestErrorKind.Unauthorized, "Token expired.")));
    }

    static async IAsyncEnumerable<RpcResponseFrame> ThrowAfterDispatch(
        TaskCompletionSource dispatched,
        Exception? exception
    )
    {
        dispatched.TrySetResult();
        await Task.Yield();

        if (exception is not null)
            throw exception;

        yield break;
    }

    static async IAsyncEnumerable<RpcResponseFrame> YieldResponseThenWait(
        ReadOnlyMemory<byte> response,
        TaskCompletionSource responseReceived,
        [EnumeratorCancellation] CancellationToken ct = default
    )
    {
        yield return new RpcResponseFrame(response, 0);
        responseReceived.TrySetResult();
        await Task.Delay(Timeout.InfiniteTimeSpan, ct);
    }

    sealed class SendTelemetryCapture : IDisposable
    {
        readonly ConcurrentQueue<Activity> _activities = new();
        readonly ConcurrentQueue<RecordedMeasurement> _measurements = new();
        readonly ActivityListener _activityListener;
        readonly MeterListener _meterListener;

        public SendTelemetryCapture()
        {
            _activityListener = new ActivityListener
            {
                ShouldListenTo = source => source.Name == PortiaTelemetry.SourceName,
                Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
                ActivityStopped = _activities.Enqueue
            };
            ActivitySource.AddActivityListener(_activityListener);

            _meterListener = new MeterListener
            {
                InstrumentPublished = (instrument, listener) =>
                {
                    if (instrument.Meter.Name == PortiaTelemetry.SourceName)
                        listener.EnableMeasurementEvents(instrument);
                }
            };
            _meterListener.SetMeasurementEventCallback<double>((instrument, _, tags, _) =>
                _measurements.Enqueue(new RecordedMeasurement(instrument.Name, tags.ToArray())));
            _meterListener.Start();
        }

        public void Dispose()
        {
            _meterListener.Dispose();
            _activityListener.Dispose();
        }

        public void AssertPreCancelledSends(string parentSpanId, params string[] requestNames)
        {
            var activities = _activities.Where(activity =>
                activity.OperationName == PortiaTelemetry.SendActivityName
                && activity.ParentSpanId.ToString() == parentSpanId
                && activity.GetTagItem("portia.request.name") is string requestName
                && requestNames.Contains(requestName)).ToArray();
            Assert.Equal(requestNames.Length, activities.Length);
            Assert.All(activities, activity => Assert.Equal("canceled", activity.GetTagItem("portia.outcome")));

            var durations = _measurements.Where(measurement =>
                measurement.Name == "portia.transport.operation.duration"
                && measurement.HasTag("portia.transport.name", "rpc")
                && measurement.HasTag("portia.operation", "send")
                && measurement.HasTag("portia.outcome", "canceled")).ToArray();
            Assert.True(durations.Length >= requestNames.Length,
                $"Expected at least {requestNames.Length} canceled send measurements, found {durations.Length}.");
        }

        sealed record RecordedMeasurement(string Name, KeyValuePair<string, object?>[] Tags)
        {
            public bool HasTag(string key, object value) => Tags.Any(tag =>
                tag.Key == key && Equals(tag.Value, value));
        }
    }

    sealed class ScriptedRpcClient(RpcCall call) : IRpcClient
    {
#pragma warning disable RS0026
        public RpcCall CallStreamingAsync(string route, ReadOnlyMemory<byte> body, CancellationToken ct = default)
        {
            _ = route;
            _ = body;
            _ = ct;
            return call;
        }

        public RpcCall CallStreamingAsync(
            string route,
            ReadOnlyMemory<byte> body,
            TimeSpan? timeout,
            CancellationToken ct = default
        )
        {
            _ = timeout;
            return CallStreamingAsync(route, body, ct);
        }
#pragma warning restore RS0026

        public Task<RpcWorkerRegistration> RegisterWorkerAsync(
            string pattern,
            Func<RpcRequest, IRpcResponseWriter, CancellationToken, ValueTask> handler,
            RpcWorkerOptions? options = null,
            CancellationToken ct = default
        ) =>
            throw new NotSupportedException();
    }
}
