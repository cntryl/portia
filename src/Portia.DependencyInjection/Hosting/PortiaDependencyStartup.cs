using System.Collections.Concurrent;
using System.IO;
using System.Net.Http;
using System.Net.Sockets;
using System.Net.WebSockets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Cntryl.Portia;

sealed partial class PortiaDependencyStartup(
    IServiceScopeFactory scopes,
    IEnumerable<StartupDependencyRegistration> registrations,
    PortiaStartupValidationRegistry validations,
    IOptions<PortiaStartupOptions> options,
    TimeProvider? timeProvider = null,
    IHostApplicationLifetime? lifetime = null,
    ILogger<PortiaDependencyStartup>? logger = null)
{
    readonly Lock _gate = new();
    readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    readonly Dependency[] _dependencies = Resolve(registrations);
    readonly ConcurrentDictionary<string, string> _pending = new(StringComparer.Ordinal);
    readonly TaskCompletionSource<bool> _admission = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly CancellationToken _stopping = lifetime?.ApplicationStopping ?? CancellationToken.None;
    Task? _startup;
    Task<HealthReport>? _readiness;

    internal bool Requires(string name) => _dependencies.Any(dependency => dependency.Name == name);

    internal bool IsAcceptingWork => _admission.Task.IsCompletedSuccessfully && _admission.Task.Result &&
                                     !_stopping.IsCancellationRequested;

    internal bool IsAcceptingHttpWork => IsAcceptingWork &&
        (lifetime is null || lifetime.ApplicationStarted.IsCancellationRequested);

    internal Task RunOrJoinAsync(CancellationToken ct)
    {
        lock (_gate)
            return _startup ??= Task.Run(() => RunAsync(ct), CancellationToken.None);
    }

    internal async Task<bool> WaitForAdmissionAsync(CancellationToken ct)
    {
        await validations.WaitForEndpointValidationsAsync(ct).ConfigureAwait(false);
        // No dependencies to wait for on hosts composed without infrastructure requirements.
        return !ct.IsCancellationRequested && !_stopping.IsCancellationRequested &&
               ((lifetime is null && _dependencies.Length == 0) || await _admission.Task.WaitAsync(ct).ConfigureAwait(false)) &&
               !ct.IsCancellationRequested && !_stopping.IsCancellationRequested;
    }

    internal HealthReport StartupReport()
    {
        var entries = _pending.ToDictionary(static entry => entry.Key, static entry => Unhealthy(entry.Value),
            StringComparer.Ordinal);

        if (_startup is null)
        {
            foreach (var dependency in _dependencies)
                entries.TryAdd(dependency.Name, Unhealthy("Waiting for the first check."));
        }

        if (entries.Count == 0)
            entries.Add("host", Unhealthy("Completing host startup."));

        return new HealthReport(entries, TimeSpan.Zero);
    }

    internal Task<HealthReport> CheckReadinessAsync(CancellationToken ct)
    {
        lock (_gate)
        {
            if (_readiness is null || _readiness.IsCompleted)
                _readiness = Task.Run(ObserveReadinessAsync, CancellationToken.None);

            return _readiness.WaitAsync(ct);
        }
    }

    async Task<HealthReport> ObserveReadinessAsync()
    {
        var timestamp = _clock.GetTimestamp();
        var checks = _dependencies.Select(async dependency =>
        {
            var result = await AttemptAsync(dependency, CheckAsync, options.Value.CheckTimeout, _stopping)
                .ConfigureAwait(false);
            return KeyValuePair.Create(dependency.Name, result.Status == StartupDependencyStatus.Ready
                ? new HealthReportEntry(HealthStatus.Healthy, null, TimeSpan.Zero, null, null)
                : Unhealthy(result.Reason));
        });
        var reports = await Task.WhenAll(checks).ConfigureAwait(false);
        return new HealthReport(new Dictionary<string, HealthReportEntry>(reports, StringComparer.Ordinal),
            _clock.GetElapsedTime(timestamp));
    }

    async Task RunAsync(CancellationToken ct)
    {
        using var shutdown = CancellationTokenSource.CreateLinkedTokenSource(ct, _stopping);
        var waited = false;

        try
        {
            var settings = options.Value;
            settings.Validate();

            if (_dependencies.Length == 0)
            {
                await validations.WaitForEndpointValidationsAsync(shutdown.Token).ConfigureAwait(false);
                shutdown.Token.ThrowIfCancellationRequested();
                _admission.TrySetResult(true);
                return;
            }

            foreach (var dependency in _dependencies)
                _pending[dependency.Name] = "Waiting for the first check.";


            using var deadline = new CancellationTokenSource(settings.Timeout, _clock);
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token, deadline.Token);

            try
            {
                await validations.WaitForEndpointValidationsAsync(budget.Token).ConfigureAwait(false);
                var delay = 100.0;

                while (true)
                {
                    var ready = await RunPassAsync(_dependencies, CheckAtStartupAsync, settings.CheckTimeout, budget.Token)
                        .ConfigureAwait(false);

                    if (ready)
                    {
                        ready = await RunPassAsync(_dependencies.Where(static item => item.Setup?.PrepareAsync is not null),
                            static (dependency, provider, token) => dependency.Setup!.PrepareAsync!(provider, token),
                            settings.CheckTimeout, budget.Token).ConfigureAwait(false);
                    }

                    if (ready)
                        break;

                    waited = true;

                    if (logger is not null)
                        LogWaiting(logger, DescribePending());

                    var jitter = 0.8 + Random.Shared.NextDouble() * 0.4;
                    await Task.Delay(TimeSpan.FromMilliseconds(Math.Min(2000, delay * jitter)), _clock, budget.Token)
                        .ConfigureAwait(false);
                    delay = Math.Min(2000, delay * 2);
                }


                foreach (var dependency in _dependencies.Where(static item => item.Setup?.InitializeAsync is not null))
                {
                    budget.Token.ThrowIfCancellationRequested();
                    _pending[dependency.Name] = "Initializing provider.";
                    var initialized = await AttemptAsync(dependency, InitializeAsync, settings.Timeout, budget.Token,
                            unexpectedExceptionsTransient: false)
                        .ConfigureAwait(false);
                    budget.Token.ThrowIfCancellationRequested();

                    if (initialized.Status != StartupDependencyStatus.Ready)
                        throw new InvalidOperationException($"Startup dependency '{dependency.Name}' initialization failed: {initialized.Reason}");

                    _pending.TryRemove(dependency.Name, out _);
                }

                shutdown.Token.ThrowIfCancellationRequested();
                budget.Token.ThrowIfCancellationRequested();

                if (waited && logger is not null)
                    LogRecovered(logger);

                _admission.TrySetResult(true);
            }
            catch (OperationCanceledException) when (!shutdown.IsCancellationRequested && deadline.IsCancellationRequested)
            {
                throw new TimeoutException($"Startup dependencies did not become ready within {settings.Timeout}: {DescribePending()}.");
            }
            finally
            {
                await budget.CancelAsync().ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (!shutdown.IsCancellationRequested)
        {
            if (logger is not null)
                LogFailed(logger, ex.Message);

            throw;
        }
        finally
        {
            _admission.TrySetResult(false);
        }
    }

    async Task<bool> RunPassAsync(IEnumerable<Dependency> dependencies, Check check, TimeSpan timeout, CancellationToken ct)
    {
        var attempts = new List<(Dependency Dependency, Task<Observation> Check)>();

        foreach (var dependency in dependencies)
        {
            _pending.TryAdd(dependency.Name, "Checking dependency.");
            attempts.Add((dependency, AttemptAsync(dependency, check, timeout, ct)));
        }


        var allReady = true;

        while (attempts.Count != 0)
        {
            var completed = await Task.WhenAny(attempts.Select(static attempt => attempt.Check)).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            var result = await completed.ConfigureAwait(false);
            var index = attempts.FindIndex(attempt => attempt.Check == completed);
            var dependency = attempts[index].Dependency;
            attempts.RemoveAt(index);

            if (result.Status == StartupDependencyStatus.Ready)
            {
                _pending.TryRemove(dependency.Name, out _);
                continue;
            }

            _pending[dependency.Name] = result.Reason;

            if (result.Status == StartupDependencyStatus.PermanentlyFailed)
                throw new InvalidOperationException($"Startup dependency '{dependency.Name}' failed: {result.Reason}");

            allReady = false;
        }


        return allReady;
    }

    Task<Observation> AttemptAsync(
        Dependency dependency,
        Check check,
        TimeSpan timeout,
        CancellationToken ct,
        bool unexpectedExceptionsTransient = true
    )
    {
        // A deadline releases the waiter. Only the actual operation releases its scope and slot.
        if (dependency.InFlight is { IsCompleted: false })
        {
            return Task.FromResult(new Observation(StartupDependencyStatus.TemporarilyUnavailable,
                "Previous check has not exited."));
        }

        var attempt = new CancellationTokenSource();
        var work = Task.Run(async () =>
        {
            try
            {
                ct.ThrowIfCancellationRequested();
                attempt.Token.ThrowIfCancellationRequested();
                await using var scope = scopes.CreateAsyncScope();
                var status = await check(dependency, scope.ServiceProvider, attempt.Token).ConfigureAwait(false);
                return status switch
                {
                    StartupDependencyStatus.Ready => new Observation(status, "Ready."),
                    StartupDependencyStatus.TemporarilyUnavailable => new Observation(status, "Temporarily unavailable."),
                    StartupDependencyStatus.PermanentlyFailed => new Observation(status, "Reported permanent failure."),
                    _ => new Observation(StartupDependencyStatus.PermanentlyFailed, "Invalid check status.")
                };
            }
            catch (OperationCanceledException) when (attempt.IsCancellationRequested || ct.IsCancellationRequested)
            {
                return new Observation(StartupDependencyStatus.TemporarilyUnavailable, "Canceled.");
            }
            catch (OperationCanceledException) when (unexpectedExceptionsTransient)
            {
                return new Observation(StartupDependencyStatus.TemporarilyUnavailable,
                    "Provider-owned timeout.");
            }
            catch (Exception ex) when (unexpectedExceptionsTransient && IsTransientStartupException(ex))
            {
                return new Observation(StartupDependencyStatus.TemporarilyUnavailable,
                    $"Operation threw {ex.GetType().Name}.");
            }
            catch (Exception ex)
            {
                // Provider error messages can contain credentials or endpoints.
                return new Observation(StartupDependencyStatus.PermanentlyFailed, $"Operation threw {ex.GetType().Name}.");
            }
        }, CancellationToken.None);
        dependency.InFlight = work;
        return ObserveAsync();

        async Task<Observation> ObserveAsync()
        {
            try
            {
                var result = await work.WaitAsync(timeout, _clock, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                return result;
            }
            catch (TimeoutException)
            {
                return new Observation(StartupDependencyStatus.TemporarilyUnavailable, "Check timed out.");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return new Observation(StartupDependencyStatus.TemporarilyUnavailable, "Canceled.");
            }
            finally
            {
                if (work.IsCompleted)
                    attempt.Dispose();
                else
                    _ = CancelAndDisposeAsync(attempt, work);
            }
        }

        static bool IsTransientStartupException(Exception exception) => exception is
            IOException or SocketException or TimeoutException or HttpRequestException or WebSocketException;
    }

    static async Task CancelAndDisposeAsync(CancellationTokenSource attempt, Task work)
    {
        using (attempt)
        {
            try
            {
                await attempt.CancelAsync().ConfigureAwait(false);
            }
            catch (AggregateException)
            {
                // The attempt still owns its scope if a cancellation callback fails.
            }

            await work.ConfigureAwait(false);
        }
    }

    string DescribePending() => string.Join(", ", _pending.OrderBy(static item => item.Key, StringComparer.Ordinal)
        .Select(static item => $"{item.Key} ({item.Value})"));

    static HealthReportEntry Unhealthy(string reason) => new(HealthStatus.Unhealthy, reason, TimeSpan.Zero, null, null);

    static Dependency[] Resolve(IEnumerable<StartupDependencyRegistration> registrations) =>
        [.. registrations.GroupBy(static registration => registration.Name, StringComparer.Ordinal).Select(static group =>
        {
            var defaults = group.FirstOrDefault(static registration => registration.IsDefault);
            var requirement = group.LastOrDefault(static registration => !registration.IsDefault) ?? defaults;
            var setup = defaults?.Setup;

            if (requirement is { IsDefault: false, Setup.InitializeAsync: { } initialize })
            {
                var providerInitialize = setup?.InitializeAsync;
                var combined = providerInitialize is null ? initialize : async (services, ct) =>
                {
                    await providerInitialize(services, ct).ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                    await initialize(services, ct).ConfigureAwait(false);
                };
                setup = (setup ?? new StartupDependencySetup()) with { InitializeAsync = combined };
            }

            return new Dependency(group.Key, requirement?.Resolve, setup);
        }).Where(static dependency => dependency.Resolve is not null)];

    static async ValueTask<StartupDependencyStatus> CheckAtStartupAsync(
        Dependency dependency,
        IServiceProvider services,
        CancellationToken ct
    )
    {
        if (dependency.Setup?.ConnectAsync is { } connect)
        {
            var status = await connect(services, ct).ConfigureAwait(false);

            if (status != StartupDependencyStatus.Ready)
                return status;
        }

        return await CheckAsync(dependency, services, ct).ConfigureAwait(false);
    }

    static ValueTask<StartupDependencyStatus> CheckAsync(Dependency dependency, IServiceProvider services, CancellationToken ct) =>
        dependency.Resolve!(services).CheckAsync(ct);

    static async ValueTask<StartupDependencyStatus> InitializeAsync(
        Dependency dependency,
        IServiceProvider services,
        CancellationToken ct
    )
    {
        await dependency.Setup!.InitializeAsync!(services, ct).ConfigureAwait(false);
        return StartupDependencyStatus.Ready;
    }

    [LoggerMessage(2300, LogLevel.Information, "Waiting for startup dependencies: {Dependencies}")]
    static partial void LogWaiting(ILogger logger, string dependencies);

    [LoggerMessage(2301, LogLevel.Information, "Required startup dependencies are ready")]
    static partial void LogRecovered(ILogger logger);

    [LoggerMessage(2302, LogLevel.Error, "Startup dependencies failed: {Reason}")]
    static partial void LogFailed(ILogger logger, string reason);

    delegate ValueTask<StartupDependencyStatus> Check(Dependency dependency, IServiceProvider services, CancellationToken ct);
    sealed record Observation(StartupDependencyStatus Status, string Reason);
    sealed record Dependency(string Name, Func<IServiceProvider, IStartupDependency>? Resolve, StartupDependencySetup? Setup)
    {
        internal Task? InFlight { get; set; }
    }
}
