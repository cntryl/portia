using global::Xunit;
using Microsoft.Extensions.Logging;

namespace Cntryl.Portia.Testing;

/// <summary>Writes application logs to the output of the test that booted the application.</summary>
sealed class TestOutputLoggerProvider(ITestOutputHelper output) : ILoggerProvider
{
    public ILogger CreateLogger(string categoryName) => new TestOutputLogger(output, categoryName);

    public void Dispose()
    {
    }

    sealed class TestOutputLogger(ITestOutputHelper output, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        )
        {
            var message = $"[{logLevel}] {category}: {formatter(state, exception)}";

            if (exception is not null)
                message += Environment.NewLine + exception;

            try
            {
                output.WriteLine(message);
            }
            catch (InvalidOperationException)
            {
                // The test has finished; late shutdown logs have no output to go to.
            }
        }
    }
}
