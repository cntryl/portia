namespace Cntryl.Portia;

sealed record FitzScheduleWorkerDefinition(string Route) : FitzRoutedWorkerDefinition(Route, ScheduleScheme, 4)
{
    internal const string ScheduleScheme = "schedule";

    internal static FitzScheduleWorkerDefinition For(RequestRouteAttribute route) =>
        new(Format(ScheduleScheme, route, true));

    internal override Func<CancellationToken, Task>? CreateRunner(FitzWorkerHost host)
    {
        if (!Route.Contains('*', StringComparison.Ordinal))
            host.ScheduleStatus?.Register(Route);

        return new RequestNotificationRunner(
            new FitzScheduledRequestConsumer(host.Client.Schedule, host.Serializer, Route, host.Catalog,
                host.Scopes, host.Clock, host.ScheduleLogger, host.ScheduleStatus, host.Admission, host.ScheduleQueueDependency)
            {
                MaintainSubscription = true
            },
            new DependencyInjectionRequestDeliveryScopeFactory(host.Scopes), host.NotificationLogger,
            host.Admission, host.ScheduleStatus, host.Clock).RunAsync;
    }
}
