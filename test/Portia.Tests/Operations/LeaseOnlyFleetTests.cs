using System.Collections.Concurrent;
using System.Net;
using System.Text;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using static Cntryl.Portia.OperationalDurabilityIntegrationTests;

namespace Cntryl.Portia;

/// <summary>Exercises registered coordinators without starting application data consumers.</summary>
[Trait("Category", "DurabilityIntegration")]
public sealed class LeaseOnlyFleetTests
{
    static readonly string[] Permissions = ["lease://fleet/**#read", "lease://fleet/**#write"];

    /// <summary>Even denied data operations are observable on the application and coordination connections.</summary>
    [Theory]
    [InlineData("shared")]
    [InlineData("owned")]
    [InlineData("supplied")]
    public async Task ShouldUseOnlyLeasesGivenRestrictedFleet(string mode)
    {
        // Arrange
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(55));
        var ct = deadline.Token;
        var name = "portia-leases-" + Guid.NewGuid().ToString("N");
        var secret = Guid.NewGuid().ToString("N");
        var token = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Audience = "fitz",
            Expires = DateTime.UtcNow.AddMinutes(3),
            Claims = new Dictionary<string, object>
            {
                ["iss"] = "",
                ["tid"] = "dev",
                ["sub"] = "fleet",
                ["permissions"] = Permissions
            },
            SigningCredentials = new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(secret)),
                SecurityAlgorithms.HmacSha256)
        });
        var image = Environment.GetEnvironmentVariable("FITZ_TEST_IMAGE") ?? "ghcr.io/cntryl/fitz:latest";
        await StartAsync("127.0.0.1::4090");

        try
        {
            var endpoint = IPEndPoint.Parse((await DockerAsync("port", name, "4090/tcp")).Trim());
            var connections = new ConcurrentBag<ConcurrentQueue<int>>();
            var settings = new ClientConfig(new Uri($"ws://{endpoint}/ws"))
            {
                TokenProvider = _ => ValueTask.FromResult(token),
                TransportFactory = config =>
                {
                    var calls = new ConcurrentQueue<int>();
                    connections.Add(calls);
                    return new RecordingTransport(TransportResolver.Resolve(config with { TransportFactory = null }), calls.Enqueue);
                }
            };
            await using var client = new FitzClient(settings);
            await using var dedicated = new FitzClient(settings);
            var options = new FleetRunOptions
            {
                MembershipSelector = "lease://fleet/members/*",
                WorkerId = "first",
                ShardCount = 8,
                LeaseTtl = TimeSpan.FromSeconds(3),
                ReconciliationInterval = TimeSpan.FromMilliseconds(100)
            };
            var services = new ServiceCollection();
            var builder = services.AddPortia();

            if (mode == "owned")
                _ = builder.AddFitz(settings, Configure);
            else
                _ = builder.AddFitz(client, Configure);

            void Configure(PortiaFitzBuilder fitz)
            {
                _ = fitz.DisableRequestWorkers().UseFleet(options).AddProcessorStatusReader();

                if (mode == "supplied")
                    _ = fitz.UseCoordinationClient(dedicated);
            }

            await using var provider = services.BuildServiceProvider();
            var connection = provider.GetRequiredService<FitzApplicationConnection>();
            var coordinator = provider.GetRequiredService<IWorkloadPartitionCoordinator>();
            var owner = provider.GetRequiredService<IProcessorOwnerProbe>();
            var clients = new[] { connection.Client, connection.Coordination }.Distinct().ToArray();
            var workloads = Enumerable.Range(0, 64).Select(index => new WorkloadIdentity($"work{index}")).ToArray();
            var active = new ConcurrentDictionary<WorkloadIdentity, byte>();
            var starts = 0;
            var joined = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var peer = new FitzClient(settings);
            await peer.ConnectWhenReadyAsync(new ConnectWhenReadyOptions(TimeSpan.FromSeconds(10)), ct);
            var peerServices = new ServiceCollection();
            _ = peerServices.AddPortia().AddFitz(peer, fitz =>
                fitz.DisableRequestWorkers().UseFleet(options with { WorkerId = "second" }));
            await using var second = peerServices.BuildServiceProvider();
            var joining = second.GetRequiredService<IWorkloadPartitionCoordinator>();

            foreach (var current in clients)
                await current.ConnectWhenReadyAsync(new ConnectWhenReadyOptions(TimeSpan.FromSeconds(10)), ct);

            // Act
            var controls = new List<Exception?>();

            foreach (var current in clients.Append(peer))
            {
                controls.Add(await Record.ExceptionAsync(() => current.Kv.BeginAsync("kv://fleet/test/key", KvMode.ReadOnly, ct)));
                controls.Add(await Record.ExceptionAsync(() => current.Queue.EnqueueAsync("queue://fleet/test/work", ReadOnlyMemory<byte>.Empty, ct: ct)));
                controls.Add(await Record.ExceptionAsync(() => current.Stream.PeekAsync("stream://fleet/test/events", ct)));
            }

            var controlsByConnection = connections.Select(item => item.ToArray()).Where(calls => calls.Length > 0).ToArray();

            foreach (var queue in connections)
                queue.Clear();

            var run = RunShardsAsync(coordinator, workloads, async (identity, cancel) =>
            {
                _ = Interlocked.Increment(ref starts);
                active[identity] = 0;

                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancel);
                }
                finally
                {
                    _ = active.TryRemove(identity, out _);
                }
            }, ct);
            await WaitForCoverageAsync();
            await Task.Delay(TimeSpan.FromSeconds(4), ct);
            var observed = await owner.ObserveAsync(workloads[0], ct);
            var leases = await connection.Coordination.Lease.ListAsync("lease://fleet/members-shards/*", ct: ct);
            using var leave = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var other = RunShardsAsync(joining, workloads, async (identity, cancel) =>
            {
                _ = joined.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancel);
            }, leave.Token);
            await joined.Task.WaitAsync(ct);
            await leave.CancelAsync();
            await other;
            await WaitForCoverageAsync();
            var beforeRestart = Volatile.Read(ref starts);

            _ = await DockerAsync("rm", "-f", "--volumes", name);
            await StartAsync(endpoint + ":4090");

            while (Volatile.Read(ref starts) < beforeRestart + workloads.Length)
                await Task.Delay(50, ct);

            await WaitForCoverageAsync();
            var recovered = await owner.ObserveAsync(workloads[0], ct);
            await deadline.CancelAsync();
            await run;
            var calls = connections.SelectMany(item => item).ToArray();

            // Assert
            TestContext.Current.TestOutputHelper!.WriteLine(string.Join(", ", calls.GroupBy(call => call)
                .Select(group => $"{group.Key}={group.Count()}")));
            Assert.True(recovered.HasOwner);
            Assert.Empty(active);
            Assert.Equal(clients.Length + 1, controlsByConnection.Length);
            Assert.All(controlsByConnection, frames => Assert.Equal([100, 200, 605], frames));
            Assert.Equal(mode == "shared" ? 1 : 2, clients.Length);
            Assert.All(controls, error => Assert.Contains("permission denied",
                Assert.IsAssignableFrom<FitzException>(error).Message, StringComparison.Ordinal));
            Assert.True(observed.HasOwner);
            Assert.Equal(options.ShardCount, leases.Items.Count);
            Assert.All(leases.Items, item => Assert.True(item.Renewals > 0));
            Assert.Contains(400, calls);
            Assert.Contains(401, calls);
            Assert.Contains(403, calls);
            Assert.All(calls, call => Assert.InRange(call, 400, 499));

            async Task WaitForCoverageAsync()
            {
                while (active.Count != workloads.Length)
                    await Task.Delay(50, ct);
            }
        }
        finally
        {
            _ = await DockerAsync("rm", "-f", "--volumes", name);
        }

        // Each shard callback holds its lease until the shard is lost, as the hosted worker's does.
        static Task RunShardsAsync(
            IWorkloadPartitionCoordinator fleet,
            WorkloadIdentity[] declared,
            Func<WorkloadIdentity, CancellationToken, Task> run,
            CancellationToken token
        ) => fleet.RunPartitionsAsync(() => declared, (shard, ownership) => Task.WhenAll(
            [Task.Delay(Timeout.InfiniteTimeSpan, ownership.Stopping), .. shard().Keys.Select(identity => run(identity, ownership.Stopping))]), token);

        async Task StartAsync(string bind) =>
            _ = await DockerAsync("run", "-d", "--name", name, "-p", bind, "-e", "OTEL_ENABLED=false",
                "-e", "FITZ_ADMIN_AUTH_MODE=open", "-e", "FITZ_AUTH_REQUIRED=true", "-e", "FITZ_ASSUME_EXTERNAL_TLS=true",
                "-e", "FITZ_JWT_HMAC_SECRET=" + secret, "-e", "FITZ_JWT_AUDIENCE=fitz", "-e", "FITZ_ROUTE_FAMILY_MAP=dev=1",
                "-e", "FITZ_TCP_ENABLED=false", "-e", "FITZ_STORAGE_MODE=memory", image);
    }
}
