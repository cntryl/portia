using System.Collections.Concurrent;
using System.Globalization;

namespace Cntryl.Portia;

sealed class ScheduleRuntimeStatusRegistry
{
    readonly ConcurrentDictionary<string, ScheduleObservation> _schedules = new(StringComparer.Ordinal);
    readonly ConcurrentDictionary<string, string> _declarations = new(StringComparer.Ordinal);
    readonly Guid _workerObservationId = Guid.NewGuid();

    internal void Register(string route) => _ = Get(route);

    internal void RegisterDeclaration(string route, int ordinal)
    {
        _ = _declarations.TryAdd(route, "declared-" + ordinal.ToString(CultureInfo.InvariantCulture));
        Register(route);
    }

    internal void RecordFiring(string route, string requestName, RequestDeliveryOutcome outcome, DateTimeOffset at)
    {
        string? declaration = null;

        if (!string.IsNullOrWhiteSpace(route))
        {
            Record(route, outcome, at);
            _ = _declarations.TryGetValue(route, out declaration);
        }

        PortiaTelemetry.RecordScheduleFiring(requestName, outcome, declaration ?? "unclassified", at);
    }

    internal void Record(string route, RequestDeliveryOutcome outcome, DateTimeOffset at)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(route);
        Get(route).Record(outcome, at);
    }

    internal ProcessorScheduleStatus? Observe(string route) =>
        _schedules.TryGetValue(route, out var status) ? status.Observe(_workerObservationId) : null;

    internal ProcessorScheduleStatus[] ObserveAll() =>
        _schedules.Values.Select(status => status.Observe(_workerObservationId)).ToArray();

    ScheduleObservation Get(string route)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(route);
        return _schedules.GetOrAdd(route, static _ => new ScheduleObservation());
    }

    sealed class ScheduleObservation
    {
        readonly Lock _sync = new();
        long _completed;
        long _skipped;
        long _lost;
        DateTimeOffset? _lastSuccessAt;
        DateTimeOffset? _lastObservedAt;

        internal void Record(RequestDeliveryOutcome outcome, DateTimeOffset at)
        {
            lock (_sync)
            {
                switch (outcome)
                {
                    case RequestDeliveryOutcome.Completed:
                        _completed++;
                        if (_lastSuccessAt is null || at > _lastSuccessAt)
                            _lastSuccessAt = at;

                        break;
                    case RequestDeliveryOutcome.Skipped:
                        _skipped++;
                        break;
                    case RequestDeliveryOutcome.Lost:
                        _lost++;
                        break;
                    default:
                        throw new ArgumentOutOfRangeException(nameof(outcome), outcome,
                            "Only schedule firing outcomes can be recorded.");
                }

                if (_lastObservedAt is null || at > _lastObservedAt)
                    _lastObservedAt = at;
            }
        }

        internal ProcessorScheduleStatus Observe(Guid workerObservationId)
        {
            lock (_sync)
            {
                return new ProcessorScheduleStatus(_completed, _skipped, _lost, _lastSuccessAt, _lastObservedAt)
                {
                    WorkerObservationId = workerObservationId
                };
            }
        }
    }
}
