using System.Globalization;

namespace Cntryl.Portia;

sealed class ScheduleRuntimeStatusRegistry
{
    const int MaximumDynamicRoutes = 1024;
    readonly Lock _sync = new();
    readonly Dictionary<string, ScheduleObservation> _registered = [with(StringComparer.Ordinal)];
    readonly Dictionary<string, ScheduleObservation> _dynamic = [with(StringComparer.Ordinal)];
    readonly ScheduleObservation _overflow = new();
    readonly Guid _workerObservationId = Guid.NewGuid();

    internal void Register(string route, int? ordinal = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(route);

        lock (_sync)
        {
            if (!_registered.TryGetValue(route, out var status))
            {
                status = _dynamic.Remove(route, out var pending) ? pending : new ScheduleObservation();
                _registered.Add(route, status);
            }

            if (ordinal is { } number)
                status.Declaration ??= "declared-" + number.ToString(CultureInfo.InvariantCulture);
        }
    }

    internal void RecordFiring(string route, string requestName, RequestDeliveryOutcome outcome, DateTimeOffset at)
    {
        var declaration = string.IsNullOrWhiteSpace(route) ? null : Record(route, outcome, at);
        PortiaTelemetry.RecordScheduleFiring(requestName, outcome, declaration ?? "unclassified", at);
    }

    internal string? Record(string route, RequestDeliveryOutcome outcome, DateTimeOffset at)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(route);

        lock (_sync)
        {
            if (!_registered.TryGetValue(route, out var status) && !_dynamic.TryGetValue(route, out status))
            {
                status = _dynamic.Count < MaximumDynamicRoutes ? new ScheduleObservation() : _overflow;

                if (status != _overflow)
                    _dynamic.Add(route, status);
            }

            status.Record(outcome, at);
            return status.Declaration;
        }
    }

    internal ProcessorScheduleStatus? Observe(string route)
    {
        lock (_sync)
            return (_registered.GetValueOrDefault(route) ?? _dynamic.GetValueOrDefault(route))?.Observe(_workerObservationId);
    }

    internal ProcessorScheduleStatus[] ObserveAll()
    {
        lock (_sync)
            return _registered.Values.Concat(_dynamic.Values).Select(status => status.Observe(_workerObservationId)).ToArray();
    }

    internal ProcessorScheduleStatus ObserveOverflow()
    {
        lock (_sync)
            return _overflow.Observe(_workerObservationId);
    }

    sealed class ScheduleObservation
    {
        internal string? Declaration { get; set; }
        long _completed;
        long _skipped;
        long _lost;
        DateTimeOffset? _lastSuccessAt;
        DateTimeOffset? _lastObservedAt;

        internal void Record(RequestDeliveryOutcome outcome, DateTimeOffset at)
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

        internal ProcessorScheduleStatus Observe(Guid workerObservationId)
            => new(_completed, _skipped, _lost, _lastSuccessAt, _lastObservedAt)
            {
                WorkerObservationId = workerObservationId
            };
    }
}
