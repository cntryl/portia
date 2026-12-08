namespace Cntryl.Portia;

[RequiresPermission("guarded:stream")]
public sealed record GuardedSequence : IStreamRequest<int>;
