using System.Collections.Concurrent;
using Cntryl.Fitz;
using Microsoft.Extensions.Logging;

namespace Cntryl.Portia;

/// <summary>Aggregates every Fitz client metric by instrument name and operation-like attribute.</summary>
/// <remarks>The client's instrument names are not documented, so the harness reports whatever it emits.</remarks>
sealed class FitzRequestMeter : IFitzMeter
{
    static readonly string[] OperationKeys = ["operation", "op", "command", "method", "kind", "type"];
    readonly ConcurrentDictionary<string, long> _counts = new(StringComparer.Ordinal);
    long _reconnects;

    internal long Reconnects => Interlocked.Read(ref _reconnects);

    public void Counter(string name, long value, IReadOnlyDictionary<string, object?>? attributes) =>
        _counts.AddOrUpdate(Key(name, attributes), value, (_, existing) => existing + value);

    // A histogram sample is one observed operation, so its count is the operation rate.
    public void Histogram(string name, double value, IReadOnlyDictionary<string, object?>? attributes) =>
        _counts.AddOrUpdate(Key(name, attributes) + "#samples", 1, (_, existing) => existing + 1);

    public void Gauge(string name, double value, IReadOnlyDictionary<string, object?>? attributes)
    {
    }

    internal void Lifecycle(FitzLifecycleEvent change)
    {
        if ($"{change.Event}".Contains("reconnect", StringComparison.OrdinalIgnoreCase))
            Interlocked.Increment(ref _reconnects);
    }

    internal IReadOnlyDictionary<string, long> Snapshot() => new SortedDictionary<string, long>(_counts, StringComparer.Ordinal);

    internal static IReadOnlyDictionary<string, double> Rates(
        IReadOnlyDictionary<string, long> before,
        IReadOnlyDictionary<string, long> after,
        double seconds
    ) => after.Where(pair => pair.Value != before.GetValueOrDefault(pair.Key))
        .OrderByDescending(pair => pair.Value - before.GetValueOrDefault(pair.Key))
        .Take(20)
        .ToDictionary(pair => pair.Key, pair => Math.Round((pair.Value - before.GetValueOrDefault(pair.Key)) / seconds, 1));

    static string Key(string name, IReadOnlyDictionary<string, object?>? attributes)
    {
        if (attributes is null)
            return name;

        foreach (var key in OperationKeys)
        {
            if (attributes.TryGetValue(key, out var value) && value is not null)
                return $"{name}|{value}";
        }

        return name;
    }
}

/// <summary>Counts logged exceptions by type and the innermost cause, so a run shows why workloads fail.</summary>
sealed class ExceptionCountingLoggerProvider : ILoggerProvider
{
    readonly ConcurrentDictionary<string, long> _counts = new(StringComparer.Ordinal);
    readonly ConcurrentDictionary<string, string> _messages = new(StringComparer.Ordinal);
    long _leaseLosses;

    internal long LeaseLosses => Interlocked.Read(ref _leaseLosses);

    internal IReadOnlyDictionary<string, long> Top(int count) => _counts
        .OrderByDescending(pair => pair.Value).Take(count).ToDictionary(pair => pair.Key, pair => pair.Value);

    /// <summary>The first message seen for each of the most frequent exception kinds.</summary>
    internal IReadOnlyDictionary<string, string> Samples(int count) => _counts
        .OrderByDescending(pair => pair.Value).Take(count)
        .ToDictionary(pair => pair.Key, pair => _messages.GetValueOrDefault(pair.Key) ?? "");

    public ILogger CreateLogger(string categoryName) => new Logger(this);

    public void Dispose()
    {
    }

    sealed class Logger(ExceptionCountingLoggerProvider owner) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        )
        {
            if (exception is null)
                return;

            if (exception is LeaseException { Code: "LEASE_LOST" })
                Interlocked.Increment(ref owner._leaseLosses);

            var inner = exception;

            while (inner.InnerException is not null)
                inner = inner.InnerException;

            var key = inner == exception ? exception.GetType().Name : $"{exception.GetType().Name}<-{inner.GetType().Name}";
            owner._counts.AddOrUpdate(key, 1, (_, existing) => existing + 1);
            _ = owner._messages.TryAdd(key, inner == exception ? exception.Message : $"{exception.Message} <- {inner.Message}");
        }
    }
}

/// <summary>Opens wildcard stream subscriptions on one client until the broker refuses one.</summary>
static class SubscriptionQuotaProbe
{
    internal static async Task<object> MeasureAsync(FitzClient client, int limit, CancellationToken ct)
    {
        await using var held = await HoldAsync(client, limit, ct);
        return held.Result;
    }

    /// <summary>Opens subscriptions and keeps them open until disposed.</summary>
    internal static async Task<Held> HoldAsync(FitzClient client, int limit, CancellationToken ct)
    {
        var run = $"quota-{Guid.NewGuid():N}"[..14];
        var handles = new List<IAsyncDisposable>();
        string? refusal = null;

        try
        {
            for (var index = 0; index < limit; index++)
            {
                try
                {
                    handles.Add(await client.Stream.SubscribeAsync($"stream://{run}-{index}/*/*", ct));
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    refusal = $"{ex.GetType().Name}: {ex.Message}";
                    break;
                }
            }

            return new Held(handles, new { accepted = handles.Count, limitTried = limit, refusal });
        }
        catch
        {
            await new Held(handles, null!).DisposeAsync();
            throw;
        }
    }

    internal sealed class Held(List<IAsyncDisposable> handles, object result) : IAsyncDisposable
    {
        internal object Result { get; } = result;

        public async ValueTask DisposeAsync()
        {
            foreach (var handle in handles)
                await handle.DisposeAsync();
        }
    }
}

/// <summary>Scrapes the broker's Prometheus exposition and reports what changed between two scrapes.</summary>
sealed class BrokerMetrics(Uri endpoint)
{
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(5) };

    internal async Task<Dictionary<string, (string Type, double Value)>> ScrapeAsync(CancellationToken ct)
    {
        var series = new Dictionary<string, (string Type, double Value)>(StringComparer.Ordinal);
        var types = new Dictionary<string, string>(StringComparer.Ordinal);

        try
        {
            foreach (var line in (await Http.GetStringAsync(endpoint, ct)).Split('\n'))
            {
                if (line.StartsWith("# TYPE ", StringComparison.Ordinal) && line.Split(' ') is [_, _, var name, var type])
                {
                    types[name] = type;
                    continue;
                }

                var space = line.LastIndexOf(' ');

                if (line.Length == 0 || line[0] == '#' || space < 1)
                    continue;

                var key = line[..space];
                var family = key.Split('{')[0];

                if (double.TryParse(line[(space + 1)..], System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out var value))
                {
                    series[key] = (types.GetValueOrDefault(family, "gauge"), value);
                }
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            series["scrape_error"] = ("gauge", 1);
        }

        return series;
    }

    /// <summary>Counter rates per second and non-zero gauge values, largest first.</summary>
    internal static object Delta(
        Dictionary<string, (string Type, double Value)> before,
        Dictionary<string, (string Type, double Value)> after,
        double seconds
    ) => new
    {
        counterRatesPerSecond = after
            .Where(pair => pair.Value.Type == "counter" && pair.Value.Value != before.GetValueOrDefault(pair.Key).Value)
            .Select(pair => (pair.Key, Rate: (pair.Value.Value - before.GetValueOrDefault(pair.Key).Value) / seconds))
            .OrderByDescending(pair => pair.Rate).Take(30)
            .ToDictionary(pair => pair.Key, pair => Math.Round(pair.Rate, 2)),
        gauges = after
            .Where(pair => pair.Value.Type == "gauge" && pair.Value.Value != 0
                           && !pair.Key.Contains("_bucket_", StringComparison.Ordinal))
            .OrderBy(pair => pair.Key, StringComparer.Ordinal).Take(40)
            .ToDictionary(pair => pair.Key, pair => pair.Value.Value)
    };
}
