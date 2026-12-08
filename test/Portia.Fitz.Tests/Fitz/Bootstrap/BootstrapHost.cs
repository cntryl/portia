using System.Threading.Channels;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Cntryl.Portia;

/// <summary>Builds hosts that run a bootstrap workload against a probe, for the Fitz fleet integration tests.</summary>
static class BootstrapHost
{
    internal static IHost Build(
        string name,
        StartupProbe probe,
        Action<PortiaBuilder> configure,
        bool activateWorkers = true,
        WorkloadScope scope = WorkloadScope.Global
    )
    {
        var builder = Host.CreateApplicationBuilder();
        _ = builder.Services.AddSingleton(probe);
        var app = builder.Services.AddPortia().AddRequestHandler<StartupHandler>();
        configure(app);
        _ = app.AddBootstrap<StartupBootstrapHandler>(name, scope);

        if (activateWorkers)
            _ = app.AddWorkers();

        return builder.Build();
    }

    internal sealed class BootstrapFailureLog : ILogger<PortiaWorkloadService>
    {
        internal TaskCompletionSource<(string Message, Exception? Exception)> Failure { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool IsEnabled(LogLevel logLevel) => true;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        )
        {
            if (eventId.Name == "BootstrapFailed")
                Failure.TrySetResult((formatter(state, exception), exception));
        }
    }

    internal sealed class StartupProbe
    {
        internal Func<CancellationToken, ValueTask<Result>>? Run { get; set; }
        internal TaskCompletionSource? FinishDisposal { get; init; }
        internal Channel<WorkloadIdentity> Started { get; } = Channel.CreateUnbounded<WorkloadIdentity>();
        internal Channel<StartupBootstrapHandler> Disposals { get; } = Channel.CreateUnbounded<StartupBootstrapHandler>();
        internal TaskCompletionSource<Result> Finish { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Disposed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource DisposalStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool SawSystemActor { get; set; }
    }

    internal sealed record StartupCommand : IRequest;

    internal sealed class StartupBootstrapHandler(StartupProbe probe, IRequestBus requests, WorkloadContext workload)
        : IBootstrapHandler, IAsyncDisposable
    {
        public async ValueTask<Result> HandleAsync(CancellationToken ct)
        {
            probe.Started.Writer.TryWrite(workload.Identity);

            try
            {
                return await requests.SendAsync(new StartupCommand(), RequestActor.System, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                probe.Cancelled.TrySetResult();
                throw;
            }
        }

        public async ValueTask DisposeAsync()
        {
            probe.DisposalStarted.TrySetResult();

            if (probe.FinishDisposal is { } finish)
                await finish.Task.WaitAsync(TestContext.Current.CancellationToken);

            probe.Disposals.Writer.TryWrite(this);
            probe.Disposed.TrySetResult();
        }
    }

    internal sealed class StartupHandler(StartupProbe probe) : IRequestHandler<StartupCommand>
    {
        public async ValueTask<Result> HandleAsync(IRequestContext<StartupCommand> context, CancellationToken ct)
        {
            probe.SawSystemActor = RequestActor.IsSystem(context.Actor);
            return probe.Run is { } run ? await run(ct) : await probe.Finish.Task.WaitAsync(ct);
        }
    }
}
