using System.Collections.Generic;

namespace Cntryl.Portia;

sealed record CassieSchemaRegistration(
    string Name,
    Func<IServiceProvider, CancellationToken, ValueTask>? Initialize,
    string[] Dependencies,
    CassieManagedSchema? Managed = null);

sealed record CassieManagedSchema(long Version, Func<CassieProjectionSchema, CancellationToken, ValueTask> Prepare);

sealed record CassieSchemaRequirement(string Name);

static class CassieSchemaPlan
{
    public static IReadOnlyList<CassieSchemaRegistration> Create(
        IEnumerable<CassieSchemaRegistration> registrations,
        IEnumerable<string> required
    )
    {
        var byName = new Dictionary<string, CassieSchemaRegistration>(StringComparer.Ordinal);

        foreach (var registration in registrations)
        {
            if (!byName.TryAdd(registration.Name, registration))
                throw new InvalidOperationException($"Cassie schema '{registration.Name}' is registered more than once.");
        }

        var state = new Dictionary<string, bool>(StringComparer.Ordinal);
        var ordered = new List<CassieSchemaRegistration>();

        void Visit(string name)
        {
            if (state.TryGetValue(name, out var complete))
            {
                if (!complete)
                    throw new InvalidOperationException($"Cassie schema dependency cycle includes '{name}'.");

                return;
            }

            if (!byName.TryGetValue(name, out var registration))
                throw new InvalidOperationException($"Cassie schema '{name}' is required but not registered.");

            state.Add(name, false);

            foreach (var dependency in registration.Dependencies)
                Visit(dependency);

            state[name] = true;
            ordered.Add(registration);
        }

        foreach (var name in required)
            Visit(name);

        foreach (var name in byName.Keys)
            Visit(name);

        return ordered;
    }
}
