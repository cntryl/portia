namespace Cntryl.Portia;

[RequiresPermission("telemetry:guarded")]
public sealed record TelemetryGuardedAction : IRequest;
