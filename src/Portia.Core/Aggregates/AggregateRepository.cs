namespace Cntryl.Portia;

/// <summary>Hydrates caller-constructed aggregates and persists their events.</summary>
/// <param name="store">The aggregate event store.</param>
sealed class AggregateRepository(IEventStore store) : IAggregateReader, IAggregateWriter
{
    /// <inheritdoc />
    public async ValueTask<TAggregate> HydrateAsync<TAggregate>(TAggregate aggregate, CancellationToken ct = default)
        where TAggregate : Aggregate
    {
        var started = PortiaTelemetry.StartTimestamp();
        using var activity = PortiaTelemetry.StartAggregate("load", typeof(TAggregate).Name);
        var outcome = "fault";
        var eventCount = 0;

        try
        {
            ArgumentNullException.ThrowIfNull(aggregate);
            using var operation = aggregate.BeginOperation();
            ct.ThrowIfCancellationRequested();

            if (aggregate.UncommittedEvents.Count != 0 || aggregate.UncommittedAudits.Count != 0)
            {
                throw new InvalidOperationException("Save pending aggregate changes before hydration.");
            }


            List<DomainEvent>? events = null;
            var position = aggregate.CommittedStreamPosition;

            await foreach (var record in store.ReadAsync(aggregate.Stream, position, ct).ConfigureAwait(false))
            {
                var ev = record.Event;
                DomainEventValidation.Validate(ev);

                if (record.Stream != aggregate.Stream || record.ResourceOffset != position)
                {
                    throw new InvalidOperationException(
                        "Aggregate records must have contiguous physical stream offsets.");
                }


                if (events is null)
                    events = [ev];
                else
                    events.Add(ev);

                eventCount++;
                position = checked(position + 1);
            }


            ct.ThrowIfCancellationRequested();
            aggregate.LoadDuringOperation(events is null ? [] : events, position);
            outcome = "success";
            return aggregate;
        }
        catch (Exception exception)
        {
            outcome = PortiaTelemetry.ExceptionOutcome(exception, ct);
            throw;
        }
        finally
        {
            PortiaTelemetry.FinishAggregate(activity, outcome);
            PortiaTelemetry.AggregateFinished(started, "hydrate", outcome, eventCount);
        }
    }

    /// <inheritdoc />
    public ValueTask SaveAsync<TAggregate>(
        TAggregate aggregate,
        IExecutionContext context,
        CancellationToken ct = default
    )
        where TAggregate : Aggregate
    {
        var trace = System.Diagnostics.Activity.Current;
        var attribution = EventAttribution.FromContext(context, trace?.Id, trace?.TraceStateString);
        return SaveCoreAsync(aggregate, attribution, ct);
    }

    async ValueTask SaveCoreAsync<TAggregate>(TAggregate aggregate, EventAttribution attribution, CancellationToken ct)
        where TAggregate : Aggregate
    {
        var started = PortiaTelemetry.StartTimestamp();
        using var activity = PortiaTelemetry.StartAggregate(
            "append",
            typeof(TAggregate).Name,
            aggregate.CommittedStreamPosition);
        var outcome = "fault";
        var eventCount = 0;

        try
        {
            ArgumentNullException.ThrowIfNull(aggregate);
            using var operation = aggregate.BeginOperation();
            ct.ThrowIfCancellationRequested();

            if (aggregate.UncommittedEvents.Count != 0 && aggregate.UncommittedAudits.Count != 0)
            {
                throw new InvalidOperationException("An aggregate save cannot contain both raised events and audits.");
            }


            if (aggregate.UncommittedEvents.Count == 0 && aggregate.UncommittedAudits.Count == 0)
            {
                outcome = "success";
                return;
            }

            var isAudit = aggregate.UncommittedAudits.Count != 0;
            DomainEvent[] pending = isAudit ? [.. aggregate.UncommittedAudits] : [.. aggregate.UncommittedEvents];
            eventCount = pending.Length;
            DomainEventValidation.ValidateBatch(pending);
            aggregate.PrepareSave(attribution);
            var stream = isAudit ? aggregate.GetAuditSessionStream() : aggregate.Stream;
            var expectedPosition = isAudit ? 0 : aggregate.CommittedStreamPosition;
            await store.AppendAsync(stream, expectedPosition, pending, ct).ConfigureAwait(false);

            foreach (var ev in pending)
            {
                if (ProcessingObservation.IsEnabled)
                {
                    ProcessingObservation.Record("event", stream.ToString(), ev.Metadata.EventId.ToString(),
                        ev.Metadata.ExecutionId?.ToString(), "committed");
                }
            }

            aggregate.Save();
            outcome = "success";
        }
        catch (Exception exception)
        {
            outcome = exception is EventStreamConcurrencyException
                ? "conflict"
                : PortiaTelemetry.ExceptionOutcome(exception, ct);
            throw;
        }
        finally
        {
            PortiaTelemetry.FinishAggregate(activity, outcome);
            PortiaTelemetry.AggregateFinished(started, "save", outcome, eventCount);
        }
    }
}
