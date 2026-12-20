using System.Security.Claims;
using Microsoft.Extensions.DependencyInjection;

namespace Cntryl.Portia.Consumer;

[Trait("Category", "BrokerIntegration")]
public sealed class BrokerExecutionContextTests
{
    [Fact]
    public async Task ShouldKeepCausalityAndStampReceiverGivenRpcChild()
    {
        // Arrange
        await using var client = await ConsumerBroker.ConnectAsync();
        var handler = new Handler();
        var services = Services(handler);
        await using var provider = services.BuildServiceProvider();
        var server = new FitzRpcRequestServer(client.Rpc, provider.GetRequiredService<IServiceScopeFactory>(),
            ConsumerJson.Catalog());
        await using var registration = await server.RegisterAsync<Command>(TestContext.Current.CancellationToken);
        var serializer = ConsumerJson.CreateSerializer();
        var sender = new FitzRemoteRequestSender(client.Rpc, serializer, serializer);
        var parent = new RequestContext<Command>(new Command(1), RequestActor.CreateSystem("sender"));

        // Act
        var resource = Uuid.CreateVersion4().ToString();
        var request = new Command(2);

        // Act
        var outcome = await sender.SendAsync(request, new RemoteRequestOptions
        {
            RouteValues = new RequestRouteValues(Resource: resource),
            ActorToken = "credential",
            Metadata = RequestMetadata.FromRequest(request, parent)
        }, TestContext.Current.CancellationToken);
        // Assert
        Assert.True(Assert.IsType<RemoteRequestOutcome.Completed>(outcome).Result.IsSuccess);
        var execution = Assert.Single(handler.Contexts);
        Assert.Equal(parent.CorrelationId, execution.CorrelationId);
        Assert.Equal(parent.CauseId, execution.CausationId);
        Assert.NotEqual(parent.ExecutionId, execution.ExecutionId);
        Assert.NotEqual(parent.CauseId, execution.RequestId);
        Assert.Equal(new RpcInvocation($"rpc://context/work/{resource}/execute") { MessagingSystem = "fitz" },
            execution.Invocation);
        Assert.Equal("receiver", execution.Actor.FindFirst(ClaimTypes.NameIdentifier)!.Value);
    }

    [Fact]
    public async Task ShouldPreserveEnvelopeAndReportAttemptGivenQueueBrokerRedelivery()
    {
        // Arrange
        await using var client = await ConsumerBroker.ConnectAsync();
        var serializer = ConsumerJson.CreateSerializer();
        var parent = new RequestContext<Command>(new Command(1), RequestActor.System);
        var metadata = RequestMetadata.FromParent(parent);
        var resource = Uuid.CreateVersion4().ToString();
        var route = $"queue://context/work/{resource}";
        var publisher = new FitzRequestQueuePublisher(client.Queue, serializer);
        await publisher.EnqueueAsync(new Command(2), new RequestQueueOptions { RouteValues = new RequestRouteValues(Resource: resource), ActorToken = "credential", Metadata = metadata }, TestContext.Current.CancellationToken);
        // Envelope identity is independent of lease duration and redelivery delay.
        var consumer = new FitzRequestQueueConsumer(client.Queue, serializer, route, ConsumerJson.Catalog());
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        // Act
        await using var deliveries = consumer.ReadAsync(deadline.Token).GetAsyncEnumerator(deadline.Token);

        // Assert
        Assert.True(await deliveries.MoveNextAsync());
        var first = deliveries.Current;
        Assert.Equal(metadata, first.Metadata);
        var firstExecution = new RequestDispatchContext(RequestActor.System, first.Invocation, first.Metadata);
        await first.RetryAsync(TimeSpan.FromSeconds(1), deadline.Token);
        Assert.True(await deliveries.MoveNextAsync());
        var second = deliveries.Current;
        Assert.Equal(metadata, second.Metadata);
        Assert.Equal(0U, second.Attempt);
        Assert.Equal(new QueueInvocation(route, second.Attempt) { MessagingSystem = "fitz" }, second.Invocation);
        var secondExecution = new RequestDispatchContext(RequestActor.System, second.Invocation, second.Metadata);
        Assert.Equal(firstExecution.RequestId, secondExecution.RequestId);
        Assert.NotEqual(firstExecution.ExecutionId, secondExecution.ExecutionId);
        await second.CompleteAsync(deadline.Token);
    }

    internal static ServiceCollection Services(Handler handler)
    {
        var services = new ServiceCollection();
        _ = services.AddContracts();
        _ = services.AddSingleton(handler);
        _ = services.AddSingleton<RequestHandlerRegistration>(new RequestRegistration<Command, Handler>());
        var serializer = ConsumerJson.CreateSerializer();
        _ = services.AddSingleton<IRequestDeserializer>(serializer);
        _ = services.AddSingleton<IRequestOutcomeSerializer>(serializer);
        _ = services.AddSingleton<IRequestActorValidator, Validator>();
        return services;
    }

    [RequestRoute("context", "work", "*", "execute")]
    [Discriminator("consumer.context.command")]
    [RequestTransport("callable")]
    [RequestTransport("queue")]
    [RequestTransport("notice")]
    [RequestTransport("schedule")]
    public sealed record Command(int Amount) : IRequest;

    public sealed class Handler : IRequestHandler<Command>
    {
        public List<IRequestContext<Command>> Contexts { get; } = [];

        public ValueTask<Result> HandleAsync(IRequestContext<Command> context, CancellationToken ct)
        {
            Contexts.Add(context);
            return ValueTask.FromResult(Result.Success);
        }
    }

    sealed class Validator : IRequestActorValidator
    {
        public ValueTask<Result<ClaimsPrincipal>> ValidateAsync(string? token, CancellationToken ct = default)
            => ValueTask.FromResult(Result<ClaimsPrincipal>.Success(RequestActor.CreateSystem("receiver")));
    }
}
