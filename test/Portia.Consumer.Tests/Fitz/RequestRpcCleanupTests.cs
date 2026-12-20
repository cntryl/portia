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
        var services = new ServiceCollection();
        var handles = new[] { new Handle(), new Handle { Fail = true }, new Handle() };
        var requests = new List<Type>();
        Add(new RequestRegistration<FeatureOneRequest, FeatureOneHandler, int>(), "one", handles[0]);
        Add(new RequestRegistration<FeatureTwoRequest, FeatureTwoHandler, int>(), "two", handles[1]);
        Add(new RequestRegistration<DepositAccount, DepositAccountHandler>(), "deposit", handles[2]);

        if (registrationFails)
            Add(new RequestRegistration<ScopeRequest, ScopeHandler>(), "fail", null);

        await using var provider = services.BuildServiceProvider();
        var server = new FitzRpcRequestServer(new InMemoryRpcClient(),
            provider.GetRequiredService<IServiceScopeFactory>());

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
            _ = services.AddSingleton(handler);
            _ = services.AddSingleton(new RequestTransportRegistration(handler.RequestType,
                [RequestTransportId.Callable],
                new RequestRouteAttribute("consumer", "rpc", "cleanup", operation),
                new DiscriminatorAttribute("consumer.cleanup." + operation),
                (_, _) => handle is null
                    ? ValueTask.FromException<IAsyncDisposable>(new InvalidOperationException("Registration failed"))
                    : ValueTask.FromResult<IAsyncDisposable>(handle)));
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
