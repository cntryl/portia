using Microsoft.Extensions.DependencyInjection;

namespace Cntryl.Portia.Consumer;

public sealed class RequestRpcCleanupTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldCleanupEveryWorkerGivenRegistrationOrDisposalFailureWhenRegistering(bool registrationFails)
    {
        // Arrange
        var services = ConsumerHost.CreateServices();
        var application = services.AddPortia()
            .AddRequestActorPolicy<FeatureOneRequest>(RequestActorPolicy.Public)
            .AddRequestActorPolicy<FeatureTwoRequest>(RequestActorPolicy.Public)
            .AddRequestActorPolicy<DepositAccount>(RequestActorPolicy.Public)
            .AddRequestActorPolicy<ScopeRequest>(RequestActorPolicy.Public);
        _ = services.AddScoped<IRequestActorValidator, DeliveryScopeTests.ScopeValidator>();
        var contracts = new List<RequestTransportRegistration>();
        var handles = new[] { new Handle(), new Handle { Fail = true }, new Handle() };
        var requests = new List<Type>();
        Add(new RequestRegistration<FeatureOneRequest, FeatureOneHandler, int>(), "one", handles[0]);
        Add(new RequestRegistration<FeatureTwoRequest, FeatureTwoHandler, int>(), "two", handles[1]);
        Add(new RequestRegistration<DepositAccount, DepositAccountHandler>(), "deposit", handles[2]);

        if (registrationFails)
            Add(new RequestRegistration<ScopeRequest, ScopeHandler>(), "fail", null);

        var serializer = new JsonRequestSerializer(contracts, ConsumerJson.Options());
        _ = services.AddSingleton<IRequestDeserializer>(serializer);
        _ = services.AddSingleton<IRequestOutcomeSerializer>(serializer);
        await using var provider = services.BuildServiceProvider();
        var server = new FitzRpcRequestServer(new InMemoryRpcClient(),
            provider.GetRequiredService<IServiceScopeFactory>(), new RequestTransportCatalog(contracts));

        // Act
        var ct = TestContext.Current.CancellationToken;
        var failure = await Record.ExceptionAsync(async () =>
        {
            var workers = await server.RegisterRequestsAsync(requests, ct);

            try
            {
                await workers.DisposeAsync();
            }
            finally
            {
                await workers.DisposeAsync();
            }
        });

        // Assert
        if (registrationFails)
            Assert.Equal("Registration failed", Assert.IsType<InvalidOperationException>(failure).Message);
        else
            Assert.IsType<AggregateException>(failure);

        Assert.All(handles, handle => Assert.Equal(1, handle.Disposals));
        return;

        void Add(RequestHandlerRegistration handler, string operation, Handle? handle)
        {
            requests.Add(handler.RequestType);
            _ = application.AddGeneratedHandler(handler);
            contracts.Add(new RequestTransportRegistration(handler.RequestType,
                [RequestTransportId.Callable],
                new RequestRouteAttribute("consumer", "rpc", "cleanup", operation),
                new DiscriminatorAttribute("consumer.cleanup." + operation),
                (_, _) => handle is null
                    ? ValueTask.FromException<IAsyncDisposable>(new InvalidOperationException("Registration failed"))
                    : ValueTask.FromResult<IAsyncDisposable>(handle), handler.ResultType));
        }
    }

    sealed class Handle : IAsyncDisposable
    {
        public bool Fail { get; init; }
        public int Disposals { get; private set; }

        public ValueTask DisposeAsync()
        {
            Disposals++;
            return Fail ? ValueTask.FromException(new IOException("Unregister failed")) : ValueTask.CompletedTask;
        }
    }
}
