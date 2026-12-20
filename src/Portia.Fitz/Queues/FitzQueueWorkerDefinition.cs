namespace Cntryl.Portia;

sealed record FitzQueueWorkerDefinition(string Route, IReadOnlyDictionary<Type, RequestRouteAttribute> ExposedContracts) : FitzRoutedWorkerDefinition(Route, QueueScheme, 3)
{
    internal const string QueueScheme = "queue";

    internal override IReadOnlyCollection<Type> Requirements => RoutedRequiredServices;

    internal override Func<CancellationToken, Task>? CreateRunner(FitzWorkerHost host) =>
        new QueueRunner(
            new FitzRequestQueueConsumer(host.Client.Queue, host.Serializer, Route, host.Catalog,
                timeProvider: host.Clock,
                logger: host.QueueLogger)
            {
                ExposedContracts = ExposedContracts
            },
            new DependencyInjectionQueueDeliveryScopeFactory(host.Scopes), host.QueueRunnerLogger).RunAsync;
}
