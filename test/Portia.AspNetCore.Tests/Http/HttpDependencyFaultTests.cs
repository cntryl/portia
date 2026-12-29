using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;

namespace Cntryl.Portia;

/// <summary>Exercises the shared fault mapping through mapped Portia endpoints.</summary>
public sealed class HttpDependencyFaultTests
{
    /// <summary>A temporary dependency fault maps to the public unavailable response.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldReturnRetryableServiceUnavailableGivenTransientDatabaseFault(bool selectByBody)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var fault = new InjectedHttpDependencyFault(new DatabaseFault(true));
        await using var app = CreateHost(fault, selectByBody);
        await app.StartAsync(ct);
        using var client = app.GetTestClient();

        // Act
        using var response = await client.PutAsJsonAsync("/dependency", new { mode = "update" }, ct);

        // Assert
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("true", response.Headers.GetValues(ResultHttpExtensions.TransientHeaderName).Single());
        using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        Assert.Equal("Service Unavailable", problem.RootElement.GetProperty("title").GetString());
        Assert.Equal(503, problem.RootElement.GetProperty("status").GetInt32());
        Assert.True(problem.RootElement.GetProperty("transient").GetBoolean());
        Assert.DoesNotContain(fault.Exception.Message, problem.RootElement.GetProperty("detail").GetString()!,
            StringComparison.Ordinal);
        Assert.Equal(1, fault.Calls);
    }

    /// <summary>Unexpected, permanent, and fatal faults retain the generic server error.</summary>
    [Theory]
    [InlineData("application")]
    [InlineData("permanent database")]
    [InlineData("fatal database")]
    public async Task ShouldReturnGenericServerErrorGivenUnexpectedFault(string faultKind)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var fault = new InjectedHttpDependencyFault(faultKind switch
        {
            "permanent database" => new DatabaseFault(false),
#pragma warning disable CA2201 // Synthetic fatal exception exercises classification without runtime exhaustion.
            "fatal database" => new DatabaseFault(true, new OutOfMemoryException("Synthetic runtime fault")),
#pragma warning restore CA2201
            _ => new InvalidOperationException("Private application failure")
        });
        await using var app = CreateHost(fault, false);
        await app.StartAsync(ct);
        using var client = app.GetTestClient();

        // Act
        using var response = await client.PutAsJsonAsync("/dependency", new { mode = "update" }, ct);

        // Assert
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.False(response.Headers.Contains(ResultHttpExtensions.TransientHeaderName));
        using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        Assert.Equal("An unexpected error occurred.", problem.RootElement.GetProperty("detail").GetString());
        Assert.False(problem.RootElement.TryGetProperty("transient", out _));
    }

    /// <summary>A transient cause cannot make an unconfirmed commit replayable.</summary>
    [Fact]
    public async Task ShouldPreserveReconciliationResponseGivenUnknownCommitWithTransientCause()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var fault = new InjectedHttpDependencyFault(
            new EventStreamCommitUnknownException("Commit reply lost", new DatabaseFault(true)));
        await using var app = CreateHost(fault, false);
        await app.StartAsync(ct);
        using var client = app.GetTestClient();

        // Act
        using var response = await client.PutAsJsonAsync("/dependency", new { mode = "update" }, ct);

        // Assert
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.False(response.Headers.Contains(ResultHttpExtensions.TransientHeaderName));
        using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        Assert.Equal("urn:portia:problem:commit-outcome-unknown", problem.RootElement.GetProperty("type").GetString());
    }

    /// <summary>A body-selected endpoint reports a rejected append as a transient concurrency conflict.</summary>
    [Fact]
    public async Task ShouldPreserveConflictResponseGivenBodySelectedCommitConcurrency()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var fault = new InjectedHttpDependencyFault(new EventStreamConcurrencyException("Private append failure"));
        await using var app = CreateHost(fault, selectByBody: true);
        await app.StartAsync(ct);
        using var client = app.GetTestClient();

        // Act
        using var response = await client.PutAsJsonAsync("/dependency", new { mode = "update" }, ct);

        // Assert
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("true", response.Headers.GetValues(ResultHttpExtensions.TransientHeaderName).Single());
        using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        Assert.Equal("urn:portia:problem:concurrent-change", problem.RootElement.GetProperty("type").GetString());
        Assert.True(problem.RootElement.GetProperty("transient").GetBoolean());
        Assert.DoesNotContain(fault.Exception.Message, problem.RootElement.GetProperty("detail").GetString()!,
            StringComparison.Ordinal);
        Assert.Equal(1, fault.Calls);
    }

    static WebApplication CreateHost(InjectedHttpDependencyFault fault, bool selectByBody)
    {
        var builder = WebApplication.CreateBuilder();
        _ = builder.WebHost.UseTestServer();
        _ = builder.Services.AddSingleton(fault);
        _ = builder.Services.AddPortia().AddHttp().AddRequestHandler<HttpDependencyFaultHandler>();
        var app = builder.Build();

        if (selectByBody)
        {
            _ = app.MapPortiaPutByBody("/dependency", "updateDependency", "mode")
                .Case<HttpDependencyFault>("update");
        }
        else
        {
            _ = app.MapPortiaPut<HttpDependencyFault>("/dependency");
        }


        return app;
    }

    sealed class DatabaseFault(bool isTransient, Exception? inner = null) : DbException("Private provider failure", inner)
    {
        public override bool IsTransient => isTransient;
    }
}

[RequestRoute("*", "http-binding-tests", "dependency", "update")]
[Discriminator("test.http.dependency.update")]
sealed record HttpDependencyFault(string Mode) : IRequest, ICallable;

sealed class InjectedHttpDependencyFault(Exception exception)
{
    public Exception Exception { get; } = exception;
    public int Calls { get; set; }
}

sealed class HttpDependencyFaultHandler(InjectedHttpDependencyFault fault) : IRequestHandler<HttpDependencyFault>
{
    public ValueTask<Result> HandleAsync(IRequestContext<HttpDependencyFault> context, CancellationToken ct)
    {
        fault.Calls++;
        throw fault.Exception;
    }
}
