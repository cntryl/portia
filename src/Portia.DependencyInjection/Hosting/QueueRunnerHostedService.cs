using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Cntryl.Portia;

// Restarts transport enumeration only. Individual message redelivery belongs to the broker.
sealed class QueueRunnerHostedService(
    QueueRunner runner,
    TimeProvider? timeProvider = null,
    ILogger<QueueRunnerHostedService>? logger = null,
    PortiaDependencyStartup? startup = null) : BackgroundService
{
    readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    readonly QueueRunner _runner = runner ?? throw new ArgumentNullException(nameof(runner));

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (startup is not null && !await startup.WaitForAdmissionAsync(stoppingToken).ConfigureAwait(false))
            return;

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await _runner.RunAsync(stoppingToken).ConfigureAwait(false);

                if (!stoppingToken.IsCancellationRequested)
                {
                    PortiaTelemetry.RecordRunnerFault(nameof(QueueRunner), RunnerFaultStage.Execution, logger: logger);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (ex is TerminalHandlerFailureException or QueueConfigurationException)
            {
                throw;
            }
            catch (Exception ex)
            {
                PortiaTelemetry.RecordRunnerFault(nameof(QueueRunner), RunnerFaultStage.Execution, ex, logger);
            }

            PortiaTelemetry.RecordWorkerRestart(nameof(QueueRunner), "execution");

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(1), _clock, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }
}
