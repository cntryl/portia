using System.Collections.Generic;
using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Portia.Accounts.Functional.Tests;

/// <summary>Exercises startup through the real Accounts worker entry point.</summary>
[Trait("Category", "DockerIntegration")]
public sealed class AccountBootstrapHostTests(PortiaXunitFixture fixture, FitzTestFixture fitz)
{
    /// <summary>The API and workers report readiness once the sole committed opening is projected.</summary>
    [Fact]
    public async Task ShouldCommitOneOpeningGivenTwoWorkerStartups()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var tenant = new TenantId($"bootstrap-{Guid.NewGuid():N}");
        var accountId = Uuid.CreateVersion4();
        var options = new PortiaHostOptions
        {
            Settings = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["Accounts:Tenant"] = tenant.Value,
                ["Accounts:BootstrapAccountId"] = accountId.ToString(),
                ["Fitz:ApplicationName"] = tenant.Value
            }
        };
        await using var test = await fixture.CreateTestAsync(fitz.AddBrokerAsync, ct);
        var stream = new EventStreamAddress(tenant.Value, AccountsPortiaExtensions.StreamArea, accountId.ToString());
        await using var api = await test.StartWebHostAsync<AccountsApi>("api", options, ct);
        using var http = api.CreateClient();

        // Act
        var before = await ReadinessStatusAsync(ct);
        await using var first = await test.StartHostAsync<AccountsWorker>("first-bootstrap-worker", options, ct);
        await using var second = await test.StartHostAsync<AccountsWorker>("second-bootstrap-worker", options, ct);
        var events = second.Services.GetRequiredService<IDomainEventReader>();
        var ready = await PortiaTest.WaitForOutcomeAsync("the ready Accounts API", ReadinessStatusAsync,
            status => status == HttpStatusCode.OK, ct: ct);
        var workerProbes = second.Services.GetRequiredService<PortiaProbes>();
        var observer = await PortiaTest.WaitForOutcomeAsync("the ready Accounts worker",
            async token => await workerProbes.CheckAsync(PortiaProbeKind.Readiness, token),
            report => report.Status == HealthStatus.Healthy, ct: ct);
        var opening = await events.ReadRecordAsync(stream, 0, ct);
        var duplicate = await events.ReadRecordAsync(stream, 1, ct);

        // Assert
        Assert.Equal(HttpStatusCode.ServiceUnavailable, before);
        Assert.Equal(HttpStatusCode.OK, ready);
        Assert.Equal(HealthStatus.Healthy, observer.Status);
        Assert.Equal("portia:system", Assert.IsType<AccountOpened>(opening?.Event).Owner.Subject);
        Assert.Null(duplicate);

        async ValueTask<HttpStatusCode> ReadinessStatusAsync(CancellationToken token)
        {
            using var response = await http.GetAsync("/healthz", token);
            return response.StatusCode;
        }
    }

    /// <summary>A committed conflicting opening stays intact while the worker projects new work.</summary>
    [Fact]
    public async Task ShouldProjectOtherAccountsGivenBootstrapRefusesToChangeAnOpening()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var tenant = new TenantId($"bootstrap-{Guid.NewGuid():N}");
        var reference = Uuid.CreateVersion4();
        var another = Uuid.CreateVersion4();
        using var log = new BootstrapLog();
        var options = new PortiaHostOptions
        {
            Settings = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["Accounts:Tenant"] = tenant.Value,
                ["Accounts:BootstrapAccountId"] = reference.ToString(),
                ["Fitz:ApplicationName"] = tenant.Value
            },
            ConfigureServices = services => services.AddLogging(logging => logging.AddProvider(log))
        };
        await using var test = await fixture.CreateTestAsync(fitz.AddBrokerAsync, ct);
        await using var api = await test.StartWebHostAsync<AccountsApi>("api", options, ct);
        using var scope = api.Services.CreateScope();
        var requests = scope.ServiceProvider.GetRequiredService<IRequestBus>();
        var seeded = await requests.SendAsync(new OpenAccount(tenant, reference), RequestActor.CreateSystem("existing-owner"), ct);
        var events = scope.ServiceProvider.GetRequiredService<IDomainEventReader>();
        var stream = new EventStreamAddress(tenant.Value, AccountsPortiaExtensions.StreamArea, reference.ToString());

        // Act
        await using var worker = await test.StartHostAsync<AccountsWorker>("worker", options, ct);
        var stopping = worker.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping;
        var terminal = await Task.WhenAny(log.Conflict.Task, Task.Delay(Timeout.InfiniteTimeSpan, stopping))
            .WaitAsync(TimeSpan.FromSeconds(20), ct);
        var opened = await requests.SendAsync(new OpenAccount(tenant, another), RequestActor.System, ct);
        var projected = await PortiaTest.WaitForOutcomeAsync("the new account balance",
            token => requests.SendAsync(new GetAccount(tenant, another), RequestActor.System, token),
            result => result.IsSuccess && result.Value.BalanceCents == 0, ct: ct);
        var opening = await events.ReadRecordAsync(stream, 0, ct);
        var duplicate = await events.ReadRecordAsync(stream, 1, ct);

        // Assert
        Assert.True(seeded.IsSuccess);
        Assert.Same(log.Conflict.Task, terminal);
        Assert.False(stopping.IsCancellationRequested);
        Assert.True(opened.IsSuccess);
        Assert.Equal(new AccountReadModel(another, 0), projected.Value);
        Assert.Equal("existing-owner", Assert.IsType<AccountOpened>(opening?.Event).Owner.Subject);
        Assert.Null(duplicate);
    }

    sealed class BootstrapLog : ILoggerProvider, ILogger
    {
        internal TaskCompletionSource Conflict { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ILogger CreateLogger(string categoryName) => this;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        )
        {
            if (eventId.Name == "BootstrapFailed" && formatter(state, exception).Contains("Conflict", StringComparison.Ordinal))
                Conflict.TrySetResult();
        }

        public void Dispose()
        {
        }
    }
}
