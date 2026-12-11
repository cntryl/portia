using System.Runtime.InteropServices;

namespace Cntryl.Portia;

/// <summary>
///     Base type for decisions that enforce business rules and commit state transitions to one stream.
/// </summary>
/// <remarks>
///     Expose methods that name business actions. Raise events to record their outcomes and apply
///     those events to reconstruct the state needed for future decisions. Give each stream identity
///     a business lifecycle that bounds replay.
/// </remarks>
/// <param name="id">The stable identity of the aggregate.</param>
/// <param name="stream">The stream that stores the aggregate's event history.</param>
/// <param name="metadataFactory">
///     Creates metadata for newly raised events, or
///     <see langword="null" /> to use Portia's UUID source and the execution clock, or the system clock outside execution.
/// </param>
public abstract class Aggregate(
    Uuid id,
    EventStreamAddress stream,
    IDomainEventMetadataFactory? metadataFactory = null)
{
    readonly Dictionary<Type, Action<DomainEvent>> _handlers = [];

    // Every event ID this aggregate has attached or replayed, committed or still pending. One
    // set answers both "has this ID been used" for a newly issued event and "was this ID already
    // committed" during replay: an aggregate can only load when it has nothing pending, so the
    // two questions are the same question at the only moment replay asks it.
    readonly HashSet<Uuid> _issuedEventIds = [];

    readonly List<DomainEvent> _uncommittedAudits = [];
    readonly List<DomainEvent> _uncommittedEvents = [];
    EventStreamAddress? _auditSessionStream;
    bool _discarded;
    int _operation;
    Execution? _execution;
    EventAttribution? _saveAttribution;
    bool _savePrepared;

    /// <summary>
    ///     Gets the stable identity of the aggregate.
    /// </summary>
    public Uuid Id { get; } = id != Uuid.Empty
        ? id
        : throw new ArgumentException("An aggregate ID cannot be empty.", nameof(id));

    /// <summary>
    ///     Gets the stream that stores the aggregate's event history.
    /// </summary>
    public EventStreamAddress Stream { get; } = stream ?? throw new ArgumentNullException(nameof(stream));

    /// <summary>
    ///     Gets the number of state-changing events applied to the aggregate.
    /// </summary>
    public ulong Version { get; private set; }

    /// <summary>Gets the next physical offset in the raised-event stream. Audit sessions never advance this OCC position.</summary>
    public ulong CommittedStreamPosition { get; private set; }

    /// <summary>Whether the aggregate has no committed state events. Read after hydration.</summary>
    public bool IsNew { get; private set; } = true;

    internal IReadOnlyList<DomainEvent> UncommittedEvents => _uncommittedEvents;

    internal IReadOnlyList<DomainEvent> UncommittedAudits => _uncommittedAudits;

    internal IDisposable BeginExecution(IExecutionContext context, TimeProvider clock)
    {
        var execution = new Execution(this, context, EventAttribution.FromContext(context), clock);

        if (Interlocked.CompareExchange(ref _execution, execution, null) is not null)
            throw new InvalidOperationException("An execution is already in progress for this aggregate instance.");

        return execution;
    }

    internal EventAttribution GetSaveAttribution(IExecutionContext context) =>
        _execution is { } execution && ReferenceEquals(execution.Context, context)
            ? execution.Attribution : EventAttribution.FromContext(context);

    internal void Load(IReadOnlyList<DomainEvent> committedEvents, ulong? streamPosition = null)
    {
        using var operation = BeginOperation();
        LoadDuringOperation(committedEvents, streamPosition);
    }

    internal void LoadDuringOperation(IReadOnlyList<DomainEvent> committedEvents, ulong? streamPosition = null)
    {
        ArgumentNullException.ThrowIfNull(committedEvents);

        // A repository hands over its own populated list, and a caller most often hands over an
        // array, so both replay straight from their existing storage. Any other collection is
        // copied once rather than teaching replay a second way to walk its input.
        if (committedEvents is List<DomainEvent> list)
        {
            LoadDuringOperation(CollectionsMarshal.AsSpan(list), streamPosition);
            return;
        }

        LoadDuringOperation(
            committedEvents as DomainEvent[] ?? [.. committedEvents], streamPosition);
    }

    void LoadDuringOperation(ReadOnlySpan<DomainEvent> committedEvents, ulong? streamPosition)
    {
        if (_uncommittedEvents.Count != 0 || _uncommittedAudits.Count != 0)
        {
            throw new InvalidOperationException("An aggregate with uncommitted changes cannot load committed events.");
        }


        if (!committedEvents.IsEmpty)
            _ = _issuedEventIds.EnsureCapacity(checked(_issuedEventIds.Count + committedEvents.Length));

        var validated = 0;

        try
        {
            for (; validated < committedEvents.Length; validated++)
            {
                var expectedVersion = checked(Version + (ulong)validated + 1);
                ValidateCommittedEvent(committedEvents[validated], expectedVersion);
            }
        }
        catch
        {
            for (var index = 0; index < validated; index++)
                _ = _issuedEventIds.Remove(committedEvents[index].Metadata.EventId);

            throw;
        }


        for (var index = 0; index < committedEvents.Length; index++)
        {
            try
            {
                Apply(committedEvents[index]);
            }
            catch
            {
                // Apply may already have mutated application state, including custom overrides.
                // Every Apply failure invalidates the instance; validation failures above remain retryable.
                _discarded = true;
                // Validation reserves the whole batch in the permanent set. Release the failed
                // event and everything after it; events already applied stay committed and keep
                // their IDs reserved.

                for (; index < committedEvents.Length; index++)
                    _ = _issuedEventIds.Remove(committedEvents[index].Metadata.EventId);

                throw;
            }

            Version++;
            IsNew = false;
        }

        CommittedStreamPosition = streamPosition ?? checked(CommittedStreamPosition + (ulong)committedEvents.Length);
    }

    /// <summary>
    ///     Registers the handler invoked when an event of type <typeparamref name="TEvent" /> is
    ///     applied — call this from the constructor for every event type the aggregate handles.
    ///     Unlike <c>Projector</c>/<c>Reactor</c>'s interface-driven dispatch, this needs no public
    ///     handler method and no source generator: <paramref name="handler" /> can be a private
    ///     method, and a mismatched signature is still a compile error, from the ordinary generic
    ///     delegate conversion <c>On&lt;TEvent&gt;</c> requires.
    ///     If an event of a type with no exact registration is applied, its base types are checked
    ///     in turn (most-derived first) — a handler registered for a base event type still catches a
    ///     subtype that has no more specific handler of its own.
    /// </summary>
    /// <typeparam name="TEvent">The event type handled.</typeparam>
    /// <param name="handler">Applies the event to the aggregate's mutable state.</param>
    protected void On<TEvent>(Action<TEvent> handler)
        where TEvent : DomainEvent
    {
        ArgumentNullException.ThrowIfNull(handler);

        if (!_handlers.TryAdd(typeof(TEvent), ev => handler((TEvent)ev)))
        {
            throw new InvalidOperationException($"A handler for event type '{typeof(TEvent)}' is already registered.");
        }
    }

    /// <summary>
    ///     Applies an event to the aggregate's mutable state by dispatching to whichever
    ///     <see cref="On{TEvent}" />-registered handler matches — the exact event type first, then
    ///     each base type in turn.
    /// </summary>
    /// <param name="ev">The event to apply.</param>
    protected virtual void Apply(DomainEvent ev)
    {
        ArgumentNullException.ThrowIfNull(ev);

        for (var type = ev.GetType(); type is not null; type = type.BaseType)
        {
            if (_handlers.TryGetValue(type, out var handler))
            {
                handler(ev);
                return;
            }
        }

        throw new InvalidOperationException($"Aggregate does not handle event type '{ev.GetType()}'.");
    }

    /// <summary>
    ///     Applies and records a newly raised state-changing event.
    /// </summary>
    /// <param name="ev">The event to raise.</param>
    protected void RaiseEvent(DomainEvent ev)
    {
        using var operation = BeginOperation();

        if (_savePrepared)
        {
            throw new InvalidOperationException("Resolve the pending save before emitting more events.");
        }


        if (_uncommittedAudits.Count != 0)
        {
            throw new InvalidOperationException("Save pending audits before raising state-changing events.");
        }

        AttachMetadata(ev, checked(Version + 1), false);

        try
        {
            Apply(ev);
        }
        catch
        {
            // A handler that throws may already have changed state, and nothing records what it
            // did, so the instance no longer matches its stream.
            _discarded = true;
            throw;
        }


        _uncommittedEvents.Add(ev);
        Version++;
    }

    /// <summary>
    ///     Records an audit without changing aggregate state.
    /// </summary>
    /// <param name="ev">The audit event to record.</param>
    protected void AuditEvent(DomainEvent ev)
    {
        using var operation = BeginOperation();

        if (_savePrepared)
        {
            throw new InvalidOperationException("Resolve the pending save before emitting more events.");
        }


        if (_uncommittedEvents.Count != 0)
        {
            throw new InvalidOperationException("Save pending state-changing events before recording audits.");
        }

        AttachMetadata(ev, Version, true);
        _uncommittedAudits.Add(ev);
    }

    internal void PrepareSave(EventAttribution attribution)
    {
        if (_savePrepared && _saveAttribution != attribution)
        {
            throw new InvalidOperationException(
                "Retry a pending save with the original execution context; event attribution is frozen.");
        }


        foreach (var ev in _uncommittedEvents.Concat(_uncommittedAudits))
            ev.ValidateAttribution(attribution);

        if (_savePrepared)
        {
            return;
        }


        foreach (var ev in _uncommittedEvents.Concat(_uncommittedAudits))
            ev.StampAttribution(attribution);

        _saveAttribution = attribution;
        _savePrepared = true;
    }

    internal void Save()
    {
        CommittedStreamPosition = checked(CommittedStreamPosition + (ulong)_uncommittedEvents.Count);

        if (_uncommittedEvents.Count != 0)
            IsNew = false;
        // Committed history is not retained: an aggregate may replay a whole stream and be caught
        // up in place for the life of the process, and Version and CommittedStreamPosition already
        // carry everything the framework needs from it. Both lists' IDs entered the issued set when
        // their metadata was attached, so committing them adds nothing there either.

        _uncommittedEvents.Clear();
        _uncommittedAudits.Clear();
        _auditSessionStream = null;
        _savePrepared = false;
        _saveAttribution = null;
    }

    internal EventStreamAddress GetAuditSessionStream() =>
        _auditSessionStream ??= new EventStreamAddress(Stream.Realm, Stream.Area, Uuid.CreateVersion4().ToString());

    // Discarding clears pending records. Raised events already changed in-memory state, so an instance
    // that discarded any no longer matches its stream and refuses every later operation.
    internal void DiscardPending()
    {
        if (_uncommittedEvents.Count == 0 && _uncommittedAudits.Count == 0)
            return;

        _uncommittedEvents.Clear();
        _uncommittedAudits.Clear();
        _auditSessionStream = null;
        _savePrepared = false;
        _saveAttribution = null;
        _discarded = true;
    }

    internal IDisposable BeginOperation()
    {
        if (_discarded)
        {
            throw new InvalidOperationException(
                "This aggregate instance was discarded, so its in-memory state no longer "
                + "matches its stream. Construct a new instance for the next operation.");
        }

        // This guards one aggregate operation at a time, and two different situations trip it:
        // a genuinely concurrent call from another thread, and — far more often — a re-entrant
        // one, where an On<TEvent> handler calls RaiseEvent or AuditEvent while the aggregate is
        // still applying the event that ran it. Naming only concurrency sent readers hunting for
        // a second thread that was never there, so the message names both.
        return Interlocked.CompareExchange(ref _operation, 1, 0) != 0
            ? throw new InvalidOperationException(
                "An aggregate operation is already in progress. Either another thread is using this "
                + "aggregate concurrently, or an event handler raised, audited, or saved while applying "
                + "an event — an On<TEvent> handler may only update state, never emit.")
            : (IDisposable)new Operation(this);
    }

    void AttachMetadata(DomainEvent ev, ulong aggregateVersion, bool isAudit)
    {
        ArgumentNullException.ThrowIfNull(ev);
        var execution = _execution;
        var metadata = metadataFactory is null
            ? SystemDomainEventMetadataFactory.Create(Id, aggregateVersion, execution?.Clock ?? TimeProvider.System)
            : metadataFactory.Create(Id, aggregateVersion)
              ?? throw new InvalidOperationException("The event metadata factory returned null.");

        if (metadata.EventId == Uuid.Empty)
        {
            throw new InvalidOperationException("The event metadata factory returned an empty event ID.");
        }

        // Every issued ID is tracked in one set, so this stays a single lookup no matter how many
        // events one command raises. Scanning the two pending lists made a batch of n events cost
        // O(n squared) for a check a hash set already answers.
        if (_issuedEventIds.Contains(metadata.EventId))
        {
            throw new InvalidOperationException(
                $"The event metadata factory returned event ID '{metadata.EventId}', which this aggregate has already used.");
        }

        if (metadata.AggregateId != Id)
        {
            throw new InvalidOperationException("The event metadata factory returned a different aggregate ID.");
        }

        if (metadata.AggregateVersion != aggregateVersion)
        {
            throw new InvalidOperationException("The event metadata factory returned a different aggregate version.");
        }

        if (metadata.OccurredOn.Offset != TimeSpan.Zero)
        {
            throw new InvalidOperationException("The event metadata factory returned a non-UTC occurrence time.");
        }

        if (metadata.IsAudit != isAudit)
            metadata = metadata with { IsAudit = isAudit };

        if (execution is not null)
        {
            execution.Attribution.Validate(metadata);
            metadata = execution.Attribution.ApplyTo(metadata);
        }

        // An event that already carries metadata refuses it. Reserve the ID only after attachment.
        ev.AttachAggregateMetadata(metadata);
        _ = _issuedEventIds.Add(metadata.EventId);
    }

    void ValidateCommittedEvent(DomainEvent ev, ulong expectedVersion)
    {
        ArgumentNullException.ThrowIfNull(ev);
        var metadata = ev.Metadata;

        if (metadata.IsAudit)
        {
            throw new InvalidOperationException("Aggregate replay accepts only state-changing events.");
        }


        if (metadata.EventId == Uuid.Empty)
        {
            throw new InvalidOperationException("A committed event ID cannot be empty.");
        }

        if (metadata.AggregateId != Id)
        {
            throw new InvalidOperationException(
                "An event's aggregate ID does not match the aggregate it is applied to.");
        }

        if (metadata.AggregateVersion != expectedVersion)
        {
            throw new InvalidOperationException(
                $"Event aggregate version '{metadata.AggregateVersion}' does not match expected version '{expectedVersion}'.");
        }

        if (!_issuedEventIds.Add(metadata.EventId))
        {
            throw new InvalidOperationException($"Event ID '{metadata.EventId}' has already been committed.");
        }
    }

    sealed class Execution(Aggregate aggregate, IExecutionContext context, EventAttribution attribution, TimeProvider clock)
        : IDisposable
    {
        public IExecutionContext Context { get; } = context;
        public EventAttribution Attribution { get; } = attribution;
        public TimeProvider Clock { get; } = clock;

        public void Dispose() => Interlocked.CompareExchange(ref aggregate._execution, null, this);
    }

    sealed class Operation(Aggregate aggregate) : IDisposable
    {
        Aggregate? _aggregate = aggregate;

        public void Dispose()
        {
            var owner = Interlocked.Exchange(ref _aggregate, null);

            if (owner is not null)
            {
                Volatile.Write(ref owner._operation, 0);
            }
        }
    }
}
