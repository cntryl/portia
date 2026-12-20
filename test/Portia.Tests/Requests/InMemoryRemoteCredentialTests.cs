using System.Security.Claims;

namespace Cntryl.Portia;

/// <summary>Checks that the in-memory RPC receiver models validated credential propagation.</summary>
public sealed class InMemoryRemoteCredentialTests
{
    const string Credential = "validated-rpc-fixture";
    const string OverrideCredential = "explicit-rpc-fixture";

    /// <summary>Both RPC shapes forward the validated bearer credential from the receiver to a queue child.</summary>
    [Theory]
    [InlineData(false, false, null)]
    [InlineData(true, false, null)]
    [InlineData(false, true, null)]
    [InlineData(true, true, null)]
    [InlineData(false, true, OverrideCredential)]
    [InlineData(true, true, OverrideCredential)]
    public async Task ShouldForwardValidatedCredentialGivenRemoteReceiver(bool hasResult, bool child, string? explicitCredential)
    {
        // Arrange
        await using var app = new ApplicationFixture(builder =>
        {
            _ = builder.Services.AddSingleton<IRequestActorValidator, FixtureActorValidator>();
            _ = builder
                .AddRequestHandler<ForwardHandler>()
                .AddRequestHandler<ForwardWithResultHandler>()
                .AddRequestActorPolicy<Forward>(RequestActorPolicy.Public)
                .AddRequestActorPolicy<ForwardWithResult>(RequestActorPolicy.Public)
                .AddGeneratedRequest(new RequestTransportRegistration(typeof(Forward), [RequestTransportId.Callable],
                    new RequestRouteAttribute("test", "rpc", "forward", "run"), new DiscriminatorAttribute("test.rpc.forward")))
                .AddGeneratedRequest(new RequestTransportRegistration(typeof(ForwardWithResult), [RequestTransportId.Callable],
                    new RequestRouteAttribute("test", "rpc", "forward", "query"), new DiscriminatorAttribute("test.rpc.forward-result"),
                    resultType: typeof(int)))
                .AddGeneratedRequest(new RequestTransportRegistration(typeof(UniversalAction), [RequestTransportId.Queue],
                    new RequestRouteAttribute("test", "shared", "action", "run"), new DiscriminatorAttribute("test.shared.universal-action")));
        });
        var sender = app.Services.GetRequiredService<IRemoteRequestSender>();
        var transfers = app.Services.GetRequiredService<InMemoryRequestTransports>();
        var parentMetadata = RequestMetadata.Create();
        var requestId = Uuid.CreateVersion4();
        var remoteMetadata = new RequestMetadata(requestId, parentMetadata.CorrelationId);
        var parent = app.Services.GetRequiredService<IRequestBus>().CreateContext(Actor(), parentMetadata)
            .WithValidatedTransportCredential(Credential);
        var directOptions = new RemoteRequestOptions { ActorToken = Credential, Metadata = remoteMetadata };
        var childOptions = new RemoteRequestOptions { ActorToken = explicitCredential };
        var ct = TestContext.Current.CancellationToken;

        // Act
        object outcome = (child, hasResult) switch
        {
            (true, true) => await sender.SendChildForResultAsync<ForwardWithResult, int>(new ForwardWithResult(requestId), parent,
                childOptions, ct),
            (true, false) => await sender.SendChildAsync(new Forward(requestId), parent, childOptions, ct),
            (false, true) => await sender.SendForResultAsync<ForwardWithResult, int>(new ForwardWithResult(requestId), directOptions, ct),
            (false, false) => await sender.SendAsync(new Forward(requestId), directOptions, ct)
        };

        // Assert
        if (hasResult)
            Assert.Equal(1, Assert.IsType<RemoteRequestOutcome<int>.Completed>(outcome).Result.Value);
        else
            Assert.True(Assert.IsType<RemoteRequestOutcome.Completed>(outcome).Result.IsSuccess);

        var publication = Assert.Single(transfers.Queued);
        Assert.Equal(explicitCredential ?? Credential, publication.ActorToken);
        Assert.Equal(parentMetadata.CorrelationId, publication.Metadata.CorrelationId);
        Assert.Equal(requestId, publication.Metadata.CausationId);
    }

    internal sealed record Forward(Uuid RequestId) : IRequest, IIdentifiedRequest;
    internal sealed record ForwardWithResult(Uuid RequestId) : IRequest<int>, IIdentifiedRequest;

    internal sealed class ForwardHandler(IRequestQueuePublisher publisher) : IRequestHandler<Forward>
    {
        public async ValueTask<Result> HandleAsync(IRequestContext<Forward> context, CancellationToken ct)
        {
            await publisher.EnqueueChildAsync(new UniversalAction(1), context, ct: ct);
            return Result.Success;
        }
    }

    internal sealed class ForwardWithResultHandler(IRequestQueuePublisher publisher) : IRequestHandler<ForwardWithResult, int>
    {
        public async ValueTask<Result<int>> HandleAsync(IRequestContext<ForwardWithResult> context, CancellationToken ct)
        {
            await publisher.EnqueueChildAsync(new UniversalAction(1), context, ct: ct);
            return Result<int>.Success(1);
        }
    }

    sealed class FixtureActorValidator : IRequestActorValidator
    {
        public ValueTask<Result<ClaimsPrincipal>> ValidateAsync(string? token, CancellationToken ct = default) =>
            ValueTask.FromResult(token is Credential or OverrideCredential
                ? Result<ClaimsPrincipal>.Success(Actor())
                : Result<ClaimsPrincipal>.Failure(RequestError.Unauthorized("Unknown fixture credential.")));
    }

    static ClaimsPrincipal Actor() => new(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "rpc-fixture-actor")], "test"));
}
