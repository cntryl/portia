namespace Cntryl.Portia;

interface IProcessorStatusRequest : IAuthenticatedRequest
{
    string Processor { get; }

    string? Tenant { get; }
}

/// <summary>Reads committed progress, schedule delivery state, and live execution status for one hosted worker.</summary>
/// <param name="Processor">A stable workload name or the exact schedule route being observed.</param>
/// <param name="Tenant">The exact tenant, or null for a global workload.</param>
[Discriminator("portia.processor_status", 1)]
[RequestRoute("*", "*", "*", "status")]
public sealed record GetProcessorStatus(string Processor, string? Tenant = null) : IRequest<ProcessorStatus>, ICallable, IProcessorStatusRequest;

/// <summary>A sampled view of one component's authoritative progress and live execution status.</summary>
/// <param name="Processor">The stable registered workload name.</param>
/// <param name="Kind">The component kind: projector, reactor, bootstrap, or schedule.</param>
/// <param name="Tenant">The exact tenant, or null for a global workload.</param>
/// <param name="Pattern">The bound source stream pattern.</param>
/// <param name="RebuildId">The configured projection generation, or null for live processing.</param>
/// <param name="Progress">Progress sampled from the native checkpoint and source, or null if the checkpoint is unavailable.</param>
/// <param name="SourceError">The source probe failure classification, or null when sampling succeeded.</param>
public sealed record ProcessorStatus(
    string Processor,
    string Kind,
    string? Tenant,
    string Pattern,
    string? RebuildId,
    EventStreamProgress? Progress,
    string? SourceError = null)
{
    /// <summary>Failure classification for the native checkpoint or its configuration.</summary>
    public string? CheckpointError { get; init; }

    /// <summary>Time at which the checkpoint read completed or failed.</summary>
    public DateTimeOffset? CheckpointObservedAt { get; init; }

    /// <summary>Point-in-time evidence of workload ownership.</summary>
    public ProcessorOwnerStatus? Owner { get; init; }

    /// <summary>Observed worker phase and available next step.</summary>
    public ProcessorExecutionStatus? Execution { get; init; }

    /// <summary>Best-effort firing counts and last successful delivery for a schedule route, across delivery modes.</summary>
    public ProcessorScheduleStatus? Schedule { get; init; }
}

/// <summary>In-process accounting for best-effort scheduled request firings.</summary>
/// <param name="CompletedFirings">Successful direct handler returns and confirmed queue handoffs. A handoff counts at queue acceptance, before execution is known.</param>
/// <param name="SkippedFirings">Firings deliberately skipped before dispatch under worker admission pressure.</param>
/// <param name="LostFirings">Observed firings with failed delivery or unconfirmed queue acceptance. An unconfirmed enqueue may still execute.</param>
/// <param name="LastSuccessAt">Time of the most recent successful direct handler return or confirmed queue acceptance.</param>
/// <param name="ObservedAt">Time of the latest firing outcome, or null before any outcomes were observed.</param>
public sealed record ProcessorScheduleStatus(
    long CompletedFirings,
    long SkippedFirings,
    long LostFirings,
    DateTimeOffset? LastSuccessAt,
    DateTimeOffset? ObservedAt)
{
    /// <summary>Identifies the worker process observation that contributed these counts.</summary>
    public Guid WorkerObservationId { get; init; }
}

/// <summary>Point-in-time ownership evidence from a local worker or provider.</summary>
/// <param name="HasOwner">True or false when observed, or null when unavailable.</param>
/// <param name="ObservedAt">Time at which this observation was sampled.</param>
/// <param name="Evidence">The source of the observation.</param>
/// <param name="Error">Failure classification if the source could not be read.</param>
public sealed record ProcessorOwnerStatus(bool? HasOwner, DateTimeOffset ObservedAt, string Evidence, string? Error = null);

/// <summary>A sampled execution state. Long-running work is an observation and may still be progressing.</summary>
/// <param name="Phase">The observed phase of the worker.</param>
/// <param name="Since">When the phase was first observed.</param>
/// <param name="Stage">The processing stage, when known.</param>
/// <param name="Reason">The safe failure classification or reason, when known.</param>
/// <param name="NextAction">The next framework action or required operator step, when known.</param>
/// <param name="RetryAt">The earliest next retry time, when applicable.</param>
/// <param name="Failures">Consecutive failures for the active retry, when known.</param>
/// <param name="AttemptLimit">Configured processor failure attempt limit.</param>
public sealed record ProcessorExecutionStatus(
    string Phase, DateTimeOffset? Since, string? Stage, string? Reason, string? NextAction,
    DateTimeOffset? RetryAt, int? Failures, int AttemptLimit)
{
    /// <summary>Admission observations on the owning worker, empty when unavailable.</summary>
    public IReadOnlyList<ProcessorAdmissionStatus> Admission { get; init; } = [];

    /// <summary>Worker-wide admission target, in-flight pass count, and pressure decision.</summary>
    public ProcessorWorkerAdmissionStatus? WorkerAdmission { get; init; }

    /// <summary>The most recent batch whose checkpoint this worker confirmed during current ownership.</summary>
    public DateTimeOffset? LastProgressAt { get; init; }

    /// <summary>Whether this workload currently holds a local admission permit.</summary>
    public bool HoldsPermit { get; init; }
}

/// <summary>Worker-wide pass admission state at the time processor status was sampled.</summary>
public sealed class ProcessorWorkerAdmissionStatus(
    int target, int maximum, int inFlight, int queued, DateTimeOffset adjustedAt, string reason)
{
    /// <summary>Gets the current worker-wide number of passes permitted to run.</summary>
    public int Target { get; } = target;

    /// <summary>Gets the configured worker-wide concurrency ceiling.</summary>
    public int Maximum { get; } = maximum;

    /// <summary>Gets passes currently running, including passes draining after a reduction.</summary>
    public int InFlight { get; } = inFlight;

    /// <summary>Gets passes waiting for admission.</summary>
    public int Queued { get; } = queued;

    /// <summary>Gets the time of the latest target decision.</summary>
    public DateTimeOffset AdjustedAt { get; } = adjustedAt;

    /// <summary>Gets the safe reason for the current target.</summary>
    public string Reason { get; } = reason;
}

/// <summary>One dependency budget on the worker handling this processor.</summary>
/// <param name="Dependency">Stable shared dependency name.</param>
/// <param name="Target">Current admission target.</param>
/// <param name="Maximum">Worker concurrency ceiling.</param>
/// <param name="InFlight">Active passes, including work draining after a reduction.</param>
/// <param name="Queued">Waiting passes requiring the dependency.</param>
/// <param name="AdjustedAt">Most recent target decision.</param>
/// <param name="Reason">Safe classification of that decision.</param>
public sealed record ProcessorAdmissionStatus(
    string Dependency, int Target, int Maximum, int InFlight, int Queued, DateTimeOffset AdjustedAt,
    string Reason);
