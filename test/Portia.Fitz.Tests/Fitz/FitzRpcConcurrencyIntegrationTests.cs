using Microsoft.Extensions.Hosting;

namespace Cntryl.Portia;

/// <summary>Checks how many calls of one request type a hosted worker runs together against a real broker.</summary>
[Collection(FitzBrokerCollectionDefinition.Name)]
[Trait("Category", "BrokerIntegration")]
public sealed class FitzRpcConcurrencyIntegrationTests(FitzBrokerFixture broker)
{
    static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(5);

    /// <summary>A slow call must not hold up an unrelated call of the same request type.</summary>
    [Fact]
    public async Task ShouldRunCallsTogetherGivenDefaultRpcWorkers()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var connection = await broker.CreateClientAsync();
        await using var callerConnection = await broker.CreateClientAsync();
        var gate = new CallGate(expected: 2);
        using var worker = BuildWorker(connection, gate, static fitz => fitz.AddRpcWorkers());
        await worker.StartAsync(ct);
        await using var caller = BuildCaller(callerConnection, gate);
        var sender = caller.GetRequiredService<IRemoteRequestSender>();

        // Act
        var calls = Enumerable.Range(0, 2).Select(_ => SendAsync(sender, ct)).ToArray();
        var overlap = await Record.ExceptionAsync(() => gate.Reached.WaitAsync(HangGuard, ct));
        gate.Release();
        var results = await Task.WhenAll(calls).WaitAsync(HangGuard, ct);
        await worker.StopAsync(ct);

        // Assert
        Assert.Null(overlap);
        Assert.All(results, static result => Assert.True(result.IsSuccess, result.Error?.Message));
    }

    /// <summary>The configured limit holds the next call until a running one finishes, then serves it.</summary>
    [Fact]
    public async Task ShouldHoldExcessCallGivenConfiguredRpcConcurrency()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var connection = await broker.CreateClientAsync();
        await using var callerConnection = await broker.CreateClientAsync();
        var gate = new CallGate(expected: 2);
        using var worker = BuildWorker(connection, gate, static fitz => fitz.AddRpcWorkers().UseRpcConcurrency(2));
        await worker.StartAsync(ct);
        await using var caller = BuildCaller(callerConnection, gate);
        var sender = caller.GetRequiredService<IRemoteRequestSender>();

        // Act
        var calls = Enumerable.Range(0, 3).Select(_ => SendAsync(sender, ct)).ToArray();
        await gate.Reached.WaitAsync(HangGuard, ct);
        // A correct limit never admits the third call in this window, so it cannot cause a false failure.
        await Task.Delay(TimeSpan.FromMilliseconds(500), ct);
        var enteredWhileFull = gate.Entered;
        gate.Release();
        var results = await Task.WhenAll(calls).WaitAsync(HangGuard, ct);
        await worker.StopAsync(ct);

        // Assert
        Assert.Equal(2, enteredWhileFull);
        Assert.Equal(3, gate.Entered);
        Assert.All(results, static result => Assert.True(result.IsSuccess, result.Error?.Message));
    }

    /// <summary>
    ///     Nested calls share the worker's connection, where Fitz admits 62 open RPC calls. The default must leave room
    ///     for a middle handler to call out while two entry types are at their limit, or every call waits forever.
    /// </summary>
    [Fact]
    public async Task ShouldCompleteNestedCallsGivenTwoSaturatedEntryTypes()
    {
        // Arrange
        const int CallsPerType = 32;
        using var calling = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        await using var connection = await broker.CreateClientAsync();
        await using var firstConnection = await broker.CreateClientAsync();
        await using var secondConnection = await broker.CreateClientAsync();
        var gate = new CallGate(expected: 2 * FitzRpcRequestServer.DefaultMaxConcurrency);
        using var worker = BuildWorker(connection, gate, static fitz => fitz.AddRpcWorkers());
        await worker.StartAsync(calling.Token);
        await using var firstCaller = BuildCaller(firstConnection, gate);
        await using var secondCaller = BuildCaller(secondConnection, gate);
        var first = firstCaller.GetRequiredService<IRemoteRequestSender>();
        var second = secondCaller.GetRequiredService<IRemoteRequestSender>();
        var middle = worker.Services.GetRequiredService<MiddleGate>();

        // Act
        var calls = Enumerable.Range(0, CallsPerType).SelectMany(_ => new[]
        {
            first.SendAsync(new FirstEntryCall(), new RequestRouteValues(), Token, calling.Token).AsTask(),
            second.SendAsync(new SecondEntryCall(), new RequestRouteValues(), Token, calling.Token).AsTask()
        }).ToArray();
        await gate.Reached.WaitAsync(HangGuard, calling.Token);
        gate.Release();
        await middle.Reached.WaitAsync(HangGuard, calling.Token);
        // Lets the remaining entry calls take their slots first. Too short a wait can only hide a stall.
        await Task.Delay(TimeSpan.FromMilliseconds(250), calling.Token);
        middle.Release();
        var stall = await Record.ExceptionAsync(() => Task.WhenAll(calls).WaitAsync(HangGuard, calling.Token));
        await calling.CancelAsync();
        await worker.StopAsync(TestContext.Current.CancellationToken);

        // Assert
        Assert.Null(stall);
        Assert.All(calls, static call => Assert.True(call.Result.IsSuccess, call.Result.Error?.Message));
    }

    /// <summary>A stopping worker leaves its running call's outcome unknown, because the handler may still finish.</summary>
    [Fact]
    public async Task ShouldReportUnknownOutcomeGivenWorkerStopsDuringCall()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var connection = await broker.CreateClientAsync();
        await using var callerConnection = await broker.CreateClientAsync();
        var gate = new CallGate(expected: 1);
        using var worker = BuildWorker(connection, gate, static fitz => fitz.AddRpcWorkers());
        await worker.StartAsync(ct);
        await using var caller = BuildCaller(callerConnection, gate);
        var sender = caller.GetRequiredService<IRemoteRequestSender>();
        var call = sender.SendWithOutcomeAsync(new HoldRpcCall(), new RequestRouteValues(), Token, ct).AsTask();
        await gate.Reached.WaitAsync(HangGuard, ct);

        // Act
        await worker.StopAsync(ct);
        var outcome = await call.WaitAsync(HangGuard, ct);
        gate.Release();

        // Assert
        _ = Assert.IsType<RemoteRequestOutcome.OutcomeUnknown>(outcome);
    }

    const string Token = "test-token";

    static Task<Result> SendAsync(IRemoteRequestSender sender, CancellationToken ct) =>
        sender.SendAsync(new HoldRpcCall(), new RequestRouteValues(), Token, ct).AsTask();

    static IHost BuildWorker(FitzClient connection, CallGate gate, Action<PortiaFitzBuilder> configure)
    {
        var builder = Host.CreateApplicationBuilder();
        _ = Compose(builder.Services, connection, gate, configure).AddWorkers();
        return builder.Build();
    }

    static ServiceProvider BuildCaller(FitzClient connection, CallGate gate)
    {
        var services = new ServiceCollection();
        _ = Compose(services, connection, gate, static fitz => fitz.AddRpcWorkers());
        return services.BuildServiceProvider();
    }

    static PortiaBuilder Compose(
        IServiceCollection services,
        FitzClient connection,
        CallGate gate,
        Action<PortiaFitzBuilder> configure
    )
    {
        _ = services.AddSingleton(gate).AddSingleton(new MiddleGate(FitzRpcRequestServer.DefaultMaxConcurrency))
            .AddSingleton<IRequestActorValidator, TestRequestActorValidator>();
        return services.AddPortia().AddRequestHandler<HoldRpcCallHandler>()
            .AddRequestHandler<FirstEntryCallHandler>().AddRequestHandler<SecondEntryCallHandler>()
            .AddRequestHandler<MiddleCallHandler>().AddRequestHandler<LeafCallHandler>()
            .AddFitz(connection, configure);
    }

    [Discriminator("test.rpc.hold-call")]
    [RequestRoute("test", "rpc-concurrency", "call", "hold")]
    internal sealed record HoldRpcCall : IRequest, ICallable;

    internal sealed class HoldRpcCallHandler(CallGate gate) : IRequestHandler<HoldRpcCall>
    {
        public async ValueTask<Result> HandleAsync(IRequestContext<HoldRpcCall> context, CancellationToken ct)
        {
            await gate.EnterAsync(ct);
            return Result.Success;
        }
    }

    [Discriminator("test.rpc.first-entry-call")]
    [RequestRoute("test", "rpc-concurrency", "first", "enter")]
    internal sealed record FirstEntryCall : IRequest, ICallable;

    [Discriminator("test.rpc.second-entry-call")]
    [RequestRoute("test", "rpc-concurrency", "second", "enter")]
    internal sealed record SecondEntryCall : IRequest, ICallable;

    [Discriminator("test.rpc.middle-call")]
    [RequestRoute("test", "rpc-concurrency", "middle", "forward")]
    internal sealed record MiddleCall : IRequest, ICallable;

    [Discriminator("test.rpc.leaf-call")]
    [RequestRoute("test", "rpc-concurrency", "leaf", "finish")]
    internal sealed record LeafCall : IRequest, ICallable;

    internal sealed class FirstEntryCallHandler(CallGate gate, IRemoteRequestSender sender) : IRequestHandler<FirstEntryCall>
    {
        public async ValueTask<Result> HandleAsync(IRequestContext<FirstEntryCall> context, CancellationToken ct)
        {
            await gate.EnterAsync(ct);
            return await sender.SendAsync(new MiddleCall(), new RequestRouteValues(), Token, ct);
        }
    }

    internal sealed class SecondEntryCallHandler(CallGate gate, IRemoteRequestSender sender) : IRequestHandler<SecondEntryCall>
    {
        public async ValueTask<Result> HandleAsync(IRequestContext<SecondEntryCall> context, CancellationToken ct)
        {
            await gate.EnterAsync(ct);
            return await sender.SendAsync(new MiddleCall(), new RequestRouteValues(), Token, ct);
        }
    }

    internal sealed class MiddleCallHandler(MiddleGate gate, IRemoteRequestSender sender) : IRequestHandler<MiddleCall>
    {
        public async ValueTask<Result> HandleAsync(IRequestContext<MiddleCall> context, CancellationToken ct)
        {
            await gate.EnterAsync(ct);
            return await sender.SendAsync(new LeafCall(), new RequestRouteValues(), Token, ct);
        }
    }

    internal sealed class LeafCallHandler : IRequestHandler<LeafCall>
    {
        public ValueTask<Result> HandleAsync(IRequestContext<LeafCall> context, CancellationToken ct) =>
            ValueTask.FromResult(Result.Success);
    }

    /// <summary>Holds every handler inside its call until released, and reports when enough are inside.</summary>
    internal class CallGate(int expected)
    {
        readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int _entered;

        internal int Entered => Volatile.Read(ref _entered);
        internal Task Reached => _reached.Task;

        internal void Release() => _released.TrySetResult();

        internal Task EnterAsync(CancellationToken ct)
        {
            if (Interlocked.Increment(ref _entered) == expected)
                _reached.TrySetResult();

            return _released.Task.WaitAsync(ct);
        }
    }

    /// <summary>Holds the middle calls apart from the entry calls that wait for them.</summary>
    internal sealed class MiddleGate(int expected) : CallGate(expected);
}
