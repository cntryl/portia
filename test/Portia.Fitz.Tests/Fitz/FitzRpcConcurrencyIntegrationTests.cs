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

    static Task<Result> SendAsync(IRemoteRequestSender sender, CancellationToken ct) =>
        sender.SendAsync(new HoldRpcCall(), new RequestRouteValues(), "test-token", ct).AsTask();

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
        _ = services.AddSingleton(gate).AddSingleton<IRequestActorValidator, TestRequestActorValidator>();
        return services.AddPortia().AddRequestHandler<HoldRpcCallHandler>().AddFitz(connection, configure);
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

    /// <summary>Holds every handler inside its call until released, and reports when enough are inside.</summary>
    internal sealed class CallGate(int expected)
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
}
