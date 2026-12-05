using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Portia.Accounts.Host;

namespace Portia.Accounts.Functional.Tests;

/// <summary>Verifies the Accounts listener during dependency startup.</summary>
public sealed class AccountStartupDependencyTests
{
    /// <summary>The listener responds while Fitz is unreachable.</summary>
    [Fact]
    public async Task ShouldAnswerReadinessGivenFitzIsUnreachableDuringWebStartup()
    {
        // Arrange
        using var unavailable = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        unavailable.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Configuration["Accounts:Tenant"] = "startup";
        builder.Configuration["Fitz:Endpoint"] = $"ws://{unavailable.LocalEndPoint}/ws";
        _ = builder.Services.AddAccountsApplication(builder.Configuration, builder.Environment, projectBalances: false);
        await using var app = builder.Build();
        app.MapPortiaProbes(readinessPath: "/healthz");
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var addresses = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses;
        using var http = new HttpClient();

        // Act
        var starting = app.StartAsync(startup.Token);
        HttpStatusCode? readiness = null;
        var failure = await Record.ExceptionAsync(async () =>
        {
            var address = await PortiaTest.WaitForOutcomeAsync("the bound Accounts listener",
                _ => ValueTask.FromResult(addresses.FirstOrDefault(static address => !address.EndsWith(":0", StringComparison.Ordinal))),
                static address => address is not null, timeout: TimeSpan.FromSeconds(4), ct: startup.Token);
            http.BaseAddress = new Uri(address!);
            using var response = await http.GetAsync("/healthz", startup.Token);
            readiness = response.StatusCode;
        });
        await startup.CancelAsync();
        _ = await Record.ExceptionAsync(() => starting);

        // Assert
        Assert.Null(failure);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, readiness);
    }
}
