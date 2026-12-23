using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Cntryl.Portia;

// What every workload and bootstrap on one worker shares. Status reporting is optional.
sealed record WorkerRuntime(
    IServiceScopeFactory Scopes,
    WorkerAdmission Passes,
    TimeProvider Clock,
    ILogger? Logger,
    IProcessorStatusRpcRegistrar? StatusRpc,
    ProcessorRuntimeStatusRegistry? Status,
    TimeSpan? StallThreshold);
