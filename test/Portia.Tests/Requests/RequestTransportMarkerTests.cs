using System.Security.Claims;

namespace Cntryl.Portia;

/// <summary>
///     Verifies that a request's transport marker interfaces (<see cref="ICallable" />,
///     <see cref="IQueuable" />, <see cref="INotifiable" />, <see cref="ISchedulable" />) are
///     compile-time enforced at each transport's call site, not just conventionally implied — and
///     that a result-bearing request can only ever be <see cref="ICallable" />, since queue/notice/
///     schedule have no return channel.
/// </summary>
public sealed class RequestTransportMarkerTests
{
    /// <summary>Both RPC call shapes require the implementation to report the transport outcome.</summary>
    [Fact]
    public void ShouldRequireTransportOutcomesGivenRemoteSenderContract()
    {
        // Arrange
        var sender = typeof(IRemoteRequestSender);

        // Act
        var methods = sender.GetMethods();

        // Assert
        Assert.Equal(2, methods.Length);
        Assert.All(methods, method =>
        {
            Assert.True(method.IsAbstract);
            Assert.Equal(3, method.GetParameters().Length);
        });
        Assert.Contains(methods, method => method.Name == "SendAsync" && method.ReturnType == typeof(ValueTask<RemoteRequestOutcome>));
        Assert.Contains(methods, method => method.Name == "SendForResultAsync" && method.ReturnType.GetGenericArguments()[0].IsGenericType &&
            method.ReturnType.GetGenericArguments()[0].GetGenericTypeDefinition() == typeof(RemoteRequestOutcome<>));
    }

    /// <summary>Queued publications use one provider-implemented method for all delivery controls.</summary>
    [Fact]
    public void ShouldRequireSingleQueuePublicationGivenPublisherContract()
    {
        // Arrange
        var queue = typeof(IRequestQueuePublisher);

        // Act
        var methods = queue.GetMethods();

        // Assert
        var enqueue = Assert.Single(methods);
        Assert.True(enqueue.IsAbstract);
        Assert.Equal("EnqueueAsync", enqueue.Name);
        Assert.Equal(typeof(RequestQueueOptions), enqueue.GetParameters()[1].ParameterType);
    }

    /// <summary>Live notices use one provider-implemented publication method.</summary>
    [Fact]
    public void ShouldRequireSingleNoticePublicationGivenSenderContract()
    {
        // Arrange
        var notice = typeof(INoticeRequestSender);

        // Act
        var methods = notice.GetMethods();

        // Assert
        var publish = Assert.Single(methods);
        Assert.True(publish.IsAbstract);
        Assert.Equal("PublishAsync", publish.Name);
        Assert.Equal(typeof(RequestNoticeOptions), publish.GetParameters()[1].ParameterType);
    }

    /// <summary>Default transport helpers carry the caller's typed operation identity.</summary>
    [Fact]
    public async Task ShouldPreserveTypedIdentityGivenDefaultTransportHelpers()
    {
        // Arrange
        var remote = new FakeRemoteRequestSender();
        var queue = new FakeRequestQueuePublisher();
        var notice = new FakeNoticeRequestSender();
        var scheduler = new FakeRequestScheduler();
        var request = new IdentifiedCommand(Uuid.CreateVersion4());
        var route = new RequestRouteValues();
        var query = new IdentifiedQuery(Uuid.CreateVersion4());

        // Act
        _ = await ((IRemoteRequestSender)remote).SendAsync(request, ct: TestContext.Current.CancellationToken);
        var sendId = remote.LastMetadata!.RequestId;
        _ = await ((IRemoteRequestSender)remote).SendForResultAsync<IdentifiedQuery, Uuid>(query,
            ct: TestContext.Current.CancellationToken);
        var querySendId = remote.LastMetadata!.RequestId;
        await ((IRequestQueuePublisher)queue).EnqueueAsync(request, new RequestQueueOptions { RouteValues = route }, TestContext.Current.CancellationToken);
        await ((INoticeRequestSender)notice).PublishAsync(request, new RequestNoticeOptions { RouteValues = route }, TestContext.Current.CancellationToken);
        _ = await ((IRequestScheduler)scheduler).ScheduleAsync(request, new RequestScheduleSpec("* * * * *"),
            route, RequestActor.System, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(request.CommandId, sendId);
        Assert.Equal(query.CommandId, querySendId);
        Assert.Equal(request.CommandId, queue.LastMetadata!.RequestId);
        Assert.Equal(request.CommandId, notice.LastMetadata!.RequestId);
        Assert.Equal(request.CommandId, scheduler.LastMetadata!.RequestId);
    }

    /// <summary>
    ///     Verifies that a result-bearing request is accepted by the RPC sender.
    /// </summary>
    [Fact]
    public async Task ShouldAcceptRequestGivenCallableResultBearingRequestOverRpc()
    {
        // The real assertion is that this compiles: CreateUser only implements IRequest{Uuid}
        // and ICallable, not IRequest — so it could never be passed to EnqueueAsync/
        // PublishAsync/ScheduleAsync, all of which require plain IRequest.
        // Arrange
        IRemoteRequestSender sender = new FakeRemoteRequestSender();
        var request = new CreateUser("ada@example.com", "Ada Lovelace");
        var routeValues = new RequestRouteValues("tenant-123");

        // Act
        var outcome = await sender.SendForResultAsync<CreateUser, Uuid>(request,
            new RemoteRequestOptions { RouteValues = routeValues }, TestContext.Current.CancellationToken);

        // Assert
        Assert.True(Assert.IsType<RemoteRequestOutcome<Uuid>.Completed>(outcome).Result.IsSuccess);
    }

    /// <summary>
    ///     Verifies that a no-result request marked for every transport is accepted by every
    ///     transport's sender/publisher/scheduler signature.
    /// </summary>
    [Fact]
    public async Task ShouldAcceptRequestGivenFullyMarkedNoResultRequestAcrossEveryTransportSignature()
    {
        // The real assertion is that this compiles: SendWelcomeEmail implements IRequest plus
        // all four marker interfaces, so every transport signature below accepts it.
        // Arrange
        IRemoteRequestSender remoteSender = new FakeRemoteRequestSender();
        IRequestQueuePublisher queuePublisher = new FakeRequestQueuePublisher();
        INoticeRequestSender noticeSender = new FakeNoticeRequestSender();
        IRequestScheduler scheduler = new FakeRequestScheduler();
        var request = new SendWelcomeEmail(Uuid.CreateVersion4());
        var routeValues = new RequestRouteValues("tenant-123");

        var sendResult = await remoteSender.SendAsync(request, new RemoteRequestOptions { RouteValues = routeValues },
            TestContext.Current.CancellationToken);
        await queuePublisher.EnqueueAsync(request, new RequestQueueOptions { RouteValues = routeValues }, TestContext.Current.CancellationToken);
        await noticeSender.PublishAsync(request, new RequestNoticeOptions { RouteValues = routeValues }, TestContext.Current.CancellationToken);

        // Act
        var scheduleId = await scheduler.ScheduleAsync(request, new RequestScheduleSpec("0 0 * * *"), routeValues,
            RequestActor.System, TestContext.Current.CancellationToken);

        // Assert
        Assert.True(Assert.IsType<RemoteRequestOutcome.Completed>(sendResult).Result.IsSuccess);
        Assert.NotNull(scheduleId);
    }

    /// <summary>Underlying RPC implementations receive the logical metadata the caller supplies.</summary>
    [Fact]
    public async Task ShouldPreserveParentContextGivenExplicitChildSendOptions()
    {
        // Arrange
        var request = new SendWelcomeEmail(Uuid.CreateVersion4());
        var parent = new RequestContext<ClockProbe>(new ClockProbe(),
            new RequestDispatchContext(RequestActor.System, metadata: RequestMetadata.Create()));
        var metadata = RequestMetadata.FromRequest(request, parent);
        var implementation = new FakeRemoteRequestSender();
        IRemoteRequestSender sender = implementation;

        // Act
        var outcome = await sender.SendAsync(request, new RemoteRequestOptions { Metadata = metadata },
            TestContext.Current.CancellationToken);

        // Assert
        _ = Assert.IsType<RemoteRequestOutcome.Completed>(outcome);
        var delivered = Assert.IsType<RequestMetadata>(implementation.LastMetadata);
        Assert.Equal(metadata, delivered);
        Assert.NotEqual(parent.RequestId, delivered.RequestId);
        Assert.Equal(parent.CorrelationId, delivered.CorrelationId);
        Assert.Equal(parent.RequestId, delivered.CausationId);
    }

    sealed class FakeRemoteRequestSender : IRemoteRequestSender
    {
        public RequestMetadata? LastMetadata { get; private set; }

        public ValueTask<RemoteRequestOutcome> SendAsync<TRequest>(
            TRequest request,
            RemoteRequestOptions? options = null,
            CancellationToken ct = default
        )
            where TRequest : IRequest, ICallable
        {
            LastMetadata = options?.Metadata ?? RequestMetadata.FromRequest(request);
            return ValueTask.FromResult<RemoteRequestOutcome>(new RemoteRequestOutcome.Completed(Result.Success));
        }

        public ValueTask<RemoteRequestOutcome<TOut>> SendForResultAsync<TRequest, TOut>(
            TRequest request,
            RemoteRequestOptions? options = null,
            CancellationToken ct = default
        )
            where TRequest : IRequest<TOut>, ICallable
        {
            LastMetadata = options?.Metadata ?? RequestMetadata.FromRequest(request);
            return ValueTask.FromResult<RemoteRequestOutcome<TOut>>(
                new RemoteRequestOutcome<TOut>.Completed(Result<TOut>.Success(default!)));
        }
    }

    sealed class FakeRequestQueuePublisher : IRequestQueuePublisher
    {
        public RequestMetadata? LastMetadata { get; private set; }

        public ValueTask EnqueueAsync<TRequest>(
            TRequest request,
            RequestQueueOptions? options = null,
            CancellationToken ct = default
        )
            where TRequest : IRequest, IQueuable
        {
            LastMetadata = options?.Metadata ?? RequestMetadata.FromRequest(request);
            return ValueTask.CompletedTask;
        }
    }

    sealed class FakeNoticeRequestSender : INoticeRequestSender
    {
        public RequestMetadata? LastMetadata { get; private set; }

        public ValueTask PublishAsync<TRequest>(
            TRequest request,
            RequestNoticeOptions? options = null,
            CancellationToken ct = default
        )
            where TRequest : IRequest, INotifiable
        {
            LastMetadata = options?.Metadata ?? RequestMetadata.FromRequest(request);
            return ValueTask.CompletedTask;
        }
    }

    sealed class FakeRequestScheduler : IRequestScheduler
    {
        public RequestMetadata? LastMetadata { get; private set; }

        public ValueTask<string> ScheduleAsync<TRequest>(
            TRequest request,
            RequestScheduleSpec spec,
            RequestRouteValues routeValues,
            ClaimsPrincipal actor,
            RequestMetadata metadata,
            CancellationToken ct = default
        )
            where TRequest : IRequest, ISchedulable
        {
            LastMetadata = metadata;
            return ValueTask.FromResult("schedule-id");
        }

        public ValueTask CancelAsync(string scheduleId, CancellationToken ct = default) => ValueTask.CompletedTask;
    }
}
