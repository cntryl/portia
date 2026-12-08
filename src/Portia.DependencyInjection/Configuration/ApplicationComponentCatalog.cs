using Microsoft.Extensions.DependencyInjection;

namespace Cntryl.Portia;

sealed class ApplicationComponentCatalog
{
    internal Dictionary<string, Action<IServiceCollection>> Workers { get; } = [with(StringComparer.Ordinal)];
    internal Dictionary<Type, WorkloadRegistration> Workloads { get; } = [];
    internal Dictionary<string, Type> WorkloadNames { get; } = [with(StringComparer.Ordinal)];
    internal Dictionary<string, BootstrapRegistration> Bootstraps { get; } = [with(StringComparer.Ordinal)];
    internal Dictionary<string, ProjectionStoreRegistration> ProjectionStores { get; } = [with(StringComparer.Ordinal)];
    internal Dictionary<Type, string> ProjectionPorts { get; } = [];
    internal SortedSet<string> ProjectorStoreNames { get; } = [with(StringComparer.Ordinal)];
    internal Dictionary<string, Type> ProjectorTypes { get; } = [with(StringComparer.Ordinal)];
    internal Dictionary<string, Func<Type, bool>> ProjectorAcceptsStore { get; } = [with(StringComparer.Ordinal)];
    internal HashSet<Type> ComponentDescriptors { get; } = [];
    internal Dictionary<Type, RequestTransportRegistration> Requests { get; } = [];
    internal Dictionary<Type, Type> HandlerRequests { get; } = [];
    internal Dictionary<(Type ScopeType, Type AuthorizerType), AuthorizationStage> Authorizers { get; } = [];
    internal Dictionary<(Type ScopeType, Type BehaviorType), int> Behaviors { get; } = [];
    internal HashSet<(Type ScopeType, Type GuardType)> Guards { get; } = [];
    internal bool WorkersActivated { get; set; }
    internal bool SingleProcessWorkloads { get; set; }
    internal bool AuthorizationRequired { get; set; }
    internal HashSet<Type> AnonymousRequests { get; } = [];
}
