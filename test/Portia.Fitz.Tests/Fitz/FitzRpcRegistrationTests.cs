using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Cntryl.Portia;

/// <summary>Covers validation before the first native RPC worker registration.</summary>
public sealed class FitzRpcRegistrationTests
{
    /// <summary>A rejected contract prevents every route in the explicit batch from opening.</summary>
    [Theory]
    [InlineData("actor-policy", "composed actor policy")]
    [InlineData("outcome-serializer", nameof(IRequestOutcomeSerializer))]
    [InlineData("request-contract", "request JSON contract")]
    [InlineData("result-metadata", "result JSON metadata")]
    [InlineData("result-shape", "result type")]
    [InlineData("route-pattern", "Route segment")]
    public async Task ShouldRejectEntireBatchGivenIncompleteRpcExposure(string missing, string message)
    {
        // Arrange
        var services = new ServiceCollection();
        var portia = services.AddPortia();
        var registrations = 0;
        var resource = missing == "route-pattern" ? "invalid/resource" : "value";
        var request = new RequestRegistration<RpcChangeValue, RpcChangeValueHandler>();
        var result = new RequestRegistration<RpcGetValue, RpcGetValueHandler, int>();
        _ = portia.AddGeneratedHandler(request)
            .AddGeneratedHandler(result)
            .AddRequestActorPolicy<RpcChangeValue>(RequestActorPolicy.Public)
            .AddGeneratedRequest(new RequestTransportRegistration(request.RequestType, [RequestTransportId.Callable],
                new RequestRouteAttribute("test", "rpc", "value", "change"), new DiscriminatorAttribute("test.rpc.change-value"), Register))
            .AddGeneratedRequest(new RequestTransportRegistration(result.RequestType, [RequestTransportId.Callable],
                new RequestRouteAttribute("test", "rpc", resource, "get"), new DiscriminatorAttribute("test.rpc.get-value"),
                Register, missing == "result-shape" ? null : typeof(int)));

        if (missing != "actor-policy")
            _ = portia.AddRequestActorPolicy<RpcGetValue>(RequestActorPolicy.Authenticated);

        var wire = missing == "request-contract"
            ? TestJson.Serializer(typeof(RpcChangeValue))
            : TestJson.Serializer(typeof(RpcChangeValue), typeof(RpcGetValue));

        _ = services.AddSingleton<IRequestActorValidator, TestRequestActorValidator>();
        _ = services.AddSingleton<IRequestDeserializer>(wire);

        if (missing != "outcome-serializer")
        {
            _ = services.AddSingleton<IRequestOutcomeSerializer>(missing == "result-metadata"
                ? new JsonRequestSerializer([], new JsonSerializerOptions { TypeInfoResolver = JsonTypeInfoResolver.Combine() })
                : wire);
        }

        await using var provider = services.BuildServiceProvider();
        var server = new FitzRpcRequestServer(new InMemoryRpcClient(), provider.GetRequiredService<IServiceScopeFactory>());

        // Act
        var failure = await Record.ExceptionAsync(async () =>
        {
            await using var workers = await server.RegisterRequestsAsync([request.RequestType, result.RequestType],
                TestContext.Current.CancellationToken);
        });

        // Assert
        var refused = Assert.IsType<InvalidOperationException>(failure);
        Assert.Contains(message, refused.Message, StringComparison.Ordinal);
        Assert.Equal(0, registrations);
        return;

        ValueTask<IAsyncDisposable> Register(IRequestRpcRegistrar registrar, CancellationToken ct)
        {
            registrations++;
            return ValueTask.FromResult<IAsyncDisposable>(new Worker());
        }
    }

    sealed class Worker : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
