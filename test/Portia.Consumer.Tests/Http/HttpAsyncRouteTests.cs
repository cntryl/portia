namespace Cntryl.Portia.Consumer;

public sealed class HttpAsyncRouteTests
{
    [Theory]
    [InlineData("default", 202, "acme", null)]
    [InlineData("wildcard-resource", 202, "acme", "order17")]
    [InlineData("tenant-override", 400, null, null)]
    [InlineData("area-override", 400, null, null)]
    [InlineData("fixed-realm", 400, null, null)]
    [InlineData("global-realm", 202, "routing-group", null)]
    public async Task ShouldUseTheRequestRouteGivenAsyncDispatch(
        string mapping,
        int status,
        string? realm,
        string? resource
    )
    {
        // Arrange
        var declaredRealm = mapping == "fixed-realm" ? "another-realm" : "*";
        var declaredResource = mapping == "wildcard-resource" ? "*" : "order";
        var tenantContract = mapping == "global-realm" ? "" : ", ITenantRequest";
        var assembly = GeneratorCompilation.Compile($$"""
            using System;
            using System.Net.Http;
            using System.Security.Claims;
            using System.Text;
            using System.Text.Json.Serialization.Metadata;
            using System.Threading;
            using System.Threading.Tasks;
            using Cntryl.Portia;
            using Microsoft.AspNetCore.Authentication;
            using Microsoft.AspNetCore.Builder;
            using Microsoft.AspNetCore.Hosting;
            using Microsoft.AspNetCore.TestHost;
            using Microsoft.Extensions.DependencyInjection;

            [RequestRoute("{{declaredRealm}}", "orders", "{{declaredResource}}", "create")]
            [Discriminator("orders.create")]
            [RequestTransport("queue")]
            public sealed record Queued(TenantId Tenant, string Order, int Amount) : IRequest{{tenantContract}};

            public sealed class Handler : IRequestHandler<Queued>
            {
                public ValueTask<Result> HandleAsync(IRequestContext<Queued> context, CancellationToken ct)
                    => throw new InvalidOperationException("Expected queued handling.");
            }

            public sealed class Publisher : IRequestQueuePublisher
            {
                public RequestQueueOptions? Options;
                public int? Amount;

                public ValueTask EnqueueAsync<TRequest>(TRequest request, RequestQueueOptions? options = null, CancellationToken ct = default)
                    where TRequest : IRequest
                {
                    Options = options;
                    Amount = ((Queued)(object)request).Amount;
                    return ValueTask.CompletedTask;
                }
            }

            public sealed class VerifiedBearer : IAuthenticateResultFeature
            {
                public AuthenticateResult? AuthenticateResult { get; set; }
            }

            public static class Scenario
            {
                public static async Task<(int, string?, string?, string?, int?)> Run(string mapping)
                {
                    var builder = WebApplication.CreateBuilder();
                    builder.WebHost.UseTestServer();
                    builder.Services.AddPortia()
                        .AddHttp()
                        .ConfigureJson(options => options.TypeInfoResolver = new DefaultJsonTypeInfoResolver())
                        .AddRequestHandler<Handler>();
                    builder.Services.AddSingleton<ITenantDirectory>(new FixedTenantDirectory(new TenantId("acme")));
                    builder.Services.AddSingleton<IRequestQueuePublisher, Publisher>();
                    await using var app = builder.Build();
                    app.Use(async (http, next) =>
                    {
                        if (http.Request.Headers.Authorization == "Bearer carried-token")
                        {
                            http.User = new ClaimsPrincipal(new ClaimsIdentity(
                                [new Claim(ClaimTypes.NameIdentifier, "order-fixture"), new Claim("realm", "routing-group")],
                                "TestBearer"));
                            var properties = new AuthenticationProperties();
                            properties.StoreTokens([new AuthenticationToken { Name = "access_token", Value = "carried-token" }]);
                            http.Features.Set<IAuthenticateResultFeature>(new VerifiedBearer
                            {
                                AuthenticateResult = AuthenticateResult.Success(new AuthenticationTicket(http.User, properties, "TestBearer"))
                            });
                        }

                        await next(http);
                    });

                    app.MapPortiaPost<Queued>("/tenants/{tenant}/orders/{order}", endpoint =>
                    {
                        switch (mapping)
                        {
                            case "wildcard-resource":
                                endpoint.QueueRouteValues(http => new RequestRouteValues(Resource: (string?)http.Request.RouteValues["order"]));
                                break;
                            case "tenant-override":
                                endpoint.QueueRouteValues(_ => new RequestRouteValues(Realm: "another-realm"));
                                break;
                            case "area-override":
                                endpoint.QueueRouteValues(_ => new RequestRouteValues(Area: "shipments"));
                                break;
                            case "global-realm":
                                endpoint.QueueRouteValues(http => new RequestRouteValues(Realm: http.User.FindFirst("realm")!.Value));
                                break;
                        }
                    });

                    await app.StartAsync();
                    using var client = app.GetTestClient();
                    using var request = new HttpRequestMessage(HttpMethod.Post, "/tenants/acme/orders/order17");
                    request.Headers.Add("Prefer", "respond-async");
                    request.Headers.Add("Authorization", "Bearer carried-token");
                    request.Content = new StringContent("{\"amount\":17}", Encoding.UTF8, "application/json");
                    using var response = await client.SendAsync(request);
                    var publisher = (Publisher)app.Services.GetRequiredService<IRequestQueuePublisher>();
                    return ((int)response.StatusCode, publisher.Options?.RouteValues.Realm,
                        publisher.Options?.RouteValues.Resource, publisher.Options?.ActorToken, publisher.Amount);
                }
            }
            """, new RegistrationCallInterceptorGenerator(), new RequestHttpBindingGenerator());

        // Act
        var result = await (Task<(int, string?, string?, string?, int?)>)assembly
            .GetType("Scenario")!.GetMethod("Run")!.Invoke(null, [mapping])!;

        // Assert
        Assert.Equal((status, realm, resource, status == 202 ? "carried-token" : null, status == 202 ? 17 : (int?)null), result);
    }
}
