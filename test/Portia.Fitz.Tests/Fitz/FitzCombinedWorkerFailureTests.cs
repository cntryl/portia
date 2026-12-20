namespace Cntryl.Portia;

/// <summary>Checks terminal queue failure through the combined Fitz background-service lifetime.</summary>
[Collection(FitzBrokerCollectionDefinition.Name)]
[Trait("Category", "BrokerIntegration")]
public sealed class FitzCombinedWorkerFailureTests(FitzBrokerFixture broker)
{
    /// <summary>A healthy sibling listener must not hide a terminal observer failure from the host.</summary>
    /// <param name="withHealthyScheduleListener">Whether another listener remains healthy and pending.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldFaultCombinedHostGivenFailingTerminalObserver(bool withHealthyScheduleListener)
    {
        // Arrange
        await using var client = await broker.CreateClientAsync();
        var resource = "pass2-host-fatal-" + Uuid.CreateVersion4();
        var descriptor = new RequestTransportRegistration(typeof(UniversalAction),
            [RequestTransportId.Queue, RequestTransportId.Schedule],
            new RequestRouteAttribute("test", "pass2-workers", resource, "run"),
            new DiscriminatorAttribute("test.shared.universal-action"));
        var serializer = new JsonRequestSerializer([descriptor], TestJson.Options());
        var catalog = new RequestTransportCatalog([descriptor]);
        var observer = new ThrowingObserver();
        using var busHost = TestRequestBus.Create();
        var services = new ServiceCollection();
        _ = services.AddSingleton(busHost.Bus);
        _ = services.AddSingleton<IRequestActorValidator>(new TestRequestActorValidator());
        _ = services.AddSingleton<IRequestDeserializer>(serializer);
        _ = services.AddSingleton<IScheduledRequestActorValidator, AllowScheduledRequestActorValidator>();
        _ = services.AddSingleton<IScheduledRequestQueueHandoff, RecordingScheduledHandoff>();
        _ = services.AddSingleton<IQueuedRequestTerminalHandler>(observer);
        // Supply exact test descriptors without adding compilation-wide inferred outbound routes.
        var application = new PortiaBuilder(services);
        var handler = new RequestRegistration<UniversalAction, UniversalActionHandler>();
        _ = application.AddGeneratedHandler(handler);
        _ = application.AddGeneratedRequest(descriptor);
        _ = services.AddSingleton(new RequestRegistry([handler], [], [], [], [descriptor], null,
            actorPolicies: new Dictionary<Type, RequestActorPolicy> { [typeof(UniversalAction)] = RequestActorPolicy.Authenticated }));
        var configuration = new PortiaFitzBuilder(application);
        _ = configuration.AddQueueRoute<UniversalAction>();

        if (withHealthyScheduleListener)
            _ = configuration.AddScheduledWorkers();

        await using var provider = services.BuildServiceProvider();
        await using var connection = new FitzApplicationConnection(client, false);
        var worker = new FitzApplicationWorkers(connection, configuration,
            provider.GetRequiredService<IServiceScopeFactory>(),
            provider.GetRequiredService<IServiceProviderIsService>(), [], catalog, serializer);
        var publisher = new FitzRequestQueuePublisher(client.Queue, serializer, catalog);

        // Missing credentials exercise an ordinary terminal actor-validation failure. The observer's
        // exception must escape to the host, regardless of other listeners running alongside it.
        // Act
        await publisher.EnqueueAsync(new UniversalAction(7), ct: TestContext.Current.CancellationToken);

        // Assert
        try
        {
            await worker.StartAsync(TestContext.Current.CancellationToken);
            await observer.Seen.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            var execution = Assert.IsAssignableFrom<Task>(worker.ExecuteTask);

            _ = await Assert.ThrowsAsync<TerminalHandlerFailureException>(() =>
                execution.WaitAsync(TimeSpan.FromMilliseconds(500), TestContext.Current.CancellationToken));
        }
        finally
        {
            using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(5));

            try
            {
                await worker.StopAsync(shutdown.Token);
            }
            catch (TerminalHandlerFailureException)
            {
            }


            worker.Dispose();
        }
    }

    sealed class ThrowingObserver : IQueuedRequestTerminalHandler
    {
        internal TaskCompletionSource Seen { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask HandleAsync(QueuedRequestFailureContext context, CancellationToken ct = default)
        {
            Seen.TrySetResult();
            throw new InvalidOperationException("terminal observation failed");
        }
    }
}
