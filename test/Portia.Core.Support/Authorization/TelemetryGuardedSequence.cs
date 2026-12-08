namespace Cntryl.Portia;

[RequiresPermission("telemetry:guarded-stream")]
public sealed record TelemetryGuardedSequence : IStreamRequest<int>;
