using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Cntryl.Portia.Testing.FixtureWorker;

/// <summary>A worker-only application booted by the xUnit fixture tests.</summary>
public sealed class Program
{
    /// <summary>Runs the application.</summary>
    /// <param name="args">Command-line arguments, including the fixture's settings.</param>
    /// <returns>A task that completes when the application stops.</returns>
    public static async Task Main(string[] args)
    {
        var builder = Host.CreateApplicationBuilder(args);
        builder.Services.AddSingleton(new WorkerState(builder.Configuration["ConnectionStrings:Cassie"],
            builder.Configuration.GetValue<bool>("TestWorker:FailAfterStart")));
        builder.Services.AddHostedService<Worker>();
        await builder.Build().RunAsync();
    }
}

/// <summary>Holds a failing worker until the test asks it to fail.</summary>
public static class FailureTrigger
{
    /// <summary>Gets a task that the test completes to make the worker throw.</summary>
    public static TaskCompletionSource Fail { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
}

/// <summary>Observes the worker's lifetime.</summary>
/// <param name="cassieConnectionString">The configured Cassie connection string.</param>
/// <param name="failAfterStart">Whether the worker throws once it has started.</param>
public sealed class WorkerState(string? cassieConnectionString, bool failAfterStart = false)
{
    /// <summary>Gets the message of the failure thrown after start.</summary>
    public const string FailureMessage = "The test worker failed after it started.";

    /// <summary>Gets the configured Cassie connection string.</summary>
    public string? CassieConnectionString { get; } = cassieConnectionString;

    /// <summary>Gets whether the worker throws once it has started.</summary>
    public bool FailAfterStart { get; } = failAfterStart;

    /// <summary>Gets a task that completes when the worker runs.</summary>
    public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Gets a task that completes when the worker stops.</summary>
    public TaskCompletionSource Stopped { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
}

sealed class Worker(WorkerState state) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        state.Started.TrySetResult();

        if (state.FailAfterStart)
        {
            await FailureTrigger.Fail.Task.WaitAsync(stoppingToken);
            throw new InvalidOperationException(WorkerState.FailureMessage);
        }

        try
        {
            await Task.Delay(Timeout.Infinite, stoppingToken);
        }
        catch (OperationCanceledException)
        {
            state.Stopped.TrySetResult();
        }
    }
}
