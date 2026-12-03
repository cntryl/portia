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
        builder.Services.AddSingleton(new WorkerState(builder.Configuration["ConnectionStrings:Cassie"]));
        builder.Services.AddHostedService<Worker>();
        await builder.Build().RunAsync();
    }
}

/// <summary>Observes the worker's lifetime.</summary>
/// <param name="cassieConnectionString">The configured Cassie connection string.</param>
public sealed class WorkerState(string? cassieConnectionString)
{
    /// <summary>Gets the configured Cassie connection string.</summary>
    public string? CassieConnectionString { get; } = cassieConnectionString;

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
