using Microsoft.Extensions.DependencyInjection;

namespace Cntryl.Portia.Testing;

// Committed records carry their stream address. Synthetic events take their address from the
// processor pattern and the resource or aggregate selected by the caller.
sealed class ScenarioHistory
{
    readonly TenantId? _tenant;
    readonly Uuid _defaultAggregate = Uuid.CreateVersion4();
    readonly Dictionary<string, Uuid> _resources = [];
    readonly Dictionary<Uuid, ulong> _versions = [];
    readonly List<(DomainEvent Event, string? Resource, EventStreamAddress? Stream)> _events = [];
    int _started;

    public ScenarioHistory(TenantId? tenant = null)
    {
        if (tenant is { } selected)
            ArgumentException.ThrowIfNullOrWhiteSpace(selected.Value, nameof(tenant));

        _tenant = tenant;
    }

    public void BeginRun()
    {
        if (Interlocked.Exchange(ref _started, 1) != 0)
            throw new InvalidOperationException("A processor scenario can only run once.");
    }

    public void Add(DomainEvent[] events) => AddCore(_defaultAggregate, null, events);

    public void Add(Uuid aggregateId, DomainEvent[] events)
    {
        if (aggregateId == Uuid.Empty)
            throw new ArgumentException("The aggregate ID must be non-empty.", nameof(aggregateId));

        AddCore(aggregateId, null, events, requireMatchingHistory: true);
    }

    public void Add(string resource, DomainEvent[] events)
    {
        // The address applies the segment rules; only the resource is the caller's.
        _ = new EventStreamAddress("scenario", "scenario", resource);

        if (!_resources.TryGetValue(resource, out var aggregateId))
            _resources.Add(resource, aggregateId = Uuid.CreateVersion4());

        AddCore(aggregateId, resource, events);
    }

    public void AddRecords(DomainEventRecord[] records)
    {
        ArgumentNullException.ThrowIfNull(records);

        foreach (var record in records)
        {
            ArgumentNullException.ThrowIfNull(record);
            ArgumentNullException.ThrowIfNull(record.Stream);
            ArgumentNullException.ThrowIfNull(record.Event);
            RememberVersion(record.Event.Metadata);
            _events.Add((record.Event, null, record.Stream));
        }
    }

    void AddCore(Uuid aggregateId, string? resource, DomainEvent[] events, bool requireMatchingHistory = false)
    {
        ArgumentNullException.ThrowIfNull(events);

        foreach (var ev in events)
        {
            ArgumentNullException.ThrowIfNull(ev);

            if (ev.AttachedMetadata is { } metadata)
            {
                if (requireMatchingHistory && (metadata.AggregateId != aggregateId
                                               || metadata.AggregateVersion != checked(_versions.GetValueOrDefault(aggregateId) + 1)))
                {
                    throw new ArgumentException("The seeded event does not match the aggregate and next version in the scenario.",
                        nameof(events));
                }

                RememberVersion(metadata);
            }
            else
            {
                var version = checked(_versions.GetValueOrDefault(aggregateId) + 1);
                _ = DomainEventSeed.Attach(ev, aggregateId, version);
                _versions[aggregateId] = version;
            }

            _events.Add((ev, resource, null));
        }
    }

    void RememberVersion(DomainEventMetadata metadata) =>
        _versions[metadata.AggregateId] = Math.Max(_versions.GetValueOrDefault(metadata.AggregateId), metadata.AggregateVersion);

    public WorkloadIdentity Workload(string name) => new(name,
        _tenant ?? throw new InvalidOperationException($"Processor '{name}' requires an explicit tenant for this scenario."));

    public void Bind(IServiceProvider services, WorkloadRegistration registration)
    {
        var identity = registration.Scope == WorkloadScope.PerTenant
            ? Workload(registration.Name)
            : new WorkloadIdentity(registration.Name);
        services.GetRequiredService<WorkloadContext>().Initialize(identity, registration.Name);
        registration.Descriptor.Bind(services, identity, registration.Name);
    }

    public async ValueTask<InMemoryEventStore> ToStoreAsync(EventStreamPattern pattern, CancellationToken ct)
    {
        var store = new InMemoryEventStore();
        await SeedAsync(store, pattern, ct).ConfigureAwait(false);
        return store;
    }

    public async ValueTask SeedAsync(InMemoryEventStore store, EventStreamPattern pattern, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var history = _events.Select(entry =>
        {
            var stream = entry.Stream ?? new EventStreamAddress(pattern.Realm, pattern.Area ?? "scenario",
                entry.Resource ?? pattern.Resource ?? entry.Event.Metadata.AggregateId.ToString());

            if (!InMemoryEventStore.Matches(stream, pattern))
            {
                throw new InvalidOperationException(
                    $"Events were given on stream resource '{stream.Resource}' at '{stream}', which the pattern '{pattern}' never delivers.");
            }

            return (entry.Event, Stream: stream);
        }).ToArray();

        Dictionary<EventStreamAddress, ulong> positions = [];

        foreach (var (ev, stream) in history)
        {
            var position = positions.GetValueOrDefault(stream);
            await store.AppendAsync(stream, position, [ev], ct).ConfigureAwait(false);
            positions[stream] = position + 1;
        }
    }
}
