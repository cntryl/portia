namespace Cntryl.Portia;

static class DomainEventValidation
{
    public static void Validate(DomainEvent ev)
    {
        ArgumentNullException.ThrowIfNull(ev);
        ValidateMetadata(ev.Metadata);
    }

    internal static void ValidateMetadata(DomainEventMetadata metadata)
    {
        if (metadata.EventId == Uuid.Empty || metadata.AggregateId == Uuid.Empty)
            throw new InvalidOperationException("Event and aggregate identities cannot be empty.");

        if (metadata.CorrelationId == Uuid.Empty || metadata.CausationId == Uuid.Empty ||
            metadata.ExecutionId == Uuid.Empty)
        {
            throw new InvalidOperationException("Supplied event attribution identities cannot be empty.");
        }


        if (metadata.ExecutionId is null != metadata.Actor is null)
            throw new InvalidOperationException("Execution identity and actor attribution must be supplied together.");

        if (metadata.Actor is { } actor &&
            (string.IsNullOrWhiteSpace(actor.Subject) || string.IsNullOrWhiteSpace(actor.Issuer)))
        {
            throw new InvalidOperationException("Event actor attribution requires a subject and issuer.");
        }


        if (metadata.OccurredOn.Offset != TimeSpan.Zero)
            throw new InvalidOperationException("Event occurrence time must be UTC.");

        if (!metadata.IsAudit && metadata.AggregateVersion == 0)
            throw new InvalidOperationException("A state-changing event must advance the aggregate version.");
    }

    public static void ValidateBatch(IReadOnlyList<DomainEvent> events)
    {
        if (events.Count == 0)
            return;

        Validate(events[0]);

        if (events.Count == 1)
            return;

        var first = events[0].Metadata;
        var eventIds = new HashSet<Uuid>();
        _ = eventIds.Add(first.EventId);

        for (var index = 1; index < events.Count; index++)
        {
            var ev = events[index];
            Validate(ev);
            var expectedVersion = checked(first.AggregateVersion + (first.IsAudit ? 0 : (ulong)index));

            if (ev.Metadata.AggregateId != first.AggregateId || ev.Metadata.IsAudit != first.IsAudit
                                                             || ev.Metadata.AggregateVersion != expectedVersion)
            {
                throw new InvalidOperationException(
                    "A batch must contain one aggregate's raised events in order or audits at one state version.");
            }


            if (!eventIds.Add(ev.Metadata.EventId))
                throw new InvalidOperationException($"Event ID '{ev.Metadata.EventId}' appears more than once.");
        }
    }
}
