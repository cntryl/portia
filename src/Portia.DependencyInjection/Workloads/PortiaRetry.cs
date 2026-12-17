using System.Diagnostics.CodeAnalysis;
using System.Runtime.ExceptionServices;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Cntryl.Portia;

/// <summary>Controls how often Portia re-evaluates explicitly retryable application work.</summary>
public sealed class PortiaRetryOptions
{
    /// <summary>Gets the total number of attempts, including the first.</summary>
    public int MaxAttempts { get; init; } = 3;

    /// <summary>Gets the initial backoff ceiling before jitter.</summary>
    public TimeSpan InitialDelay { get; init; } = TimeSpan.FromMilliseconds(250);

    /// <summary>Gets the maximum delay between attempts.</summary>
    public TimeSpan MaxDelay { get; init; } = TimeSpan.FromSeconds(15);
}

/// <summary>Re-evaluates application work that the caller has chosen to make safe to retry.</summary>
/// <remarks>
///     Retries confirmed write contention and explicitly transient unavailable dependencies.
///     An unknown commit requires reconciliation with its original operation identity.
/// </remarks>
public static partial class PortiaRetry
{
    /// <summary>Runs work in a fresh asynchronous DI scope on every attempt.</summary>
    /// <param name="services">The application's service provider.</param>
    /// <param name="work">Work that can be re-evaluated against freshly loaded state.</param>
    /// <param name="options">The attempt and delay limits.</param>
    /// <param name="timeProvider">The clock used for delays. Defaults to the registered clock or the system clock.</param>
    /// <param name="ct">Cancels execution and all delays.</param>
    /// <returns>The last application's result, preserving its original error.</returns>
    [SuppressMessage("ApiDesign", "RS0026", Justification = "The delegated result type selects the overload.")]

    public static ValueTask<Result> RunAsync(
        IServiceProvider services,
        Func<IServiceProvider, CancellationToken, ValueTask<Result>> work,
        PortiaRetryOptions? options = null,
        TimeProvider? timeProvider = null,
        CancellationToken ct = default
    ) => RunCoreAsync(services, work, static result => result.Error, options, timeProvider, ct);

    /// <summary>Runs result-bearing work in a fresh asynchronous DI scope on every attempt.</summary>
    /// <typeparam name="T">The value produced on success.</typeparam>
    /// <param name="services">The application's service provider.</param>
    /// <param name="work">Work that can be re-evaluated against freshly loaded state.</param>
    /// <param name="options">The attempt and delay limits.</param>
    /// <param name="timeProvider">The clock used for delays. Defaults to the registered clock or the system clock.</param>
    /// <param name="ct">Cancels execution and all delays.</param>
    /// <returns>The last application's result, preserving its original error.</returns>
    [SuppressMessage("ApiDesign", "RS0026", Justification = "The delegated result type selects the overload.")]

    public static ValueTask<Result<T>> RunAsync<T>(
        IServiceProvider services,
        Func<IServiceProvider, CancellationToken, ValueTask<Result<T>>> work,
        PortiaRetryOptions? options = null,
        TimeProvider? timeProvider = null,
        CancellationToken ct = default
    ) => RunCoreAsync(services, work, static result => result.Error, options, timeProvider, ct);

    static async ValueTask<T> RunCoreAsync<T>(
        IServiceProvider services,
        Func<IServiceProvider, CancellationToken, ValueTask<T>> work,
        Func<T, RequestError?> getError,
        PortiaRetryOptions? options,
        TimeProvider? timeProvider,
        CancellationToken ct
    )
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(work);
        options ??= new PortiaRetryOptions();
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.MaxAttempts);
        RetryBackoff.Validate(options.InitialDelay, options.MaxDelay);
        var clock = timeProvider ?? services.GetService<TimeProvider>() ?? TimeProvider.System;
        var scopeFactory = services.GetRequiredService<IServiceScopeFactory>();
        var logger = services.GetService<ILoggerFactory>()?.CreateLogger(typeof(PortiaRetry).FullName!);

        for (var attempt = 1; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            string reason;
            var scope = scopeFactory.CreateAsyncScope();
            Exception? operationFailure = null;

            try
            {
                var result = await work(scope.ServiceProvider, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                var error = getError(result);

                if (attempt == options.MaxAttempts || !CanRetry(error))
                    return result;

                reason = error!.Kind.ToString();
            }
            catch (Exception failure)
            {
                operationFailure = failure;

                if (attempt == options.MaxAttempts || RetryReason(failure, services.GetServices<ITransientExceptionClassifier>()) is not { } retryReason)
                    throw;

                reason = retryReason;
            }
            finally
            {
                try
                {
                    await scope.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception cleanup) when (operationFailure is not null)
                {
                    ProcessorFailureException.RecordCleanup(operationFailure, cleanup);
                    ExceptionDispatchInfo.Capture(operationFailure).Throw();
                }
            }

            var delay = RetryBackoff.Delay(options.InitialDelay, options.MaxDelay, attempt);

            if (logger is not null)
                LogRetry(logger, attempt, reason, delay);

            await Task.Delay(delay, clock, ct).ConfigureAwait(false);
        }
    }

    internal static bool CanRetry(RequestError? error) => error is { IsTransient: true, Kind: RequestErrorKind.Unavailable };

    internal static string? RetryReason(
        Exception failure,
        IEnumerable<ITransientExceptionClassifier>? classifiers = null
    ) => failure switch
    {
        _ when FatalFailure.Contains(failure) => null,
        EventStreamConcurrencyException => nameof(EventStreamConcurrencyException),
        ProcessorFailureException { CommitOutcomeUnknown: false, Error: { } error } when CanRetry(error) =>
            error.Kind.ToString(),
        _ => classifiers?.Select(classifier => classifier.Classify(failure))
            .FirstOrDefault(static reason => reason is not null)
    };

    [LoggerMessage(LogLevel.Debug, "Portia retry after attempt {Attempt} failed with {Reason}; waiting {Delay}.")]
    static partial void LogRetry(ILogger logger, int attempt, string reason, TimeSpan delay);
}

interface ITransientExceptionClassifier
{
    string? Classify(Exception exception);
}
