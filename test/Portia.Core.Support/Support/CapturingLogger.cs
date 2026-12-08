using Microsoft.Extensions.Logging;

namespace Cntryl.Portia;

/// <summary>Records every entry written to it, formatted, so a test can assert what a component logged.</summary>
public class CapturingLogger : ILogger
{
    public List<(LogLevel Level, EventId EventId, string Message, Exception? Exception)> Entries { get; } = [];

    /// <summary>The event id and level of each entry, for tests that assert only which events were logged.</summary>
    public IReadOnlyList<(int EventId, LogLevel Level)> Events =>
        Entries.Select(entry => (entry.EventId.Id, entry.Level)).ToArray();

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(
        LogLevel logLevel,
        EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter
    ) =>
        Entries.Add((logLevel, eventId, formatter(state, exception), exception));
}

/// <summary>A <see cref="CapturingLogger" /> for a component that takes <c>ILogger&lt;T&gt;</c>.</summary>
public sealed class CapturingLogger<T> : CapturingLogger, ILogger<T>;

/// <summary>Accepts every request token and runs the request as the system actor.</summary>
public sealed class AlwaysValidActorValidator : IRequestActorValidator
{
    public ValueTask<Result<System.Security.Claims.ClaimsPrincipal>> ValidateAsync(
        string? token,
        CancellationToken ct = default
    ) =>
        ValueTask.FromResult(Result<System.Security.Claims.ClaimsPrincipal>.Success(RequestActor.System));
}
