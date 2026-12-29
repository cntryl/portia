using Microsoft.Extensions.Logging;

namespace Cntryl.Portia;

/// <summary>
///     Dispatches one-way request notifications (Fitz notice fanout, a fired Fitz schedule entry) to
///     the request bus, so a command's handler is the same regardless of origin. There is no queueing
///     or redelivery for this transport shape — a failed dispatch is simply lost, not retried.
/// </summary>
public sealed class RequestNotificationRunner
{
    readonly IRequestNotificationConsumer _consumer;
    readonly ILogger<RequestNotificationRunner>? _logger;
    readonly IScheduledRequestAdmission? _scheduleAdmission;
    readonly ScheduleRuntimeStatusRegistry? _scheduleStatus;
    readonly IRequestDeliveryScopeFactory _scopeFactory;
    readonly TimeProvider _clock;

    /// <summary>Creates a runner for one long-lived notification stream.</summary>
    /// <param name="consumer">The long-lived notification consumer.</param>
    /// <param name="scopeFactory">Creates each delivery's application dependencies.</param>
    /// <param name="logger">Reports failed deliveries.</param>
    public RequestNotificationRunner(
        IRequestNotificationConsumer consumer,
        IRequestDeliveryScopeFactory scopeFactory,
        ILogger<RequestNotificationRunner>? logger = null
    )
        : this(consumer, scopeFactory, logger, null, null, null)
    {
    }

    internal RequestNotificationRunner(
        IRequestNotificationConsumer consumer,
        IRequestDeliveryScopeFactory scopeFactory,
        ILogger<RequestNotificationRunner>? logger,
        IScheduledRequestAdmission? scheduleAdmission,
        ScheduleRuntimeStatusRegistry? scheduleStatus = null,
        TimeProvider? timeProvider = null
    )
    {
        _consumer = consumer ?? throw new ArgumentNullException(nameof(consumer));
        _scopeFactory = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
        _logger = logger;
        _scheduleAdmission = scheduleAdmission;
        _scheduleStatus = scheduleStatus;
        _clock = timeProvider ?? TimeProvider.System;
    }

    /// <summary>
    ///     Reads and dispatches requests as they are delivered, until cancellation is requested.
    ///     A failed dispatch does not stop the run; the request is simply lost, matching this
    ///     transport's no-redelivery guarantee. Carried tokens are revalidated; scheduled requests
    ///     instead arrive with an explicitly persisted system identity.
    /// </summary>
    /// <param name="ct">A token that can cancel the operation.</param>
    /// <returns>A task representing the run.</returns>
    public async Task RunAsync(CancellationToken ct = default)
    {
        await foreach (var delivered in _consumer.ReadAsync(ct).WithCancellation(ct).ConfigureAwait(false))
        {
            var requestName = delivered.Name ?? delivered.Request.GetType().Name;
            var transport = delivered.Invocation.TransportName;
            var completed = false;
            var skipped = false;
            var schedulePermit = default(IScheduledRequestPermit);
            var scheduleRoute = (delivered.Invocation as ScheduleInvocation)?.Route;

            using var process = PortiaTelemetry.StartProcess(requestName, delivered.Invocation, delivered.TraceContext);

            try
            {
                if (scheduleRoute is not null && _scheduleAdmission is not null)
                {
                    schedulePermit = await _scheduleAdmission.EnterScheduleAsync(ct).ConfigureAwait(false);

                    if (schedulePermit is null)
                    {
                        skipped = true;
                        continue;
                    }
                }

                await using var scope = await _scopeFactory.CreateAsync(ct).ConfigureAwait(false);

                if (delivered.Actor is
                    // The result's failure category can't change anything at this transport's level
                    // (no ack/redelivery). An unrecognized exception is still caught below.
                    { } actor)
                {
                    if (delivered.Invocation is not ScheduleInvocation || !RequestActor.IsSystem(actor))
                    {
                        throw new InvalidOperationException("Only fired schedules may supply a trusted system actor.");
                    }

                    // Same transport label as the token-carrying branch below, which reads it from
                    // the invocation through RequestDispatch — a fired schedule must not report a
                    // different transport depending on which authentication path delivered it.
                    var trusted = delivered.ToDelivery(scope.TimeProvider);

                    try
                    {
                        var outcome = await scope.Bus.DispatchAsync(delivered.Request,
                            new RequestDispatchContext(actor, trusted.Invocation, trusted.Metadata,
                                trusted.TimeProvider), ct).ConfigureAwait(false);
                        PortiaTelemetry.RecordOutcome(process, outcome.IsSuccess, outcome.Error);
                        completed = outcome.IsSuccess;
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        PortiaTelemetry.RecordCanceled(process);
                        throw;
                    }
                    catch (Exception ex)
                    {
                        PortiaTelemetry.RecordFault(process, ex);
                        throw;
                    }
                }
                else
                {
                    var dispatch = await RequestDispatch.SendInProcessAsync(scope.ActorValidator, scope.Bus,
                        delivered.Request, delivered.ToDelivery(scope.TimeProvider), process, ct).ConfigureAwait(false);
                    completed = dispatch.WasDispatched && dispatch.Outcome.IsSuccess;
                }


                if (!completed)
                {
                    PortiaTelemetry.RecordLostDelivery(requestName, transport, _logger);
                }

                if (completed)
                    schedulePermit?.Succeed();
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                if (!completed)
                    PortiaTelemetry.RecordCanceled(process);

                throw;
            }
            catch (Exception ex) when (completed && !FatalFailure.Contains(ex))
            {
                PortiaTelemetry.RecordRunnerFault(nameof(RequestNotificationRunner), RunnerFaultStage.Cleanup, ex,
                    _logger);
            }
            catch (Exception ex) when (!completed && !ct.IsCancellationRequested)
            {
                // Nothing to abandon or redeliver at this transport's level; a failed dispatch
                // is simply lost. Continue processing later deliveries.
                if (process?.GetTagItem("portia.outcome") is not "fault")
                    PortiaTelemetry.RecordFault(process, ex);

                PortiaTelemetry.RecordRunnerFault(nameof(RequestNotificationRunner), RunnerFaultStage.Execution, ex,
                    _logger, recordException: false);
                schedulePermit?.Fail(ex);
            }
            finally
            {
                schedulePermit?.Dispose();
                PortiaTelemetry.RecordDelivery(requestName, transport,
                    completed ? RequestDeliveryOutcome.Completed : skipped
                        ? RequestDeliveryOutcome.Skipped
                        : RequestDeliveryOutcome.Lost);

                if (scheduleRoute is not null)
                {
                    var outcome = completed ? RequestDeliveryOutcome.Completed : skipped
                        ? RequestDeliveryOutcome.Skipped
                        : RequestDeliveryOutcome.Lost;

                    var now = _clock.GetUtcNow();

                    if (_scheduleStatus is null)
                        PortiaTelemetry.RecordScheduleFiring(requestName, outcome, completedAt: now);
                    else
                        _scheduleStatus.RecordFiring(scheduleRoute, requestName, outcome, now);
                }
            }
        }
    }
}

interface IScheduledRequestAdmission
{
    /// <summary>Admits one firing, or returns null when the worker sheds it.</summary>
    ValueTask<IScheduledRequestPermit?> EnterScheduleAsync(CancellationToken ct);
}

interface IScheduledRequestPermit : IDisposable
{
    void Succeed();

    void Fail(Exception error);
}
