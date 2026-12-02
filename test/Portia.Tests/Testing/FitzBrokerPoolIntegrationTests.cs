using System.Diagnostics;
using System.Globalization;
using Cntryl.Fitz.Domains.Kv;
using Cntryl.Portia.Fitz.Testing;

namespace Cntryl.Portia;

/// <summary>Exercises full-broker isolation with a shared global route and multiple tenants.</summary>
[Trait("Category", "DurabilityIntegration")]
public sealed class FitzBrokerPoolIntegrationTests
{
    /// <summary>Two broker leases isolate the same global and tenant routes from each other.</summary>
    [Fact]
    public async Task ShouldIsolateGlobalAndTenantRoutesGivenConcurrentBrokers()
    {
        // Arrange
        await using var pool = new FitzBrokerPool(2, StartBrokerAsync);
        await using var first = await pool.RentAsync(TestContext.Current.CancellationToken);
        await using var second = await pool.RentAsync(TestContext.Current.CancellationToken);
        await using var clientA = new FitzClient(first.Config);
        await using var clientB = new FitzClient(second.Config);
        await Task.WhenAll(clientA.ConnectWhenReadyAsync(ct: TestContext.Current.CancellationToken),
            clientB.ConnectWhenReadyAsync(ct: TestContext.Current.CancellationToken));
        string[] routes = ["kv://bdgrz/tenants/directory", "kv://tenant-a/accounts/items", "kv://tenant-b/accounts/items"];
        string[] realms = ["bdgrz", "tenant-a", "tenant-b"];
        var serializer = TestJson.DomainSerializer(new DomainEventTypeCatalog().Register<ValueChanged>(1, "test.value.changed"));
        var eventsA = new FitzEventStore(clientA.Stream, serializer);
        var eventsB = new FitzEventStore(clientB.Stream, serializer);

        // Act
        await Task.WhenAll(WriteAsync(clientA, routes, 1, TestContext.Current.CancellationToken),
            WriteAsync(clientB, routes, 2, TestContext.Current.CancellationToken),
            AppendEventsAsync(eventsA, realms, 1, TestContext.Current.CancellationToken),
            AppendEventsAsync(eventsB, realms, 2, TestContext.Current.CancellationToken));

        // Assert
        foreach (var route in routes)
        {
            Assert.Equal(new byte[] { 1 }, await ReadAsync(clientA, route, TestContext.Current.CancellationToken));
            Assert.Equal(new byte[] { 2 }, await ReadAsync(clientB, route, TestContext.Current.CancellationToken));
        }

        foreach (var realm in realms)
        {
            Assert.Equal(1, await ReadEventAsync(eventsA, realm, TestContext.Current.CancellationToken));
            Assert.Equal(2, await ReadEventAsync(eventsB, realm, TestContext.Current.CancellationToken));
        }
    }

    static async Task AppendEventsAsync(FitzEventStore store, IEnumerable<string> realms, int value, CancellationToken ct)
    {
        foreach (var realm in realms)
        {
            var aggregate = Uuid.CreateVersion4();
            var change = new ValueChanged(value);
            change.AttachMetadata(new DomainEventMetadata(Uuid.CreateVersion4(), aggregate, 1, DateTimeOffset.UtcNow));
            await store.AppendAsync(new EventStreamAddress(realm, "accounts", aggregate.ToString()), 0, [change], ct);
        }
    }

    static async Task<int> ReadEventAsync(FitzEventStore store, string realm, CancellationToken ct)
    {
        var events = new List<DomainEvent>();

        await foreach (var record in store.ReadAsync(EventStreamPattern.ForPattern(realm, "accounts"), ct: ct))
            events.Add(record.Event);

        return Assert.IsType<ValueChanged>(Assert.Single(events)).Value;
    }

    static async Task WriteAsync(FitzClient client, IEnumerable<string> routes, byte value, CancellationToken ct)
    {
        foreach (var route in routes)
        {
            await using var transaction = await client.Kv.BeginAsync(route, ct: ct);
            await transaction.PutAsync(new byte[] { 1 }, new byte[] { value }, ct);
            await transaction.CommitAsync(KvDurability.Sync, ct);
        }
    }

    static async Task<byte[]> ReadAsync(FitzClient client, string route, CancellationToken ct)
    {
        await using var transaction = await client.Kv.BeginAsync(route, ct: ct);
        var result = await transaction.GetAsync(new byte[] { 1 }, ct);
        return result switch { KvFound found => found.Value.ToArray(), _ => [] };
    }

    internal static async ValueTask<FitzTestBroker> StartBrokerAsync(CancellationToken ct)
    {
        var name = "portia-test-broker-" + Guid.NewGuid().ToString("N");
        var started = false;

        try
        {
            _ = await DockerAsync(ct, "run", "-d", "--name", name, "-p", "127.0.0.1::4090",
                "-e", "FITZ_ADMIN_AUTH_MODE=open", "-e", "FITZ_AUTH_REQUIRED=false",
                "-e", "FITZ_HTTP_PORT=4090", "-e", "FITZ_STORAGE_MODE=local",
                "-e", "FITZ_STORAGE_PATH=/tmp/fitz", "-e", "FITZ_TCP_ENABLED=false",
                "ghcr.io/cntryl/fitz:latest");
            started = true;
            var binding = (await DockerAsync(ct, "port", name, "4090/tcp")).Trim();
            var port = int.Parse(binding[(binding.LastIndexOf(':') + 1)..], CultureInfo.InvariantCulture);
            var config = new ClientConfig(new Uri($"ws://127.0.0.1:{port}/ws"));
            return new FitzTestBroker(config, async () => { _ = await DockerAsync(CancellationToken.None, "rm", "-f", name); });
        }
        catch
        {
            if (started)
                _ = await DockerAsync(CancellationToken.None, "rm", "-f", name);

            throw;
        }
    }

    static async Task<string> DockerAsync(CancellationToken ct, params string[] arguments)
    {
        var start = new ProcessStartInfo("docker") { RedirectStandardOutput = true, RedirectStandardError = true };

        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);

        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start docker.");
        var stdout = process.StandardOutput.ReadToEndAsync(ct);
        var stderr = process.StandardError.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct);
        var output = await stdout;
        var error = await stderr;

        if (process.ExitCode != 0)
            throw new InvalidOperationException($"Docker {arguments[0]} failed: {error}");

        return output;
    }
}
