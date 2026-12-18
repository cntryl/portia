using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Cntryl.Portia;

/// <summary>The ambient dependencies a Fitz worker needs to build its runner.</summary>
sealed record FitzWorkerHost(
    FitzClient Client,
    IServiceScopeFactory Scopes,
    IRequestDeserializer Serializer,
    RequestTransportCatalog Catalog,
    TimeProvider Clock,
    WorkerAdmission? Admission,
    ScheduleRuntimeStatusRegistry? ScheduleStatus,
    string ScheduleQueueDependency,
    ILogger<FitzRequestQueueConsumer>? QueueLogger,
    ILogger<FitzNoticeRequestConsumer>? NoticeLogger,
    ILogger<FitzScheduledRequestConsumer>? ScheduleLogger,
    ILogger<QueueRunner>? QueueRunnerLogger,
    ILogger<RequestNotificationRunner>? NotificationLogger);
