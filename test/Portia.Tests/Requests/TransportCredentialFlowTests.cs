using System.Security.Claims;

namespace Cntryl.Portia;

/// <summary>Checks inheritance of an ingress credential by an explicitly related outbound request.</summary>
public sealed class TransportCredentialFlowTests
{
    /// <summary>Only a validated transport ingress can supply the implicit credential for a child send.</summary>
    [Theory]
    [InlineData(true, false, true)]
    [InlineData(true, true, true)]
    [InlineData(false, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    public async Task ShouldForwardOnlyValidatedCredentialGivenExplicitParent(
        bool validated,
        bool throughLocalChild,
        bool authenticated
    )
    {
        // Arrange
        var notice = new CapturingNotice();
        var services = new ServiceCollection();
        _ = services.AddSingleton<INoticeRequestSender>(notice);
        _ = services.AddPortia()
            .AddRequestHandler<PublishFromIngressHandler>()
            .AddRequestHandler<PublishFromChildHandler>()
            .AddRequestActorPolicy<PublishFromIngress>(RequestActorPolicy.Public)
            .AddRequestActorPolicy<PublishFromChild>(RequestActorPolicy.Public);
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var bus = scope.ServiceProvider.GetRequiredService<IRequestBus>();
        var request = new PublishFromIngress(throughLocalChild);
        var actor = authenticated
            ? new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "delegated-actor")], "test"))
            : RequestActor.Anonymous;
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
        Assert.Equal(validated && authenticated ? credential : null, notice.Credential);
        var sent = Assert.IsType<RequestMetadata>(notice.Metadata);

        if (validated)
            Assert.Equal(metadata.CorrelationId, sent.CorrelationId);
    }

    internal sealed record PublishFromIngress(bool ThroughLocalChild) : IRequest;
    internal sealed record PublishFromChild : IRequest;

    internal sealed class PublishFromIngressHandler(IRequestBus bus, INoticeRequestSender output)
        : IRequestHandler<PublishFromIngress>
    {
        public async ValueTask<Result> HandleAsync(IRequestContext<PublishFromIngress> context, CancellationToken ct)
        {
            if (context.Request.ThroughLocalChild)
                return await bus.SendAsync(new PublishFromChild(), context, ct);

            await PublishAsync(output, context, ct);
            return Result.Success;
        }
    }

    internal sealed class PublishFromChildHandler(INoticeRequestSender output) : IRequestHandler<PublishFromChild>
    {
        public async ValueTask<Result> HandleAsync(IRequestContext<PublishFromChild> context, CancellationToken ct)
        {
            await PublishAsync(output, context, ct);
            return Result.Success;
        }
    }

    static ValueTask PublishAsync(INoticeRequestSender output, IExecutionContext parent, CancellationToken ct) =>
        output.PublishAsync(new UniversalAction(1), RequestRouteValues.None, actorToken: null, parent, ct);

    sealed class CapturingNotice : INoticeRequestSender
    {
        public string? Credential { get; private set; }
        public RequestMetadata? Metadata { get; private set; }

        public ValueTask PublishAsync<TRequest>(
            TRequest request,
            RequestRouteValues routeValues,
            string? actorToken,
            RequestMetadata metadata,
            CancellationToken ct = default
        ) where TRequest : IRequest, INotifiable
        {
            Credential = actorToken;
            Metadata = metadata;
            return ValueTask.CompletedTask;
        }
    }

    sealed class FixedValidator(ClaimsPrincipal actor) : IRequestActorValidator
    {
        public ValueTask<Result<ClaimsPrincipal>> ValidateAsync(string? token, CancellationToken ct = default) =>
            ValueTask.FromResult(Result<ClaimsPrincipal>.Success(actor));
    }
}
