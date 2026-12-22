using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Hosting;

namespace Cntryl.Portia;

/// <summary>Compares signed actor execution through generated HTTP and a hosted Fitz worker.</summary>
[Collection(FitzBrokerCollectionDefinition.Name)]
[Trait("Category", "BrokerIntegration")]
public sealed class JwtActorParityTests(FitzBrokerFixture broker)
{
    const string ActorSubject = "parity-user";
    const string ActorName = "Parity Writer";
    const string Department = "accounts";
    const string EventName = "test.jwt.actor-recorded";

    /// <summary>Both ingress paths observe the same actor and apply authorization before writing facts.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ShouldRecordMatchingActorGivenHttpAndFitzJwtDispatch(bool mapInboundClaims)
    {
        // Arrange
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        var ct = deadline.Token;
        var tenant = new TenantId($"jwt-parity-{Uuid.CreateVersion4()}");
        var validation = JwtRequestActorValidatorTests.CloneValidationParameters();
        validation.NameClaimType = mapInboundClaims ? ClaimTypes.Name : "unique_name";
        validation.RoleClaimType = mapInboundClaims ? ClaimTypes.Role : "role";
        var now = DateTime.UtcNow;
        var valid = Token("writer", now.AddMinutes(2));
        var expired = Token("writer", now.AddMinutes(-1));
        var denied = Token("reader", now.AddMinutes(2));
        await using var apiConnection = await broker.CreateClientAsync();
        await using var workerConnection = await broker.CreateClientAsync();
        var apiBuilder = WebApplication.CreateBuilder();
        _ = apiBuilder.WebHost.UseTestServer();
        _ = apiBuilder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
            .AddJwtBearer(options =>
            {
                options.MapInboundClaims = mapInboundClaims;
                options.TokenValidationParameters = validation.Clone();
            });
        _ = apiBuilder.Services.AddAuthorization();
        _ = Compose(apiBuilder.Services, apiConnection).AddHttp();
        await using var api = apiBuilder.Build();
        _ = api.UseAuthentication();
        _ = api.UseAuthorization();
        _ = api.MapPortiaPost<ObserveJwtActor, JwtActorObservation>("/tenants/{tenant}/jwt-actor").RequireAuthorization();
        var workerBuilder = Host.CreateApplicationBuilder();
        _ = workerBuilder.Services.AddSingleton<IRequestActorValidator>(
            new JwtRequestActorValidator(validation, mapInboundClaims));
        _ = Compose(workerBuilder.Services, workerConnection).AddWorkers();
        using var worker = workerBuilder.Build();
        await api.StartAsync(ct);
        await worker.StartAsync(ct);
        using var client = api.GetTestClient();
        var sender = api.Services.GetRequiredService<IRemoteRequestSender>();
        var reader = api.Services.GetRequiredService<IDomainEventReader>();
        var httpAccepted = NewCommand();
        var rpcAccepted = NewCommand();
        var httpExpired = NewCommand();
        var rpcExpired = NewCommand();
        var httpDenied = NewCommand();
        var rpcDenied = NewCommand();

        // Act
        using var observedHttp = await SendHttpAsync(client, httpAccepted, valid, ct);
        var observedRpc = await SendRpcAsync(rpcAccepted, valid);
        using var expiredHttp = await SendHttpAsync(client, httpExpired, expired, ct);
        var expiredRpc = await SendRpcAsync(rpcExpired, expired);
        using var deniedHttp = await SendHttpAsync(client, httpDenied, denied, ct);
        var deniedRpc = await SendRpcAsync(rpcDenied, denied);

        // Assert
        Assert.Equal(HttpStatusCode.OK, observedHttp.StatusCode);
        Assert.True(observedRpc.IsSuccess, observedRpc.Error?.Message);
        var expected = new JwtActorObservation(ActorSubject, mapInboundClaims ? ClaimTypes.NameIdentifier : "sub",
            ActorName, tenant.Value, Department, HasWriterRole: true);
        Assert.Equal(expected, await observedHttp.Content.ReadFromJsonAsync(PortiaTestJsonContext.Default.JwtActorObservation, ct));
        Assert.Equal(expected, observedRpc.Value);
        Assert.Equal(HttpStatusCode.Unauthorized, expiredHttp.StatusCode);
        Assert.Equal(RequestErrorKind.Unauthorized, expiredRpc.Error?.Kind);
        Assert.Equal(HttpStatusCode.Forbidden, deniedHttp.StatusCode);
        Assert.Equal(RequestErrorKind.Forbidden, deniedRpc.Error?.Kind);
        var attribution = new ActorAttribution(ActorSubject, validation.ValidIssuer!);

        foreach (var command in new[] { httpAccepted, rpcAccepted })
        {
            await EventAssert.StreamAsync(reader, StreamFor(command),
                [EventAssert.Expect<JwtActorRecorded>(fact => fact.Observation == expected && fact.Metadata.Actor == attribution)], ct);
        }

        foreach (var command in new[] { httpExpired, rpcExpired, httpDenied, rpcDenied })
            await EventAssert.StreamAsync(reader, StreamFor(command), [], ct);

        await worker.StopAsync(ct);

        ObserveJwtActor NewCommand() => new(tenant, Uuid.CreateVersion4());

        ValueTask<Result<JwtActorObservation>> SendRpcAsync(ObserveJwtActor command, string token) =>
            sender.SendAsync<ObserveJwtActor, JwtActorObservation>(command, new RequestRouteValues(Realm: tenant.Value), token, ct);

        string Token(string role, DateTime expires) => JwtRequestActorValidatorTests.CreateToken(
            expires, ActorSubject, notBefore: now.AddMinutes(-3), claims: new Dictionary<string, object>
            {
                ["unique_name"] = ActorName,
                ["tenant_id"] = tenant.Value,
                ["department"] = Department,
                ["role"] = role
            });
    }

    static PortiaBuilder Compose(IServiceCollection services, FitzClient connection)
    {
        _ = services.AddSingleton<IActorTenantResolver>(new ClaimTenantResolver("tenant_id"));
        _ = services.AddSingleton<IDomainEventSerializer>(
            TestJson.DomainSerializer(new DomainEventTypeCatalog().Register<JwtActorRecorded>(1, EventName)));
        return services.AddPortia().RequireAuthorization()
            .AddRequestAuthorizer<TenantRequestAuthorizer>(AuthorizationStage.Principal)
            .AddRequestAuthorizer<JwtActorAuthorizer>()
            .AddRequestHandler<JwtActorHandler>()
            .AddFitz(connection, fitz => fitz.AddRpcWorkers());
    }

    static async Task<HttpResponseMessage> SendHttpAsync(
        HttpClient client,
        ObserveJwtActor command,
        string token,
        CancellationToken ct
    )
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/tenants/{command.Tenant.Value}/jwt-actor")
        {
            Content = JsonContent.Create(new { request_id = command.RequestId.ToString() })
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await client.SendAsync(request, ct);
    }

    static EventStreamAddress StreamFor(ObserveJwtActor command) => new(command.Tenant.Value, "jwt-parity", command.RequestId.ToString());

    [Discriminator("test.jwt.observe-actor")]
    [RequestRoute("*", "jwt-parity", "actor", "record")]
    internal sealed record ObserveJwtActor(TenantId Tenant, Uuid RequestId)
        : IRequest<JwtActorObservation>, ITenantRequest, IIdentifiedRequest, ICallable;

    internal sealed record JwtActorObservation(string Subject, string SubjectClaim, string? Name, string? Tenant,
        string? Department, bool HasWriterRole);

    [Discriminator(EventName, 1)]
    internal sealed record JwtActorRecorded(JwtActorObservation Observation) : DomainEvent;

    internal sealed class JwtActorAuthorizer : IRequestAuthorizer<ObserveJwtActor>
    {
        public ValueTask<Result> AuthorizeAsync(IRequestContext<ObserveJwtActor> context, CancellationToken ct) =>
            ValueTask.FromResult(context.Actor.IsInRole("writer")
                ? Result.Success
                : Result.Failure(RequestError.Forbidden("The actor cannot record a parity observation.")));
    }

    internal sealed class JwtActorHandler(IAggregateExecutor executor) : IRequestHandler<ObserveJwtActor, JwtActorObservation>
    {
        public ValueTask<Result<JwtActorObservation>> HandleAsync(IRequestContext<ObserveJwtActor> context, CancellationToken ct)
        {
            var actor = context.Actor;
            var subject = actor.FindFirst(ClaimTypes.NameIdentifier) ?? actor.FindFirst("sub")!;
            var observation = new JwtActorObservation(subject.Value, subject.Type, actor.Identity?.Name,
                actor.FindFirst("tenant_id")?.Value, actor.FindFirst("department")?.Value, actor.IsInRole("writer"));
            return executor.ExecuteAsync(new ActorRecord(context.Request), ledger => AggregateOutcome.CommitOnSuccess(ledger.Record(observation)),
                context, ct);
        }
    }

    sealed class ActorRecord : Aggregate
    {
        JwtActorObservation? _recorded;

        internal ActorRecord(ObserveJwtActor command) : base(command.RequestId, StreamFor(command)) =>
            On<JwtActorRecorded>(record => _recorded = record.Observation);

        internal Result<JwtActorObservation> Record(JwtActorObservation observation)
        {
            if (_recorded is { } recorded)
                return recorded == observation ? recorded : RequestError.Conflict("The observation already has a different actor.");

            RaiseEvent(new JwtActorRecorded(observation));
            return observation;
        }
    }
}
