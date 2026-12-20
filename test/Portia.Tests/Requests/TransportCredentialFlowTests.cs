using System.Security.Claims;

namespace Cntryl.Portia;

/// <summary>Checks inheritance of an ingress credential by an explicitly related outbound request.</summary>
public sealed class TransportCredentialFlowTests
{
    /// <summary>Only a validated transport ingress can supply the implicit credential for a child send.</summary>
    [Theory]
    [InlineData(true, false, true, null, false)]
    [InlineData(true, false, true, "explicit-queue-fixture", false)]
    [InlineData(true, true, true, null, false)]
    [InlineData(false, false, true, null, false)]
    [InlineData(false, true, true, null, false)]
    [InlineData(true, false, false, null, false)]
    [InlineData(true, false, true, null, true)]
    [InlineData(true, true, true, null, true)]
    public async Task ShouldForwardOnlyValidatedCredentialGivenExplicitParent(
        bool validated,
        bool throughLocalChild,
        bool authenticated,
        string? queueCredential,
        bool leadingAnonymousIdentity
    )
    {
        // Arrange
        var notice = new CapturingNotice();
        var queue = new CapturingQueue();
        var services = new ServiceCollection();
        _ = services.AddSingleton<INoticeRequestSender>(notice);
        _ = services.AddSingleton<IRequestQueuePublisher>(queue);
        _ = services.AddPortia()
            .AddRequestHandler<PublishFromIngressHandler>()
            .AddRequestHandler<PublishFromChildHandler>()
            .AddRequestActorPolicy<PublishFromIngress>(RequestActorPolicy.Public)
            .AddRequestActorPolicy<PublishFromChild>(RequestActorPolicy.Public);
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var bus = scope.ServiceProvider.GetRequiredService<IRequestBus>();
        var request = new PublishFromIngress(throughLocalChild, queueCredential);
        var actor = authenticated
            ? new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "delegated-actor")], "test"))
            : RequestActor.Anonymous;

        if (leadingAnonymousIdentity)
            actor = new ClaimsPrincipal([new ClaimsIdentity(), .. actor.Identities]);

        const string credential = "validated-ingress-fixture";
        var metadata = RequestMetadata.Create();
        var delivery = new RequestDelivery("test.forward_notice", new QueueInvocation("queue://test/work/notice", 1),
            metadata, credential);
        var ct = TestContext.Current.CancellationToken;

        // Act
        var result = validated
            ? (await RequestDispatch.SendAsync(new FixedValidator(actor), bus, request, delivery, ct)).Outcome
            : await bus.SendAsync(request, actor, ct);

        // Assert
        Assert.True(result.IsSuccess);
        var inheritedCredential = validated && authenticated ? credential : null;
        Assert.Equal(inheritedCredential, notice.Publication?.ActorToken);
        Assert.Equal(queueCredential ?? inheritedCredential, queue.Publication?.ActorToken);
        var sent = Assert.IsType<RequestMetadata>(notice.Publication?.Metadata);
        var enqueued = Assert.IsType<RequestMetadata>(queue.Publication?.Metadata);
        Assert.Equal(sent.CorrelationId, enqueued.CorrelationId);
        Assert.Equal(sent.CausationId, enqueued.CausationId);

        if (validated)
            Assert.Equal(metadata.CorrelationId, sent.CorrelationId);
    }

    internal sealed record PublishFromIngress(bool ThroughLocalChild, string? QueueCredential) : IRequest;
    internal sealed record PublishFromChild(string? QueueCredential) : IRequest;

    internal sealed class PublishFromIngressHandler(IRequestBus bus, INoticeRequestSender output, IRequestQueuePublisher queue)
        : IRequestHandler<PublishFromIngress>
    {
        public async ValueTask<Result> HandleAsync(IRequestContext<PublishFromIngress> context, CancellationToken ct)
        {
            if (context.Request.ThroughLocalChild)
                return await bus.SendAsync(new PublishFromChild(context.Request.QueueCredential), context, ct);

            await PublishAsync(output, queue, context.Request.QueueCredential, context, ct);
            return Result.Success;
        }
    }

    internal sealed class PublishFromChildHandler(INoticeRequestSender output, IRequestQueuePublisher queue) : IRequestHandler<PublishFromChild>
    {
        public async ValueTask<Result> HandleAsync(IRequestContext<PublishFromChild> context, CancellationToken ct)
        {
            await PublishAsync(output, queue, context.Request.QueueCredential, context, ct);
            return Result.Success;
        }
    }

    static async ValueTask PublishAsync(
        INoticeRequestSender output,
        IRequestQueuePublisher queue,
        string? queueCredential,
        IExecutionContext parent,
        CancellationToken ct
    )
    {
        await output.PublishChildAsync(new UniversalAction(1), parent, ct: ct);
        await queue.EnqueueChildAsync(new UniversalAction(2), parent, new RequestQueueOptions { ActorToken = queueCredential }, ct);
    }

    sealed class CapturingQueue : IRequestQueuePublisher
    {
        public RequestQueueOptions? Publication { get; private set; }

        public ValueTask EnqueueAsync<TRequest>(
            TRequest request,
            RequestQueueOptions? options = null,
            CancellationToken ct = default
        ) where TRequest : IRequest
        {
            Publication = options;
            return ValueTask.CompletedTask;
        }
    }

    sealed class CapturingNotice : INoticeRequestSender
    {
        public RequestNoticeOptions? Publication { get; private set; }

        public ValueTask PublishAsync<TRequest>(
            TRequest request,
            RequestNoticeOptions? options = null,
            CancellationToken ct = default
        ) where TRequest : IRequest
        {
            Publication = options;
            return ValueTask.CompletedTask;
        }
    }

    sealed class FixedValidator(ClaimsPrincipal actor) : IRequestActorValidator
    {
        public ValueTask<Result<ClaimsPrincipal>> ValidateAsync(string? token, CancellationToken ct = default) =>
            ValueTask.FromResult(Result<ClaimsPrincipal>.Success(actor));
    }
}
