using Microsoft.Extensions.DependencyInjection;

namespace Cntryl.Portia.Consumer;

public sealed class RequestRpcConsumerTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldRegisterAllRpcWorkersAndOwnLifetimeGivenRequestDescriptors(bool reverse)
    {
        // Arrange
        var assembly = GeneratorCompilation.Compile("""
                                                    using System;
                                                    using System.Threading.Tasks;
                                                    using Cntryl.Portia;
                                                    using Cntryl.Portia.Testing;
                                                    public static class Scenario
                                                    {
                                                        public static async Task<IAsyncDisposable> Run(FitzRpcRequestServer server)
                                                            => await server.RegisterRequestsAsync([typeof(Cntryl.Portia.Consumer.FeatureOneRequest), typeof(Cntryl.Portia.Consumer.FeatureTwoRequest)]);
                                                    }
                                                    """);
        var register = assembly.GetType("Scenario")!.GetMethod("Run")!
            .CreateDelegate<Func<FitzRpcRequestServer, Task<IAsyncDisposable>>>();
        var services = ConsumerHost.CreateServices();

        if (reverse)
        {
            _ = services.AddReporting();
            _ = services.AddAccounts();
        }
        else
        {
            _ = services.AddAccounts();
            _ = services.AddReporting();
        }


        _ = services.AddAccounts();
        _ = services.AddPortia().AddRequestActorPolicy<FeatureOneRequest>(RequestActorPolicy.Public)
            .AddRequestActorPolicy<FeatureTwoRequest>(RequestActorPolicy.Public);
        _ = services.AddScoped<IRequestActorValidator, DeliveryScopeTests.ScopeValidator>();
        var serializer = ConsumerJson.CreateSerializer();
        _ = services.AddSingleton<IRequestDeserializer>(serializer);
        _ = services.AddSingleton<IRequestOutcomeSerializer>(serializer);
        await using var provider = ConsumerHost.Build(services);
        var rpc = new InMemoryRpcClient();
        var server = new FitzRpcRequestServer(rpc, provider.GetRequiredService<IServiceScopeFactory>());

        // Act
        var sender = new FitzRemoteRequestSender(rpc, serializer, serializer);

        // Assert
        await using (await register(server))
        {
            var one = await sender.SendForResultAsync<FeatureOneRequest, int>(new FeatureOneRequest(10),
                ct: TestContext.Current.CancellationToken);
            var two = await sender.SendForResultAsync<FeatureTwoRequest, int>(new FeatureTwoRequest(10),
                ct: TestContext.Current.CancellationToken);
            Assert.Equal(11, Assert.IsType<RemoteRequestOutcome<int>.Completed>(one).Result.Value);
            Assert.Equal(12, Assert.IsType<RemoteRequestOutcome<int>.Completed>(two).Result.Value);
        }

        var afterDisposal = await sender.SendForResultAsync<FeatureOneRequest, int>(new FeatureOneRequest(10),
            ct: TestContext.Current.CancellationToken);
        _ = Assert.IsType<RemoteRequestOutcome<int>.NotDispatched>(afterDisposal);
    }
}
