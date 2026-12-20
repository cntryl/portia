using System.Runtime.CompilerServices;
using System.Security.Claims;

namespace Cntryl.Portia;

/// <summary>Exercises dispatch through the application's registered bus and request scopes.</summary>
public sealed class ApplicationFixtureTests
{
    /// <summary>Each dispatch runs the decorator in a fresh scope with the original request identity.</summary>
    [Fact]
    public async Task ShouldPreserveIdentityAndDecorationGivenRepeatedDispatch()
    {
        // Arrange
        var trace = new DispatchTrace();
        await using var app = CreateApplication(trace);
        var request = new IdentifiedQuery(Uuid.CreateVersion4());
        var ct = TestContext.Current.CancellationToken;

        // Act
        var first = await app.SendAsync(request, RequestActor.System, ct);
        var second = await app.SendAsync(request, RequestActor.System, ct);

        // Assert
        Assert.Equal(request.RequestId, first.Value);
        Assert.Equal(request.RequestId, second.Value);
        Assert.Collection(trace.Dispatches, dispatch => AssertDispatch(dispatch, request),
            dispatch => AssertDispatch(dispatch, request));
        Assert.NotSame(trace.Dispatches[0].Scope, trace.Dispatches[1].Scope);
    }

    /// <summary>A concurrency error escapes in-process command dispatch.</summary>
    [Fact]
    public async Task ShouldPropagateConcurrencyExceptionGivenConflictingCommand()
    {
        // Arrange
        var trace = new DispatchTrace();
        await using var app = CreateApplication(trace);

        // Act
        var error = await Record.ExceptionAsync(() => app.SendAsync(new ConflictingCommand(), RequestActor.System,
            TestContext.Current.CancellationToken).AsTask());

        // Assert
        Assert.Equal("stale", Assert.IsType<EventStreamConcurrencyException>(error).Message);
        Assert.True(Assert.Single(trace.Dispatches).Scope.Disposed);
    }

    /// <summary>A denial thrown by a stream handler is propagated to the reader.</summary>
    [Fact]
    public async Task ShouldPropagateNestedDenialGivenFaultedStream()
    {
        // Arrange
        var trace = new DispatchTrace();
        await using var app = CreateApplication(trace);

        // Act
        var error = await Record.ExceptionAsync(async () =>
        {
            await foreach (var _ in app.StreamAsync(new ItemStream(), RequestActor.System, TestContext.Current.CancellationToken))
            {
            }
        });

        // Assert
        Assert.Equal("nested", Assert.IsType<RequestAuthorizationException>(error).Error.Message);
        Assert.True(Assert.Single(trace.Dispatches).Scope.Disposed);
    }

    /// <summary>Exiting an active stream disposes its dispatch scope.</summary>
    [Fact]
    public async Task ShouldDisposeDispatchScopeGivenEarlyStreamExit()
    {
        // Arrange
        var trace = new DispatchTrace();
        await using var app = CreateApplication(trace);
        bool? disposedDuringEnumeration = null;

        // Act
        await foreach (var _ in app.StreamAsync(new ItemStream(), RequestActor.System, TestContext.Current.CancellationToken))
        {
            disposedDuringEnumeration = trace.Dispatches.Single().Scope.Disposed;
            break;
        }

        // Assert
        Assert.False(disposedDuringEnumeration);
        Assert.True(Assert.Single(trace.Dispatches).Scope.Disposed);
    }

    /// <summary>Enumeration cancellation reaches the handler and disposes the dispatch scope.</summary>
    [Fact]
    public async Task ShouldDisposeDispatchScopeGivenCanceledStream()
    {
        // Arrange
        var trace = new DispatchTrace();
        await using var app = CreateApplication(trace);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        await using var stream = app.StreamAsync(new ItemStream(WaitForCancellation: true), RequestActor.System,
                TestContext.Current.CancellationToken)
            .GetAsyncEnumerator(cancellation.Token);
        _ = await stream.MoveNextAsync();

        // Act
        await cancellation.CancelAsync();
        var error = await Record.ExceptionAsync(() => stream.MoveNextAsync().AsTask());

        // Assert
        _ = Assert.IsAssignableFrom<OperationCanceledException>(error);
        Assert.True(Assert.Single(trace.Dispatches).Scope.Disposed);
    }

    /// <summary>Both unary overloads release their dispatch scope after cancellation.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldDisposeDispatchScopeGivenCanceledUnary(bool query)
    {
        // Arrange
        var trace = new DispatchTrace();
        await using var app = CreateApplication(trace);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

        // Act
        var dispatch = query
            ? (Task)app.SendAsync(new WaitingQuery(), RequestActor.System, cancellation.Token).AsTask()
            : app.SendAsync(new WaitingCommand(), RequestActor.System, cancellation.Token).AsTask();
        await trace.Started.Task.WaitAsync(TestContext.Current.CancellationToken);
        await cancellation.CancelAsync();
        var error = await Record.ExceptionAsync(() => dispatch);

        // Assert
        Assert.Equal(cancellation.Token, Assert.IsAssignableFrom<OperationCanceledException>(error).CancellationToken);
        Assert.True(Assert.Single(trace.Dispatches).Scope.Disposed);
    }

    /// <summary>A drain with no selected processors fails with a selection error.</summary>
    [Fact]
    public async Task ShouldRejectDrainGivenNoProcessors()
    {
        // Arrange
        await using var app = new ApplicationFixture(_ => { });

        // Act
        var error = await Record.ExceptionAsync(() => app.RunUntilIdleAsync([], TestContext.Current.CancellationToken).AsTask());

        // Assert
        Assert.Contains("workload", Assert.IsType<InvalidOperationException>(error).Message, StringComparison.Ordinal);
    }

    /// <summary>Missing tenants fail validation before any global processor resolves.</summary>
    [Fact]
    public async Task ShouldRejectDrainGivenMissingTenants()
    {
        // Arrange
        await using var app = new ApplicationFixture(builder =>
        {
            _ = builder.Services.AddScoped<List<Uuid>>(_ => throw new InvalidOperationException("Global workload was resolved."));
            _ = builder.Services.AddScoped<IProjectionStore, InMemoryProjectionStore>();
            _ = builder.AddTestProjector<WelcomeProjector>("global", WelcomeProjector.Source);
            _ = builder.AddReactor<WelcomeReactor>("tenant", WelcomeReactor.TenantSource);
        });

        // Act
        var error = await Record.ExceptionAsync(() => app.RunUntilIdleAsync([], TestContext.Current.CancellationToken).AsTask());

        // Assert
        Assert.Null(Assert.IsType<InvalidOperationException>(error).InnerException);
        Assert.Contains("tenant", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>A selected projector drains committed requests for one tenant and resumes from its saved cursor.</summary>
    [Fact]
    public async Task ShouldResumeSelectedProjectorGivenMoreCommittedRequests()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var tenant = new TenantId("test");
        var id = Uuid.CreateVersion4();
        var otherTenant = new TenantId("other");
        var receipts = new List<int>();
        var target = new InMemoryProjectionStore();
        var projected = new List<string>();
        var identity = new CheckpointIdentity("tenant-projector", RunUntilIdleTests.TenantProjector.TenantSource);
        await using var app = new ApplicationFixture(builder =>
        {
            _ = builder.Services.AddScoped<IProjectionStore>(_ => target);
            _ = builder.Services.AddSingleton(projected);
            _ = builder.Services.AddSingleton(receipts);
            _ = builder.AddRequestHandler<AppendFixtureChangeHandler>();
            _ = builder.AddTestProjector<RunUntilIdleTests.TenantProjector, IProjectionStore>(new ProjectorIdentity(identity));
            _ = builder.AddReactor<FixtureChangeReactor>("receipts", identity.Pattern);
        });
        Assert.True((await app.SendAsync(new AppendFixtureChange(tenant, id, 0, 40), RequestActor.System, ct)).IsSuccess);
        Assert.True((await app.SendAsync(new AppendFixtureChange(otherTenant, id, 0, 90), RequestActor.System, ct)).IsSuccess);
        var first = await app.RunProcessorUntilIdleAsync<RunUntilIdleTests.TenantProjector>(tenant, ct);
        Assert.True((await app.SendAsync(new AppendFixtureChange(tenant, id, 1, 42), RequestActor.System, ct)).IsSuccess);

        // Act
        var resumed = await app.RunProcessorUntilIdleAsync<RunUntilIdleTests.TenantProjector>(tenant, ct);

        // Assert
        Assert.NotEqual(ProjectionCheckpoint.Start, first);
        Assert.NotEqual(first, resumed);
        Assert.Equal([tenant.Value, tenant.Value], projected);
        Assert.Empty(receipts);
        Assert.Equal(resumed, await target.LoadCheckpointAsync(identity.BindTenant(tenant), ct));
        Assert.Equal(ProjectionCheckpoint.Start, await target.LoadCheckpointAsync(identity.BindTenant(otherTenant), ct));
    }

    /// <summary>A selected reactor uses durable progress after failing to record an effect.</summary>
    [Fact]
    public async Task ShouldResumeSelectedReactorGivenRequiredWriteFailed()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var tenant = new TenantId("test");
        var id = Uuid.CreateVersion4();
        var receipts = new List<int>();
        var target = new RecordingProjectionTarget();
        var gate = new ReceiptGate();
        var identity = new CheckpointIdentity("receipts", TestProjector.Source);
        await using var app = new ApplicationFixture(builder =>
        {
            _ = builder.Services.AddScoped<ITestProjectionRepository>(_ => target);
            _ = builder.Services.AddSingleton(receipts);
            _ = builder.Services.AddSingleton(gate);
            _ = builder.AddRequestHandler<AppendFixtureChangeHandler>();
            _ = builder.AddRequestHandler<RecordFixtureReceiptHandler>();
            _ = builder.AddReactor<FixtureChangeReactor>(identity.ComponentName, identity.Pattern);
            _ = builder.AddTestProjector<TestProjector, ITestProjectionRepository>(new ProjectorIdentity(TestProjector.Name, identity.Pattern));
        });
        Assert.True((await app.SendAsync(new AppendFixtureChange(tenant, id, 0, 40), RequestActor.System, ct)).IsSuccess);
        var first = await app.RunProcessorUntilIdleAsync<FixtureChangeReactor>(ct: ct);
        Assert.True((await app.SendAsync(new AppendFixtureChange(tenant, id, 1, 42), RequestActor.System, ct)).IsSuccess);
        gate.Failure = true;
        var checkpoints = app.Services.GetRequiredService<IProjectionCheckpointStore>();

        // Act
        var error = await Record.ExceptionAsync(() => app.RunProcessorUntilIdleAsync<FixtureChangeReactor>(ct: ct).AsTask());
        var afterFailure = await checkpoints.LoadAsync(identity, ct);
        gate.Failure = false;
        var resumed = await app.RunProcessorUntilIdleAsync<FixtureChangeReactor>(ct: ct);

        // Assert
        Assert.IsType<ProcessorFailureException>(error);
        Assert.Equal(first, afterFailure);
        Assert.NotEqual(first, resumed);
        Assert.Equal(resumed, await checkpoints.LoadAsync(identity, ct));
        Assert.Equal([40, 42], receipts);
        Assert.Equal(0, target.Projection.HandlerCount);
    }

    /// <summary>A typed drain reports a missing processor registration.</summary>
    [Fact]
    public async Task ShouldRejectSelectedDrainGivenMissingProcessor()
    {
        // Arrange
        await using var app = new ApplicationFixture(_ => { });
        var ct = TestContext.Current.CancellationToken;

        // Act
        var error = await Record.ExceptionAsync(() => app.RunProcessorUntilIdleAsync<FixtureChangeReactor>(ct: ct).AsTask());

        // Assert
        Assert.Contains(nameof(FixtureChangeReactor), Assert.IsType<InvalidOperationException>(error).Message,
            StringComparison.Ordinal);
    }

    /// <summary>A typed drain checks tenant selection before resolving the processor.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ShouldRejectSelectedDrainGivenInvalidTenantSelection(bool scoped)
    {
        // Arrange
        await using var app = new ApplicationFixture(builder => builder.AddReactor<FixtureChangeReactor>(
            "receipts", scoped ? EventStreamPattern.ForTenant("projectors") : TestProjector.Source));
        TenantId? tenant = scoped ? null : new TenantId("test");
        var ct = TestContext.Current.CancellationToken;

        // Act
        var error = await Record.ExceptionAsync(() => app.RunProcessorUntilIdleAsync<FixtureChangeReactor>(tenant, ct).AsTask());

        // Assert
        Assert.Contains("tenant", Assert.IsType<ArgumentException>(error).Message, StringComparison.OrdinalIgnoreCase);
    }

    internal sealed record AppendFixtureChange(TenantId Tenant, Uuid Id, ulong Position, int Value) : IRequest;

    internal sealed record RecordFixtureReceipt(int Value) : IRequest;

    internal sealed class ReceiptGate
    {
        public bool Failure { get; set; }
    }

    internal sealed class AppendFixtureChangeHandler(IDomainEventWriter writer) : IRequestHandler<AppendFixtureChange>
    {
        public async ValueTask<Result> HandleAsync(IRequestContext<AppendFixtureChange> context, CancellationToken ct)
        {
            var request = context.Request;
            var address = new EventStreamAddress(request.Tenant.Value, "projectors", request.Id.ToString());
            var change = DomainEventSeed.Attach(new ValueChanged(request.Value), request.Id, request.Position + 1);
            await writer.AppendAsync(address, request.Position, [change], ct);
            return Result.Success;
        }
    }

    internal sealed class RecordFixtureReceiptHandler(List<int> receipts, ReceiptGate gate) : IRequestHandler<RecordFixtureReceipt>
    {
        public ValueTask<Result> HandleAsync(IRequestContext<RecordFixtureReceipt> context, CancellationToken ct)
        {
            if (gate.Failure)
                return ValueTask.FromResult(Result.Failure(RequestError.Unavailable("The required receipt write failed.")));

            receipts.Add(context.Request.Value);
            return ValueTask.FromResult(Result.Success);
        }
    }

    internal sealed class FixtureChangeReactor(IRequestBus bus) : IReactorHandler<ValueChanged>
    {
        public ValueTask<Result> HandleAsync(IReactorContext<ValueChanged> context, CancellationToken ct) =>
            bus.SendAsync(new RecordFixtureReceipt(context.Trigger.Value), context, ct);
    }

    static void AssertDispatch(Dispatch dispatch, IdentifiedQuery request)
    {
        Assert.Same(request, dispatch.Request);
        Assert.Equal(request.RequestId, dispatch.Context.RequestId);
        Assert.True(RequestActor.IsSystem(dispatch.Context.Actor));
        Assert.True(dispatch.Scope.Disposed);
    }

    static ApplicationFixture CreateApplication(DispatchTrace trace) => new(builder =>
    {
        _ = builder.Services.AddSingleton(trace);
        _ = builder.Services.AddScoped<DispatchScope>();
        _ = builder.Services.AddScoped<RequestBus>();
        _ = builder.Services.AddScoped<IRequestBus, RecordedBus>();
        _ = builder.AddRequestHandler<FixtureHandlers>();
    });

    internal sealed class DispatchScope : IAsyncDisposable
    {
        public bool Disposed { get; private set; }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }

    internal sealed class DispatchTrace
    {
        public List<Dispatch> Dispatches { get; } = [];
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    internal sealed record Dispatch(IRequestBase Request, RequestDispatchContext Context, DispatchScope Scope);

    sealed class RecordedBus(RequestBus inner, DispatchTrace trace, DispatchScope scope) : IRequestBus
    {
        public RequestDispatchContext CreateContext(ClaimsPrincipal actor, RequestMetadata? metadata = null) =>
            inner.CreateContext(actor, metadata);

        public ValueTask<Result> AuthorizeAsync(IRequestBase request, RequestDispatchContext context, CancellationToken ct = default) =>
            inner.AuthorizeAsync(request, context, ct);

        public ValueTask<Result> DispatchAsync(IRequest request, RequestDispatchContext context, CancellationToken ct = default)
        {
            trace.Dispatches.Add(new Dispatch(request, context, scope));
            return inner.DispatchAsync(request, context, ct);
        }

        public ValueTask<Result<T>> DispatchAsync<T>(IRequest<T> request, RequestDispatchContext context, CancellationToken ct = default)
        {
            trace.Dispatches.Add(new Dispatch(request, context, scope));
            return inner.DispatchAsync(request, context, ct);
        }

        public IAsyncEnumerable<T> DispatchStreamAsync<T>(
            IStreamRequest<T> request,
            RequestDispatchContext context,
            CancellationToken ct = default
        )
        {
            trace.Dispatches.Add(new Dispatch(request, context, scope));
            return inner.DispatchStreamAsync(request, context, ct);
        }
    }

    internal sealed record IdentifiedQuery(Uuid RequestId) : IRequest<Uuid>, IIdentifiedRequest;
    internal sealed record ConflictingCommand : IRequest;
    internal sealed record WaitingCommand : IRequest;
    internal sealed record WaitingQuery : IRequest<int>;
    internal sealed record ItemStream(bool WaitForCancellation = false) : IStreamRequest<int>;

    internal sealed class FixtureHandlers(DispatchTrace trace) :
        IRequestHandler<IdentifiedQuery, Uuid>, IRequestHandler<ConflictingCommand>,
        IRequestHandler<WaitingCommand>, IRequestHandler<WaitingQuery, int>, IStreamRequestHandler<ItemStream, int>
    {
        public ValueTask<Result<Uuid>> HandleAsync(IRequestContext<IdentifiedQuery> context, CancellationToken ct) =>
            ValueTask.FromResult(Result<Uuid>.Success(context.RequestId));

        public ValueTask<Result> HandleAsync(IRequestContext<ConflictingCommand> context, CancellationToken ct) =>
            throw new EventStreamConcurrencyException("stale");

        public async ValueTask<Result> HandleAsync(IRequestContext<WaitingCommand> context, CancellationToken ct)
        {
            trace.Started.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return Result.Success;
        }

        public async ValueTask<Result<int>> HandleAsync(IRequestContext<WaitingQuery> context, CancellationToken ct)
        {
            trace.Started.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return Result<int>.Success(1);
        }

        public async IAsyncEnumerable<int> HandleAsync(
            IRequestContext<ItemStream> context,
            [EnumeratorCancellation] CancellationToken ct
        )
        {
            yield return 1;

            if (context.Request.WaitForCancellation)
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);

            await Task.Yield();
            throw new RequestAuthorizationException(RequestError.Forbidden("nested"));
        }
    }
}
