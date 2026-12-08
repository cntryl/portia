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
            _ = builder.Services.AddScoped<WelcomeProjector>(_ => throw new InvalidOperationException("Global workload was resolved."));
            _ = builder.AddTestProjector<WelcomeProjector>("global", WelcomeProjector.Source);
            _ = builder.AddReactor<WelcomeReactor>("tenant", WelcomeReactor.TenantSource);
        });

        // Act
        var error = await Record.ExceptionAsync(() => app.RunUntilIdleAsync([], TestContext.Current.CancellationToken).AsTask());

        // Assert
        Assert.Null(Assert.IsType<InvalidOperationException>(error).InnerException);
        Assert.Contains("tenant", error.Message, StringComparison.OrdinalIgnoreCase);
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
