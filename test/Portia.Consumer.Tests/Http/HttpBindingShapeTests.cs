using System.Globalization;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Cntryl.Portia.Consumer;

public sealed class HttpBindingShapeTests
{
    [Fact]
    public void ShouldReadRouteValueOnceGivenGeneratedBinding()
    {
        // Arrange
        const string source = """
            using Cntryl.Portia;
            using Microsoft.AspNetCore.Routing;
            public sealed record Lookup(string Id) : IRequest<string>, IReadOnlyRequest;
            public static class Endpoints
            {
                public static void Map(IEndpointRouteBuilder app) => app.MapPortiaGet<Lookup, string>("/items/{id}");
            }
            """;

        // Act
        var generated = GeneratorCompilation.GeneratedSource(source, new RequestHttpBindingGenerator());

        // Assert
        Assert.Contains("RouteValues.TryGetValue(\"id\", out var route0)", generated, StringComparison.Ordinal);
        Assert.DoesNotContain("RouteValues[\"id\"]", generated, StringComparison.Ordinal);
    }

    [Fact]
    public void ShouldCarryNullableResultIntoOpenApiMetadataGivenNullableReferenceResult()
    {
        // Arrange
        const string source = """
                              #nullable enable
                              using Cntryl.Portia;
                              using Microsoft.AspNetCore.Routing;
                              public sealed record NullableResult(string Value);
                              public sealed record Query : IRequest<NullableResult?>, ICallable;
                              public static class Scenario
                              {
                                  public static void Map(IEndpointRouteBuilder app)
                                      => app.MapPortiaPost<Query, NullableResult?>("/query");
                              }
                              """;

        // Act
        var generated = GeneratorCompilation.GeneratedSource(source, new RequestHttpBindingGenerator());

        // Assert
        Assert.Contains("ResultIsNullable = true", generated, StringComparison.Ordinal);
    }

    [Fact]
    public void ShouldCompileWithRuntimeMetadataGivenNullableAndEscapedContractTypes()
    {
        // Arrange
        const string source = """
                              #nullable enable
                              using System.Collections.Generic;
                              using Cntryl.Portia;
                              using Microsoft.AspNetCore.Routing;

                              public sealed record @class(string Value);
                              public sealed record NullableUnaryRequest(List<@class?[]?>? Items)
                                  : IRequest<List<@class?[]?>?>, ICallable;
                              public sealed record NullableValueRequest : IRequest<int?>, ICallable;
                              public sealed record NullableStreamRequest : IStreamRequest<string?>, ICallable;

                              public static class Scenario
                              {
                                  static void Configure(
                                      PortiaEndpointConfiguration<NullableUnaryRequest, List<@class?[]?>?> endpoint)
                                  {
                                      endpoint.NoInput();
                                      endpoint.OnResult((_, result) => null);
                                  }

                                  public static void Map(IEndpointRouteBuilder app)
                                  {
                                      app.MapPortiaPost<NullableUnaryRequest, List<@class?[]?>?>("/nullable", Configure);
                                      app.MapPortiaPost<NullableValueRequest, int?>("/nullable-value");
                                      app.MapPortiaGetStream<NullableStreamRequest, string?>("/stream");
                                  }
                              }
                              """;

        var generated = GeneratorCompilation.GeneratedSource(source, new RequestHttpBindingGenerator());

        _ = GeneratorCompilation.Compile(source, new RequestHttpBindingGenerator());

        // Act
        var metadata = CSharpSyntaxTree.ParseText(generated, cancellationToken: TestContext.Current.CancellationToken).GetRoot(TestContext.Current.CancellationToken).DescendantNodes()
            .OfType<ObjectCreationExpressionSyntax>().Single(node =>
                node.Type.ToString().EndsWith("PortiaOpenApiOperation", StringComparison.Ordinal)
                && node.ArgumentList?.Arguments[0].Expression is LiteralExpressionSyntax literal
                && literal.Token.ValueText == "nullableValueRequest");

        // Assert
        var resultType = Assert.IsType<TypeOfExpressionSyntax>(metadata.ArgumentList!.Arguments[1].Expression);
        Assert.Equal(["int", "?"], resultType.Type.DescendantTokens().Select(token => token.Text));
        Assert.True(metadata.ArgumentList.Arguments[2].Expression.IsKind(SyntaxKind.FalseLiteralExpression));
        Assert.Contains("ResultIsNullable = true", generated, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ShouldMapToTransientConflictWithoutRetryGivenCommitConcurrency()
    {
        // Arrange
        var assembly = GeneratorCompilation.Compile("""
                                                    using System.Net.Http;
                                                    using System.Linq;
                                                    using System.Text;
                                                    using System.Text.Json.Serialization.Metadata;
                                                    using System.Threading;
                                                    using System.Threading.Tasks;
                                                    using Cntryl.Portia;
                                                    using Cntryl.Portia.Testing;
                                                    using Microsoft.AspNetCore.Builder;
                                                    using Microsoft.AspNetCore.Hosting;
                                                    using Microsoft.AspNetCore.TestHost;
                                                    using Microsoft.Extensions.DependencyInjection;
                                                    public sealed record ConcurrentWrite(int ExpectedVersion) : IRequest, ICallable;
                                                    public sealed class WriteProbe
                                                    {
                                                        public int Version;
                                                        public int Attempts;
                                                        public int Commits;
                                                        public int Validated;
                                                        public TaskCompletionSource BothValidated = new(
                                                            TaskCreationOptions.RunContinuationsAsynchronously);

                                                        public async ValueTask<bool> TryCommitAsync(
                                                            int expectedVersion, CancellationToken ct)
                                                        {
                                                            Interlocked.Increment(ref Attempts);
                                                            if (Volatile.Read(ref Version) != expectedVersion)
                                                                return false;
                                                            if (Interlocked.Increment(ref Validated) == 2)
                                                                BothValidated.TrySetResult();
                                                            await BothValidated.Task.WaitAsync(ct);
                                                            if (Interlocked.CompareExchange(ref Version,
                                                                    expectedVersion + 1,
                                                                    expectedVersion) != expectedVersion)
                                                                return false;
                                                            Interlocked.Increment(ref Commits);
                                                            return true;
                                                        }
                                                    }
                                                    public sealed class Handler(WriteProbe probe) : IRequestHandler<ConcurrentWrite>
                                                    {
                                                        public async ValueTask<Result> HandleAsync(IRequestContext<ConcurrentWrite> context, CancellationToken ct)
                                                        {
                                                            if (context.Request.ExpectedVersion == -1)
                                                                return Result.Failure(RequestError.Conflict(
                                                                    "The request conflicted with a concurrent update.", true));

                                                            if (!await probe.TryCommitAsync(
                                                                    context.Request.ExpectedVersion, ct))
                                                            {
                                                                throw new EventStreamConcurrencyException(
                                                                    "Fitz 2001 for secret/tenant-stream");
                                                            }

                                                            return Result.Success;
                                                        }
                                                    }
                                                    public static class Scenario
                                                    {
                                                        public static async Task<(int, int, string?, string, string, int, int, int)> Run()
                                                        {
                                                            var builder = WebApplication.CreateBuilder();
                                                            builder.WebHost.UseTestServer();
                                                            builder.Services.AddSingleton<WriteProbe>();
                                                            builder.Services.AddPortia()
                                                                .AddHttp()
                                                                .ConfigureJson(options => options.TypeInfoResolver = new DefaultJsonTypeInfoResolver())
                                                                .AddRequestHandler<Handler>();
                                                            await using var app = builder.Build();
                                                            app.MapPortiaPost<ConcurrentWrite>("/write");
                                                            await app.StartAsync();
                                                            using var client = app.GetTestClient();
                                                            var firstCall = client.PostAsync("/write",
                                                                new StringContent("{\"expected_version\":0}", Encoding.UTF8, "application/json"));
                                                            var secondCall = client.PostAsync("/write",
                                                                new StringContent("{\"expected_version\":0}", Encoding.UTF8, "application/json"));
                                                            using var firstResponse = await firstCall;
                                                            using var secondResponse = await secondCall;
                                                            var responses = new[] { firstResponse, secondResponse };
                                                            var winner = responses.Single(response => (int)response.StatusCode == 204);
                                                            var conflict = responses.Single(response => (int)response.StatusCode == 409);
                                                            var body = await conflict.Content.ReadAsStringAsync();
                                                            using var refused = await client.PostAsync("/write",
                                                                new StringContent("{\"expected_version\":-1}", Encoding.UTF8, "application/json"));
                                                            var refusal = await refused.Content.ReadAsStringAsync();
                                                            var probe = app.Services.GetRequiredService<WriteProbe>();
                                                            var transient = conflict.Headers.TryGetValues(
                                                                    ResultHttpExtensions.TransientHeaderName, out var values)
                                                                ? values.SingleOrDefault()
                                                                : null;
                                                            return ((int)winner.StatusCode, (int)conflict.StatusCode,
                                                                transient, body, refusal, probe.Attempts, probe.Commits,
                                                                probe.Validated);
                                                        }
                                                    }
                                                    """, new RegistrationCallInterceptorGenerator(),
            new RequestHttpBindingGenerator());

        // Act
        var result = await (Task<(int Winner, int Conflict, string? Transient, string Body, string Refusal, int Attempts, int Commits,
                int Validated)>)
            assembly.GetType("Scenario")!.GetMethod("Run")!.Invoke(null, null)!;

        // Assert
        Assert.Equal(204, result.Winner);
        Assert.Equal(409, result.Conflict);
        Assert.Equal("true", result.Transient);
        using var conflict = JsonDocument.Parse(result.Body);
        using var refusal = JsonDocument.Parse(result.Refusal);
        Assert.Equal("urn:portia:problem:concurrent-change", conflict.RootElement.GetProperty("type").GetString());
        Assert.True(conflict.RootElement.GetProperty("transient").GetBoolean());
        Assert.Equal("about:blank", refusal.RootElement.GetProperty("type").GetString());
        Assert.Equal(409, refusal.RootElement.GetProperty("status").GetInt32());
        Assert.True(refusal.RootElement.GetProperty("transient").GetBoolean());
        Assert.Contains("The request conflicted with a concurrent update.", result.Body,
            StringComparison.Ordinal);
        Assert.DoesNotContain("Fitz", result.Body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("secret/tenant-stream", result.Body, StringComparison.Ordinal);
        Assert.Equal(2, result.Attempts);
        Assert.Equal(1, result.Commits);
        Assert.Equal(2, result.Validated);
    }

    [Fact]
    public async Task ShouldBindRequestGivenHelperConfiguredBinderOnOtherwiseUnbindableRequest()
    {
        // Arrange
        var assembly = GeneratorCompilation.Compile("""
                                                    using System.Net.Http;
                                                    using System.Text.Json.Serialization.Metadata;
                                                    using System.Threading;
                                                    using System.Threading.Tasks;
                                                    using Cntryl.Portia;
                                                    using Cntryl.Portia.Testing;
                                                    using Microsoft.AspNetCore.Builder;
                                                    using Microsoft.AspNetCore.Hosting;
                                                    using Microsoft.AspNetCore.TestHost;
                                                    using Microsoft.Extensions.DependencyInjection;
                                                    public sealed class MethodRequest : IRequest, ICallable
                                                    {
                                                        MethodRequest(string value) => Value = value;
                                                        public string Value { get; }
                                                        public static MethodRequest Create(string value) => new(value);
                                                    }
                                                    public sealed class LambdaRequest : IRequest, ICallable
                                                    {
                                                        LambdaRequest(string value) => Value = value;
                                                        public string Value { get; }
                                                        public static LambdaRequest Create(string value) => new(value);
                                                    }
                                                    public sealed class MethodHandler : IRequestHandler<MethodRequest>
                                                    {
                                                        public static string? Observed;
                                                        public ValueTask<Result> HandleAsync(IRequestContext<MethodRequest> context, CancellationToken ct)
                                                        {
                                                            Observed = context.Request.Value;
                                                            return ValueTask.FromResult(Result.Success);
                                                        }
                                                    }
                                                    public sealed class LambdaHandler : IRequestHandler<LambdaRequest>
                                                    {
                                                        public static string? Observed;
                                                        public ValueTask<Result> HandleAsync(IRequestContext<LambdaRequest> context, CancellationToken ct)
                                                        {
                                                            Observed = context.Request.Value;
                                                            return ValueTask.FromResult(Result.Success);
                                                        }
                                                    }
                                                    public static class Scenario
                                                    {
                                                        static void Configure(PortiaEndpointConfiguration<MethodRequest> endpoint)
                                                            => endpoint.NoInput().OnBind(_ => MethodRequest.Create("method"));
                                                        static void Configure(PortiaEndpointConfiguration<LambdaRequest> endpoint)
                                                            => endpoint.NoInput().OnBind(_ => LambdaRequest.Create("lambda"));
                                                        public static async Task<(int, int, string?, string?)> Run()
                                                        {
                                                            var builder = WebApplication.CreateBuilder();
                                                            builder.WebHost.UseTestServer();
                                                            builder.Services.AddPortia()
                                                                .AddHttp()
                                                                .ConfigureJson(options => options.TypeInfoResolver = new DefaultJsonTypeInfoResolver())
                                                                .AddRequestHandler<MethodHandler>()
                                                                .AddRequestHandler<LambdaHandler>();
                                                            await using var app = builder.Build();
                                                            app.MapPortiaPost<MethodRequest>("/method", Configure);
                                                            app.MapPortiaPost<LambdaRequest>("/lambda", endpoint => Configure(endpoint));
                                                            await app.StartAsync();
                                                            using var client = app.GetTestClient();
                                                            using var method = await client.PostAsync("/method", null);
                                                            using var lambda = await client.PostAsync("/lambda", null);
                                                            return ((int)method.StatusCode, (int)lambda.StatusCode, MethodHandler.Observed, LambdaHandler.Observed);
                                                        }
                                                    }
                                                    """, new RegistrationCallInterceptorGenerator(),
            new RequestHttpBindingGenerator());

        // Act
        var result = await (Task<(int, int, string?, string?)>)assembly.GetType("Scenario")!.GetMethod("Run")!
            .Invoke(null, null)!;

        // Assert
        Assert.Equal((204, 204, "method", "lambda"), result);
    }

    [Fact]
    public void ShouldFailDuringMappingGivenConfiguredUnbindableRequestWithoutOnBind()
    {
        // Arrange
        var assembly = GeneratorCompilation.Compile("""
                                                    using Cntryl.Portia;
                                                    using Cntryl.Portia.Testing;
                                                    using Microsoft.AspNetCore.Builder;
                                                    public sealed class Unbindable : IRequest, ICallable
                                                    {
                                                        private Unbindable() { }
                                                    }
                                                    public static class Scenario
                                                    {
                                                        public static string Run()
                                                        {
                                                            var builder = WebApplication.CreateBuilder();
                                                            builder.Services.AddPortia().AddHttp();
                                                            var app = builder.Build();
                                                            try
                                                            {
                                                                app.MapPortiaPost<Unbindable>("/missing", endpoint => endpoint.NoInput());
                                                                return "mapping unexpectedly succeeded";
                                                            }
                                                            catch (System.InvalidOperationException error)
                                                            {
                                                                return error.Message;
                                                            }
                                                        }
                                                    }
                                                    """, new RequestHttpBindingGenerator());

        // Act
        var message = (string)assembly.GetType("Scenario")!.GetMethod("Run")!.Invoke(null, null)!;

        // Assert
        Assert.Equal("This request shape requires OnBind.", message);
    }

    [Fact]
    public async Task ShouldRetainDefaultBinderGivenSupportedRequestWhenConditionalOnBindNotInstalled()
    {
        // Arrange
        var assembly = GeneratorCompilation.Compile("""
                                                    using System.Net.Http;
                                                    using System.Text.Json.Serialization.Metadata;
                                                    using System.Threading;
                                                    using System.Threading.Tasks;
                                                    using Cntryl.Portia;
                                                    using Cntryl.Portia.Testing;
                                                    using Microsoft.AspNetCore.Builder;
                                                    using Microsoft.AspNetCore.Hosting;
                                                    using Microsoft.AspNetCore.TestHost;
                                                    using Microsoft.Extensions.DependencyInjection;
                                                    public sealed record Query(string Value) : IRequest, ICallable;
                                                    public sealed class Handler : IRequestHandler<Query>
                                                    {
                                                        public static string? Observed;
                                                        public ValueTask<Result> HandleAsync(IRequestContext<Query> context, CancellationToken ct)
                                                        {
                                                            Observed = context.Request.Value;
                                                            return ValueTask.FromResult(Result.Success);
                                                        }
                                                    }
                                                    public static class Scenario
                                                    {
                                                        public static async Task<(int, string?)> Run()
                                                        {
                                                            var builder = WebApplication.CreateBuilder();
                                                            builder.WebHost.UseTestServer();
                                                            builder.Services.AddPortia()
                                                                .AddHttp()
                                                                .ConfigureJson(options => options.TypeInfoResolver = new DefaultJsonTypeInfoResolver())
                                                                .AddRequestHandler<Handler>();
                                                            await using var app = builder.Build();
                                                            app.MapPortiaGet<Query>("/query", endpoint =>
                                                            {
                                                                if (System.DateTime.UtcNow.Year < 0)
                                                                    endpoint.NoInput().OnBind(_ => new Query("custom"));
                                                            });
                                                            await app.StartAsync();
                                                            using var client = app.GetTestClient();
                                                            using var response = await client.GetAsync("/query?value=default");
                                                            return ((int)response.StatusCode, Handler.Observed);
                                                        }
                                                    }
                                                    """, new RegistrationCallInterceptorGenerator(),
            new RequestHttpBindingGenerator());

        // Act
        var result = await (Task<(int, string?)>)assembly.GetType("Scenario")!.GetMethod("Run")!.Invoke(null, null)!;

        // Assert
        Assert.Equal((204, "default"), result);
    }

    [Fact]
    public void ShouldInterceptMappingsGivenConfiguredUnaryAndStreamingEndpoints() => _ = GeneratorCompilation.Compile(
        """
        using Cntryl.Portia;
        using Cntryl.Portia.Testing;
        using Microsoft.AspNetCore.Http;
        using Microsoft.AspNetCore.Routing;
        using System.Threading.Tasks;
        public sealed record Query(string Value) : IRequest<string>, ICallable;
        public sealed record StreamQuery(string Value) : IStreamRequest<string>, ICallable;
        public static class Scenario
        {
            public static void Map(IEndpointRouteBuilder app)
            {
                app.MapPortiaGet<Query, string>("/query", endpoint => endpoint.NoInput()
                    .OnBind(_ => new Query("custom"))
                    .OnResult((_, result) => result.IsSuccess ? Results.Ok() : null));
                app.MapPortiaGetStream<StreamQuery, string>("/stream", endpoint => endpoint.NoInput()
                    .OnBind((_, _) => ValueTask.FromResult(new StreamQuery("custom"))));
            }
        }
        """, new RequestHttpBindingGenerator());

    [Fact]
    public void ShouldSupportCustomBinderGivenShapesRejectedByGeneratedBinding() => _ =
        GeneratorCompilation.Compile("""
                                     using Cntryl.Portia;
                                     using Cntryl.Portia.Testing;
                                     using Microsoft.AspNetCore.Routing;
                                     public sealed class PrivateRequest : IRequest, ICallable { private PrivateRequest() { } public static PrivateRequest Create() => new(); }
                                     public readonly record struct StructRequest(int Value) : IRequest, ICallable;
                                     public static class Scenario
                                     {
                                         public static void Map(IEndpointRouteBuilder app)
                                         {
                                             app.MapPortiaPost<PrivateRequest>("/private", endpoint => endpoint.NoInput().OnBind(_ => PrivateRequest.Create()));
                                             app.MapPortiaPost<StructRequest>("/struct", endpoint => endpoint.NoInput().OnBind(_ => new StructRequest(1)));
                                         }
                                     }
                                     """, new RequestHttpBindingGenerator());

    [Fact]
    public void ShouldNotExposeOnResultGivenStreamingConfiguration()
    {
        // Arrange
        var configurationType = typeof(PortiaStreamingEndpointConfiguration<object>);

        // Act
        var methods = configurationType.GetMethods();

        // Assert
        Assert.DoesNotContain(methods, method => method.Name == "OnResult");
    }

    [Fact]
    public Task ShouldRemainJsonOnlyGivenBodyWithStyleOnlyTryParse() => AssertJsonOnlyTryParseShape("""
        public enum SomeStyle { Default }
        public sealed record Scalar(string Text)
        {
            public static bool TryParse(string value, SomeStyle style, out Scalar result)
            {
                result = new Scalar(value);
                return true;
            }
        }
        """);

    [Fact]
    public Task ShouldRemainJsonOnlyGivenBodyWithMismatchedTryParseOutput() => AssertJsonOnlyTryParseShape("""
        public sealed record Scalar(string Text)
        {
            public static bool TryParse(string value, out int result) => int.TryParse(value, out result);
        }
        """);

    [Fact]
    public async Task ShouldPreferSimpleTryParseGivenInvalidProviderOverload()
    {
        // Arrange
        var assembly = HttpConsumerScenario.Compile("""
                                                    public sealed record Scalar(string Text)
                                                    {
                                                        public static bool TryParse(string value, out Scalar result)
                                                        {
                                                            result = new Scalar(value);
                                                            return true;
                                                        }
                                                        public static bool TryParse(string value, IFormatProvider provider, out int result)
                                                            => int.TryParse(value, provider, out result);
                                                    }
                                                    public sealed record Binding(Scalar Value) : IRequest<string>, ICallable;
                                                    """, "request.Value.Text",
            "app.MapPortiaPost<Binding, string>(\"/binding\");");

        // Act
        var (status, body) = await HttpConsumerScenario.RunAsync(assembly, "/binding", """{"value":{"text":"json"}}""");

        // Assert
        Assert.Equal(200, status);
        Assert.Equal("\"json\"", body);
    }

    [Fact]
    public void ShouldRemainUnsupportedGivenInvalidTryParseShapeForQueryBinding()
    {
        // Arrange
        const string source = """
                              using Cntryl.Portia;
                              using Microsoft.AspNetCore.Routing;
                              public enum SomeStyle { Default }
                              public sealed record Scalar(string Text)
                              {
                                  public static bool TryParse(string value, SomeStyle style, out Scalar result)
                                  {
                                      result = new Scalar(value);
                                      return true;
                                  }
                              }
                              public sealed record Binding(Scalar Value) : IRequest<string>, ICallable;
                              public static class Scenario
                              {
                                  public static void Map(IEndpointRouteBuilder app)
                                      => app.MapPortiaGet<Binding, string>("/binding");
                              }
                              """;

        // Act
        var diagnostics = GeneratorCompilation.Diagnostics(source, new RequestHttpBindingGenerator());

        // Assert
        var diagnostic = Assert.Single(diagnostics, item => item.Id == "PORTIA016");
        Assert.Contains("supported scalar TryParse", diagnostic.GetMessage(CultureInfo.InvariantCulture),
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("object Value", "\"/binding\"", "scalar")]
    [InlineData("int Value", "route", "constant")]
    public void ShouldReportActionableDiagnosticGivenUnsupportedBinding(string parameters, string route, string reason)
    {
        // Arrange
        var source = $$"""
                       using Cntryl.Portia;
                       using Cntryl.Portia.Testing;
                       using Microsoft.AspNetCore.Routing;
                       public sealed record Binding({{parameters}}) : IRequest<string>, ICallable;
                       public static class Scenario
                       {
                           public static void Map(IEndpointRouteBuilder app, string route)
                               => app.MapPortiaGet<Binding, string>({{route}});
                       }
                       """;

        // Act
        var diagnostics = GeneratorCompilation.Diagnostics(source, new RequestHttpBindingGenerator());

        // Assert
        var diagnostic = Assert.Single(diagnostics, item => item.Id == "PORTIA016");
        Assert.Contains(reason, diagnostic.GetMessage(CultureInfo.InvariantCulture),
            StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ShouldReportDiagnosticGivenOptionalRouteTokenWhenMappingIsGenerated()
    {
        // Arrange
        const string source = """
                              using Cntryl.Portia;
                              using Cntryl.Portia.Testing;
                              using Microsoft.AspNetCore.Routing;
                              public sealed record Binding(int? Id) : IRequest<string>, ICallable;
                              public static class Scenario
                              {
                                  public static void Map(IEndpointRouteBuilder app) => app.MapPortiaGet<Binding, string>("/binding/{id?}");
                              }
                              """;

        // Act
        var diagnostics = GeneratorCompilation.Diagnostics(source, new RequestHttpBindingGenerator());

        // Assert
        var diagnostic = Assert.Single(diagnostics, item => item.Id == "PORTIA026");
        Assert.Contains("query parameter or separate endpoint", diagnostic.GetMessage(CultureInfo.InvariantCulture),
            StringComparison.Ordinal);
    }

    [Fact]
    public void ShouldReportDiagnosticGivenCollidingRequestTypeNamesWhenMappingsAreGenerated()
    {
        // Arrange
        var diagnostics = GeneratorCompilation.Diagnostics("""
                                                           using Cntryl.Portia;
                                                           using Cntryl.Portia.Testing;
                                                           using Microsoft.AspNetCore.Routing;
                                                           namespace One { public sealed record CreateOrder : IRequest, ICallable; }
                                                           namespace Two { public sealed record CreateOrder : IRequest, ICallable; }
                                                           public static class Scenario
                                                           {
                                                               public static void Map(IEndpointRouteBuilder app)
                                                               {
                                                                   app.MapPortiaPost<One.CreateOrder>("/one");
                                                                   app.MapPortiaPost<Two.CreateOrder>("/two");
                                                               }
                                                           }
                                                           """, new RequestHttpBindingGenerator());

        // Act
        var diagnosticsForCollision = diagnostics.Where(item => item.Id == "PORTIA027").ToArray();

        // Assert
        Assert.Equal(2, diagnosticsForCollision.Length);
        Assert.All(diagnosticsForCollision, diagnostic => Assert.Contains("createOrder",
            diagnostic.GetMessage(CultureInfo.InvariantCulture), StringComparison.Ordinal));
    }

    [Fact]
    public void ShouldReportDiagnosticGivenRepeatedRequestTypeWhenMappingsShareOneScope()
    {
        // Arrange
        var diagnostics = GeneratorCompilation.Diagnostics("""
                                                           using Cntryl.Portia;
                                                           using Cntryl.Portia.Testing;
                                                           using Microsoft.AspNetCore.Routing;
                                                           public sealed record RefreshOrder : IRequest, ICallable;
                                                           public static class Scenario
                                                           {
                                                               public static void Map(IEndpointRouteBuilder app)
                                                               {
                                                                   app.MapPortiaGet<RefreshOrder>("/orders/refresh");
                                                                   app.MapPortiaPost<RefreshOrder>("/orders/refresh");
                                                               }
                                                           }
                                                           """, new RequestHttpBindingGenerator());

        // Act
        var collisions = diagnostics.Where(item => item.Id == "PORTIA027").ToArray();

        // Assert
        Assert.Equal(2, collisions.Length);
        Assert.All(collisions, diagnostic => Assert.Contains("refreshOrder",
            diagnostic.GetMessage(CultureInfo.InvariantCulture), StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(".ExcludeFromDescription()")]
    [InlineData(".ExcludeFromDescription().WithTags(\"internal\")")]
    [InlineData(".WithTags(\"internal\").ExcludeFromDescription()")]
    [InlineData(".WithTags(\"internal\").WithSummary(\"s\").ExcludeFromDescription()")]
    public void ShouldNotReportCollisionGivenOneMappingIsExcludedFromDescription(string conventions)
    {
        // Whether an endpoint is described is a property of the endpoint, not of the order its
        // conventions happen to be written in. Detecting the exclusion only when it sits directly
        // on the mapping made a hard compile error depend on formatting.
        // Arrange
        var source = $$"""
                       using Cntryl.Portia;
                       using Cntryl.Portia.Testing;
                       using Microsoft.AspNetCore.Builder;
                       using Microsoft.AspNetCore.Routing;
                       public sealed record RefreshOrder : IRequest, ICallable;
                       public static class Scenario
                       {
                           public static void Map(IEndpointRouteBuilder app)
                           {
                               app.MapPortiaGet<RefreshOrder>("/orders/refresh");
                               app.MapPortiaPost<RefreshOrder>("/orders/refresh"){{conventions}};
                           }
                       }
                       """;

        // Act
        var diagnostics = GeneratorCompilation.Diagnostics(source, new RequestHttpBindingGenerator());

        // Assert
        Assert.DoesNotContain(diagnostics, item => item.Id == "PORTIA027");
    }

    [Fact]
    public void ShouldNotInterceptGivenUnrelatedMappingMethod()
    {
        // Arrange
        const string source = """
                              using Cntryl.Portia;
                              using Cntryl.Portia.Testing;
                              public sealed record Binding(int Value) : IRequest<string>, ICallable;
                              public sealed class Unrelated
                              {
                                  public int MapPortiaGet<TRequest, TOut>(string route) => 321;
                              }
                              public static class Scenario
                              {
                                  public static int Run() => new Unrelated().MapPortiaGet<Binding, string>("/binding");
                              }
                              """;

        // Act
        var assembly = GeneratorCompilation.Compile(source, new RequestHttpBindingGenerator());
        var result = assembly.GetType("Scenario")!.GetMethod("Run")!.Invoke(null, null);

        // Assert
        Assert.Equal(321, result);
    }

    [Fact]
    public async Task ShouldParseScalarWithInvariantCultureGivenFrenchCurrentCulture()
    {
        // Arrange
        var assembly = HttpConsumerScenario.Compile(
            "public sealed record Binding(decimal Amount) : IRequest<string>, ICallable;",
            "request.Amount.ToString(CultureInfo.InvariantCulture)",
            "CultureInfo.CurrentCulture = new CultureInfo(\"fr-FR\"); app.MapPortiaGet<Binding, string>(\"/binding\");");

        // Act
        var (status, body) = await HttpConsumerScenario.RunAsync(assembly, "/binding?amount=12.5");

        // Assert
        Assert.Equal(200, status);
        Assert.Equal("\"12.5\"", body);
    }

    static async Task AssertJsonOnlyTryParseShape(string scalarDeclaration)
    {
        var assembly = HttpConsumerScenario.Compile($$"""
                                                      {{scalarDeclaration}}
                                                      public sealed record Binding(Scalar Value) : IRequest<string>, ICallable;
                                                      """, "request.Value.Text",
            "app.MapPortiaPost<Binding, string>(\"/binding\");");

        var (status, body) = await HttpConsumerScenario.RunAsync(assembly, "/binding", """{"value":{"text":"json"}}""");

        Assert.Equal(200, status);
        Assert.Equal("\"json\"", body);
    }
}
