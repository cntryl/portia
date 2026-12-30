using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Text.Json;
using Acme.Accounts.Core.Features.Accounts.Repositories;
using Acme.Accounts.Host.Api;
using Acme.Accounts.Host.Worker;
using Cntryl.Portia.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Cntryl.Portia;

static class AccountsBenchmark
{
    static readonly JsonSerializerOptions ArtifactJson = new() { WriteIndented = true };
    static readonly TimeSpan ProbeInterval = TimeSpan.FromMilliseconds(5);

    internal static async Task<int> RunAsync(string provider, string artifact)
    {
        if (provider is not ("Fitz" or "Postgres"))
            throw new ArgumentException("Select Fitz or Postgres.", nameof(provider));

        var smoke = Environment.GetEnvironmentVariable("PORTIA_ACCOUNTS_SMOKE") == "1";
        var share = Environment.GetEnvironmentVariable("PORTIA_ACCOUNTS_SHARE_READS") != "0";
        var conditional = Environment.GetEnvironmentVariable("PORTIA_ACCOUNTS_CONDITIONAL") != "0";
        var revision = Required("PORTIA_ACCOUNTS_REVISION");
        var harnessRevision = Environment.GetEnvironmentVariable("PORTIA_ACCOUNTS_HARNESS") ?? revision;
        var fitzImage = Required("PORTIA_ACCOUNTS_FITZ_IMAGE");
        var postgresImage = provider == "Postgres" ? Required("PORTIA_ACCOUNTS_POSTGRES_IMAGE") : null;
        var tenant = $"accounts-{Guid.NewGuid():N}";
        var settings = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Fitz:Endpoint"] = Required("FITZ_TEST_ENDPOINT"),
            ["Fitz:ApplicationName"] = tenant,
            ["Accounts:Tenant"] = tenant,
            ["Accounts:ProjectionProvider"] = provider,
            ["Accounts:ShareBalanceReads"] = share.ToString(),
            ["Accounts:BalanceConditionalRequests"] = conditional.ToString(),
            ["Logging:LogLevel:Default"] = "None"
        };

        if (provider == "Postgres")
            settings["ConnectionStrings:AccountsProjection"] = Required("PORTIA_ACCOUNTS_POSTGRES");

        // The Accounts snapshot cache can admit four distinct loads. Keep the same offered width
        // for both cache policies so the latency rows measure completed requests under bounded load.
        const int width = 4;
        var rounds = smoke ? 3 : 64;
        var backlog = smoke ? 16 : 512;
        var rows = new List<Row>();
        var options = new PortiaHostOptions { Settings = settings };
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var ct = deadline.Token;
        await using var fixture = new PortiaXunitFixture();
        await using var test = await fixture.CreateTestAsync(ct: ct);
        await using var api = await test.StartWebHostAsync<AccountsApi>("api", options, ct);
        using var meter = new ProviderCounters(Required("PORTIA_ACCOUNTS_FITZ_METRICS"));
        using var http = api.CreateClient();
        var accounts = Enumerable.Range(0, width * rounds)
            .Select(_ => new Account(http, tenant, Uuid.CreateVersion4())).ToArray();
        var absent = Enumerable.Range(0, width * rounds)
            .Select(_ => new Account(http, tenant, Uuid.CreateVersion4())).ToArray();
        var hot = accounts[0];

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(artifact))!);
        var incomplete = artifact + ".incomplete";

        await using (var worker = await test.StartHostAsync<AccountsWorker>("worker", options, ct))
        {
            await PortiaTest.WaitForOutcomeAsync("readiness", async token =>
            {
                using var response = await http.GetAsync("/healthz", token);
                return response.IsSuccessStatusCode;
            }, static ready => ready, ct: ct);
            await Parallel.ForEachAsync(accounts, new ParallelOptions { MaxDegreeOfParallelism = width, CancellationToken = ct },
                async (account, token) =>
                {
                    await account.OpenAsync(token);
                    _ = await account.DepositAsync(Uuid.CreateVersion4(), 1, token);
                });
            await using var scope = api.Services.CreateAsyncScope();
            var observer = scope.ServiceProvider.GetRequiredService<IAccountReadRepository>();
            _ = await PortiaTest.WaitForOutcomeAsync("the seed projection to catch up",
                token => observer.ReadWithFreshnessAsync(new TenantId(tenant), hot.Id, token),
                static result => result.IsSuccess && result.Value.Freshness.Status == ProjectionFreshnessStatus.CaughtUp, ct: ct);
            _ = await hot.WaitForBalanceAsync(1, ct);
        }

        var tag = (await hot.ReadAsync(null, ct)).Tag ?? "\"baseline\"";
        _ = await ReadBatchesAsync(_ => hot, null, roundsToRead: 8);
        _ = await ReadBatchesAsync(index => accounts[index], null, roundsToRead: 8);
        _ = await ReadBatchesAsync(index => absent[index], null, roundsToRead: 8, expected: HttpStatusCode.NotFound);
        _ = await ReadBatchesAsync(_ => hot, tag, roundsToRead: 8);
        await MeasureAsync("hot-key", () => ReadBatchesAsync(_ => hot, null));
        await MeasureAsync("high-cardinality", () => ReadBatchesAsync(index => accounts[index], null));
        await MeasureAsync("cold", () => ReadBatchesAsync(index => absent[index], null, expected: HttpStatusCode.NotFound));
        await MeasureAsync("conditional", () => ReadBatchesAsync(_ => hot, tag));

        var replay = Uuid.CreateVersion4();
        _ = await hot.DepositAsync(replay, 1, ct);

        for (var index = 0; index < width; index++)
            _ = await hot.DepositAsync(replay, 1, ct);

        await MeasureAsync("command-replay", async () =>
        {
            var samples = new RequestSample[rounds * width];

            for (var index = 0; index < samples.Length; index++)
                samples[index] = await hot.DepositAsync(replay, 1, ct);

            return new Observations(samples);
        });

        var expected = new int[width];
        Array.Fill(expected, 1);
        expected[0]++;
        var committed = new long[backlog];

        for (var index = 0; index < backlog; index++)
        {
            var accountIndex = index % (width / 2);
            _ = await accounts[accountIndex].DepositAsync(Uuid.CreateVersion4(), 1, ct);
            committed[index] = Stopwatch.GetTimestamp();
            expected[accountIndex]++;
        }

        await using (await MeasureCatchUpAsync())
            await MeasureAsync("mixed", MeasureMixedAsync);

        await MeasureAsync("command-append", async () =>
        {
            var samples = new RequestSample[backlog];

            for (var index = 0; index < samples.Length; index++)
                samples[index] = await hot.DepositAsync(Uuid.CreateVersion4(), 1, ct);

            return new Observations(samples);
        });

        await SaveAsync(incomplete, complete: true);
        File.Move(incomplete, artifact, overwrite: true);
        return 0;

        async Task<Observations> MeasureMixedAsync()
        {
            var reads = new List<RequestSample>();
            var writes = new List<RequestSample>();
            var visibility = new List<double>();

            for (var round = 0; round < rounds; round++)
            {
                var posts = Enumerable.Range(0, width / 2).Select(async index =>
                {
                    var account = accounts[index];
                    var sample = await account.DepositAsync(Uuid.CreateVersion4(), 1, ct);
                    return (Index: index, Sample: sample, Acknowledged: Stopwatch.GetTimestamp());
                }).ToArray();
                reads.AddRange(await Task.WhenAll(Enumerable.Range(0, width).Select(index => accounts[index].ReadAsync(null, ct))));

                var acknowledged = await Task.WhenAll(posts);
                writes.AddRange(acknowledged.Select(static item => item.Sample));
                visibility.AddRange(await Task.WhenAll(acknowledged.Select(async item =>
                {
                    var balance = await accounts[item.Index].WaitForBalanceAsync(++expected[item.Index], ct);
                    return Stopwatch.GetElapsedTime(item.Acknowledged, balance).TotalMilliseconds;
                })));
            }

            return new Observations([.. reads], [.. writes], [.. visibility]);
        }

        async Task<PortiaTestHost> MeasureCatchUpAsync()
        {
            PortiaTestHost? worker = null;

            try
            {
                await MeasureAsync("stopped-worker-catch-up", async () =>
                {
                    worker = await test.StartHostAsync<AccountsWorker>("worker", options, ct);
                    var verified = await Task.WhenAll(Enumerable.Range(0, width / 2)
                        .Select(index => accounts[index].WaitForBalanceAsync(expected[index], ct)));
                    var visibility = committed.Select((at, index) =>
                        Stopwatch.GetElapsedTime(at, verified[index % (width / 2)]).TotalMilliseconds).ToArray();
                    return new Observations([], VisibilityMilliseconds: visibility, Postings: backlog);
                });
                return worker!;
            }
            catch
            {
                if (worker is not null)
                    await worker.DisposeAsync();

                throw;
            }
        }

        async Task<Observations> ReadBatchesAsync(
            Func<int, Account> select,
            string? ifNoneMatch,
            int? roundsToRead = null,
            HttpStatusCode expected = HttpStatusCode.OK
        )
        {
            var count = Math.Min(roundsToRead ?? rounds, rounds);
            var requests = new List<RequestSample>(count * width);

            for (var round = 0; round < count; round++)
            {
                var start = round * width;
                requests.AddRange(await Task.WhenAll(Enumerable.Range(start, width)
                    .Select(index => select(index).ReadAsync(ifNoneMatch, ct, expected))));
            }

            return new Observations([.. requests]);
        }

        async Task MeasureAsync(string name, Func<Task<Observations>> work)
        {
            var retainedBefore = GC.GetTotalMemory(forceFullCollection: true);
            var before = await meter.CaptureAsync(ct);
            var allocatedBefore = GC.GetTotalAllocatedBytes(precise: true);
            var started = Stopwatch.GetTimestamp();
            var observations = await work();
            var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            var allocated = GC.GetTotalAllocatedBytes(precise: true) - allocatedBefore;
            var after = await meter.CaptureAsync(ct);
            var retained = GC.GetTotalMemory(forceFullCollection: true);
            rows.Add(new Row(name, elapsed, allocated, retained, retained - retainedBefore, after - before, observations));
            await SaveAsync(incomplete, complete: false);
            Console.WriteLine($"{provider} {name} {elapsed:F1} ms");
        }

        Task SaveAsync(string path, bool complete) => File.WriteAllTextAsync(path, JsonSerializer.Serialize(new
        {
            complete,
            provider,
            revision,
            harnessRevision,
            fitzImage,
            postgresImage,
            settings = new { smoke, share, conditional, width, rounds, backlog, fitzProjectionDurability = "Buffered" },
            runtime = RuntimeInformation.FrameworkDescription,
            operatingSystem = RuntimeInformation.OSDescription,
            architecture = RuntimeInformation.ProcessArchitecture.ToString(),
            processors = Environment.ProcessorCount,
            rows
        }, ArtifactJson), ct);
    }

    static string Required(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } value
        ? value : throw new InvalidOperationException($"Set {name} to run the Accounts benchmark.");

    sealed class Account(HttpClient client, string tenant, Uuid account)
    {
        readonly string _route = $"/tenants/{tenant}/accounts/{account}";

        internal Uuid Id => account;

        HttpRequestMessage Request(HttpMethod method, string suffix = "")
        {
            var request = new HttpRequestMessage(method, _route + suffix);
            request.Headers.Add("X-Demo-Tenant", tenant);
            request.Headers.Add("X-Demo-Account", account.ToString());
            return request;
        }

        internal async Task OpenAsync(CancellationToken ct)
        {
            using var request = Request(HttpMethod.Post, "/open");
            using var response = await client.SendAsync(request, ct);
            _ = response.EnsureSuccessStatusCode();
        }

        internal async Task<RequestSample> DepositAsync(Uuid id, decimal amount, CancellationToken ct)
        {
            using var request = Request(HttpMethod.Post, "/deposits");
            request.Content = JsonContent.Create(new { deposit_id = id.ToString(), amount_cents = amount });
            var started = Stopwatch.GetTimestamp();
            using var response = await client.SendAsync(request, ct);
            _ = response.EnsureSuccessStatusCode();
            return new RequestSample(Stopwatch.GetElapsedTime(started).TotalMilliseconds, 0, (int)response.StatusCode);
        }

        internal async Task<RequestSample> ReadAsync(string? tag, CancellationToken ct, HttpStatusCode expected = HttpStatusCode.OK)
        {
            using var request = Request(HttpMethod.Get);

            if (tag is not null)
                request.Headers.IfNoneMatch.ParseAdd(tag);

            var started = Stopwatch.GetTimestamp();
            using var response = await client.SendAsync(request, ct);

            if (response.StatusCode != expected && (tag is null || response.StatusCode != HttpStatusCode.NotModified))
                throw new InvalidOperationException($"Expected {expected} on {_route}, received {response.StatusCode}.");

            var bytes = await response.Content.ReadAsByteArrayAsync(ct);
            return new RequestSample(Stopwatch.GetElapsedTime(started).TotalMilliseconds, bytes.Length,
                (int)response.StatusCode, response.Headers.ETag?.ToString());
        }

        internal async Task<long> WaitForBalanceAsync(decimal expected, CancellationToken ct)
        {
            while (true)
            {
                using var request = Request(HttpMethod.Get);
                using var response = await client.SendAsync(request, ct);

                if (response.StatusCode == HttpStatusCode.OK)
                {
                    var body = await response.Content.ReadFromJsonAsync<JsonElement>(ct);

                    if (body.GetProperty("balance_cents").GetDecimal() == expected)
                        return Stopwatch.GetTimestamp();
                }
                else if (response.StatusCode is not (HttpStatusCode.NotFound or HttpStatusCode.ServiceUnavailable))
                {
                    _ = response.EnsureSuccessStatusCode();
                }

                await Task.Delay(ProbeInterval, ct);
            }
        }
    }

    sealed class ProviderCounters : IDisposable
    {
        readonly ActivityListener _sql;
        readonly MeterListener _cache = new();
        readonly HttpClient _client = new();
        readonly string _metrics;
        readonly ConcurrentDictionary<string, long> _cacheCounts = new(StringComparer.Ordinal);
        long _sqlCalls;

        internal ProviderCounters(string metrics)
        {
            _metrics = metrics;
            _sql = new ActivityListener
            {
                ShouldListenTo = static source => source.Name == "Npgsql",
                Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.PropagationData,
                ActivityStopped = _ => Interlocked.Increment(ref _sqlCalls)
            };
            ActivitySource.AddActivityListener(_sql);
            _cache.InstrumentPublished = static (instrument, listener) =>
            {
                if (instrument.Meter.Name == PortiaTelemetry.SourceName && instrument.Name == "portia.read_cache.operation")
                    listener.EnableMeasurementEvents(instrument);
            };
            _cache.SetMeasurementEventCallback<long>((_, value, tags, _) =>
            {
                foreach (var (name, outcome) in tags)
                {
                    if (name == "portia.operation" && outcome is string operation)
                        _cacheCounts.AddOrUpdate(operation, value, (_, count) => count + value);
                }
            });
            _cache.Start();
        }

        internal async Task<Counts> CaptureAsync(CancellationToken ct)
        {
            var metrics = await _client.GetStringAsync(_metrics, ct);
            var samples = metrics.Split('\n');
            return new Counts(Counter("fitz_kv_requests_total"), Counter("fitz_stream_requests_total"),
                Volatile.Read(ref _sqlCalls), new Dictionary<string, long>(_cacheCounts, StringComparer.Ordinal));

            long Counter(string counter)
            {
                var prefix = counter + " ";
                var sample = samples.FirstOrDefault(line => line.StartsWith(prefix, StringComparison.Ordinal));
                return sample is null ? 0 : long.Parse(sample.AsSpan(prefix.Length), CultureInfo.InvariantCulture);
            }
        }

        public void Dispose()
        {
            _sql.Dispose();
            _cache.Dispose();
            _client.Dispose();
        }
    }

    sealed record Row(string Name, double ElapsedMilliseconds, long AllocatedBytes, long RetainedBytes,
        long RetainedDeltaBytes, Counts Calls, Observations Observations);

    sealed record Observations(RequestSample[] Requests, RequestSample[]? Writes = null,
        double[]? VisibilityMilliseconds = null, int Postings = 0);

    readonly record struct RequestSample(double Milliseconds, int Bytes, int Status, string? Tag = null);

    sealed record Counts(long FitzKv, long FitzStream, long Postgres, Dictionary<string, long> Cache)
    {
        public static Counts operator -(Counts end, Counts start) => new(end.FitzKv - start.FitzKv,
            end.FitzStream - start.FitzStream, end.Postgres - start.Postgres,
            end.Cache.ToDictionary(pair => pair.Key, pair => pair.Value - start.Cache.GetValueOrDefault(pair.Key), StringComparer.Ordinal));
    }
}
