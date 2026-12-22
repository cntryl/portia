namespace Cntryl.Portia;

// A session exists only inside one coordinator ownership callback. All durable changes are fenced
// by that session. Each write reloads the document so concurrent operator approval cannot be lost.
sealed class OperationalSession(
    IOperationalStore store,
    OperationalOptions options,
    TimeProvider clock,
    Action<OperationalJournalWait?>? observeWait = null,
    IOperationalFailureRedactor? redactor = null)
{
    readonly Guid _owner = Guid.NewGuid();
    OperationalTraceBuffer _trace = new(options.MaxTraceEntries);
    OperationalTarget _target = null!;
    OperationalProcessorState _state = null!;
    Guid? _attempt;
    Guid? _repairPlan;
    bool _failureRecorded;
    OperationalJournalWait? _ownershipWait;

    internal OperationalProcessorState State => _state;
    internal OperationalFailureDetail? LatestFailureDetail { get; private set; }

    internal void BeginPass()
    {
        _failureRecorded = false;
        LatestFailureDetail = null;
    }

    internal async ValueTask PassSucceededAsync(CancellationToken ct)
    {
        if (ActivePlan is { Action: RepairActions.Resume } resume)
        {
            await ChangeAsync(state =>
            {
                if (!state.Repairs.Any(r => r.PlanId == resume.Id && r.Status == OperationalRepairStatuses.Running))
                    return state;

                var now = clock.GetUtcNow();

                try
                {
                    _ = PortiaOperations.RequireCurrentPlan(state, resume.Id, now);
                    PortiaOperations.RequireApproval(state, resume.Id, now);
                }
                catch (Exception exception) when (exception is InvalidOperationException or UnauthorizedAccessException)
                {
                    return CompleteRepair(state, OperationalRepairStatuses.Invalidated, null, state.Checkpoint);
                }


                return CompleteRepair(state with
                {
                    Block = null,
                    ConsecutiveFailures = 0,
                    BlockClearance = new OperationalBlockClearance(OperationalBlockClearanceReason.ApprovedResume, _repairPlan)
                },
                    OperationalRepairStatuses.Resumed, null, state.Checkpoint);
            }, ct).ConfigureAwait(false);
            _repairPlan = null;
            return;
        }

        if (_state.ConsecutiveFailures != 0)
            await ChangeAsync(state => state with { ConsecutiveFailures = 0 }, ct).ConfigureAwait(false);
    }

    internal DateTimeOffset? RetryAt
    {
        get
        {
            if (_state.Block is not null || _state.ConsecutiveFailures <= 0 || _state.Attempts.Count == 0 ||
                _state.Attempts[^1] is not
                {
                    Outcome: OperationalAttemptOutcomes.Failed or OperationalAttemptOutcomes.Indeterminate,
                    CompletedAt: { } completed
                } latest || latest.ExpectedCheckpoint != _state.Checkpoint)
            {
                return null;
            }

            var settings = _state.Settings;
            return completed + WorkloadFailureBackoff.Delay(TimeSpan.FromTicks(settings.PollIntervalTicks),
                TimeSpan.FromTicks(settings.MaximumFailureDelayTicks), _state.ConsecutiveFailures);
        }
    }

    internal RepairPlan? ActivePlan => _repairPlan is { } id ? _state.Plans.Single(p => p.Id == id) : null;
    internal IReadOnlyList<OperationalSource>? InterruptedSources { get; private set; }

    // Progress is inside the latest batch, and that batch failed. The journal answers this, so
    // isolation continues after a yield, a restart, or a change of owner.
    internal bool IsIsolating(ProjectionCheckpoint checkpoint)
    {
        // Recovery replays its recorded source set exactly.
        if (ActivePlan is not null || InterruptedSources is { Count: > 0 })
            return false;

        var cursor = checkpoint.Cursor.Value;

        for (var index = _state.Attempts.Count - 1; index >= 0; index--)
        {
            if (_state.Attempts[index] is { Sources.Count: > 1 } batch)
            {
                return batch.Outcome == OperationalAttemptOutcomes.Failed && (batch.ExpectedCheckpoint == cursor
                    || batch.Sources.SkipLast(1).Any(source => source.NextCursor == cursor));
            }
        }

        return false;
    }

    internal void EnsureRecoveryCompleted(ProjectionCheckpoint checkpoint)
    {
        if (InterruptedSources is { Count: > 0 }
            || ActivePlan is { Action: RepairActions.Retry } retry &&
            _state.Repairs.Any(r => r.PlanId == retry.Id && r.Status == OperationalRepairStatuses.Running))
        {
            throw new ProcessorFailureException(_target.Identity, checkpoint, ProcessorFailureStage.Reading,
                error: RequestError.Validation("The original recovery source set is unavailable."));
        }
    }

    internal async ValueTask AcquireAsync(
        OperationalTarget target,
        string kind,
        OperationalProcessingSettings settings,
        ProjectionCheckpoint? checkpoint,
        CancellationToken ct
    )
    {
        try
        {
            while (await TryAcquireAsync(target, kind, settings, checkpoint, ct).ConfigureAwait(false) is { } wait)
            {
                var remaining = wait.NextRetryAt - clock.GetUtcNow();
                await Task.Delay(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero, clock, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            EndOwnershipWait();
        }
    }

    // Hosted dispatch owns the delay so an ownership conflict does not occupy a dispatch slot.
    internal async ValueTask<OperationalJournalWait?> TryAcquireAsync(
        OperationalTarget target,
        string kind,
        OperationalProcessingSettings settings,
        ProjectionCheckpoint? checkpoint,
        CancellationToken ct,
        Func<Func<ValueTask<bool>>, CancellationToken, ValueTask<bool>>? runAttempt = null
    )
    {
        _target = target;
        Func<ValueTask<bool>> attempt = AcquireOnceAsync;

        try
        {
            var next = await TryRequiredAsync("ownership-acquisition",
                runAttempt is null ? attempt : () => runAttempt(attempt, ct), _ownershipWait, ct).ConfigureAwait(false);

            if (next is null)
            {
                EndOwnershipWait();
            }
            else
            {
                _ownershipWait = next;
                observeWait?.Invoke(next);
            }

            return next;
        }
        catch (OperationalJournalSizeException exception)
        {
            EndOwnershipWait();
            throw new OperationalJournalConfigurationException("operational ownership acquisition", exception);
        }
        catch
        {
            EndOwnershipWait();
            throw;
        }

        async ValueTask<bool> AcquireOnceAsync()
        {
            // The hosted caller might have queued for admission since RequiredAsync checked revocation.
            ct.ThrowIfCancellationRequested();
            var prior = await ReadCurrentAsync(ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();

            // A previous exchange may have committed even though the provider lost its response.
            // Keep the recovery sources captured before that exchange.
            if (prior?.OwnerSession == _owner)
            {
                _state = prior;
                return true;
            }

            var cursor = checkpoint is { } loaded ? loaded.Cursor.Value : prior?.Checkpoint;
            var latest = prior is { Attempts.Count: > 0 } ? prior.Attempts[^1] : null;
            InterruptedSources = latest is { Outcome: OperationalAttemptOutcomes.Running or OperationalAttemptOutcomes.Interrupted }
                                 && latest.ExpectedCheckpoint == cursor
                ? latest.Sources
                : null;
            var now = clock.GetUtcNow();
            // Only a durable attempt start permits automatic replay after losing the repair owner.
            var replayInterruptedRepair = InterruptedSources is { Count: > 0 } &&
                                          prior?.Repairs.Any(r => r.Status == OperationalRepairStatuses.Running) == true;
            var next = prior is null
                ? new OperationalProcessorState(target, kind, _owner, 1, cursor, settings,
                    [], null, [], [], [], 0, now)
                : prior with
                {
                    OwnerSession = _owner,
                    Revision = checked(prior.Revision + 1),
                    Settings = settings,
                    Checkpoint = cursor,
                    Attempts = prior.Attempts.Select(a => a.Outcome == OperationalAttemptOutcomes.Running
                        ? a with
                        {
                            Outcome =
                            kind == ProcessorKinds.Projector && checkpoint is { } native &&
                            a.ExpectedCheckpoint != native.Cursor.Value
                                ? OperationalAttemptOutcomes.Indeterminate
                                : OperationalAttemptOutcomes.Interrupted,
                            CompletedAt = now,
                            Coverage = a.Coverage + "; process interrupted before confirmation"
                        }
                        : a).ToArray(),
                    Repairs = prior.Repairs.Select(r =>
                        r.Status is OperationalRepairStatuses.Queued or OperationalRepairStatuses.Running
                            ? r with
                            {
                                Status = r.Status == OperationalRepairStatuses.Running
                                    ? OperationalRepairStatuses.Indeterminate
                                    : OperationalRepairStatuses.Invalidated
                            }
                            : r).ToArray(),
                    BlockClearance = replayInterruptedRepair
                        ? new OperationalBlockClearance(OperationalBlockClearanceReason.InterruptedRepairScheduledForReplay,
                            prior.Repairs.First(r => r.Status == OperationalRepairStatuses.Running).PlanId)
                        : null,
                    Block = replayInterruptedRepair ? null : prior.Block
                };

            next = Retain(next, options, now);

            if (!await CompareExchangeAsync(next, prior, "ownership-acquisition", ct).ConfigureAwait(false))
            {
                return false;
            }

            _state = next;
            return true;
        }
    }

    internal void EndOwnershipWait()
    {
        if (_ownershipWait is null)
            return;

        _ownershipWait = null;
        observeWait?.Invoke(null);
    }

    // Always reload native progress, including after commit acknowledgement or confirmation loss.
    internal async ValueTask<bool> PrepareAsync(ProjectionCheckpoint checkpoint, CancellationToken ct)
    {
        _failureRecorded = false;

        if (InterruptedSources is { Count: > 0 } && _state.Checkpoint != checkpoint.Cursor.Value)
            InterruptedSources = null;

        await ChangeAsync(state =>
        {
            if (state.Checkpoint == checkpoint.Cursor.Value)
                return state;

            var now = clock.GetUtcNow();
            return state with
            {
                Checkpoint = checkpoint.Cursor.Value,
                Attempts = state.Attempts.Select(a =>
                    a.Outcome is OperationalAttemptOutcomes.Running or OperationalAttemptOutcomes.Failed
                        or OperationalAttemptOutcomes.Interrupted
                    && a.ExpectedCheckpoint != checkpoint.Cursor.Value
                        ? a with
                        {
                            Outcome = OperationalAttemptOutcomes.Indeterminate,
                            CompletedAt = a.CompletedAt ?? now,
                            Coverage = a.Coverage + "; authoritative progress differs from historical confirmation"
                        }
                        : a).ToArray(),
                // Native progress supersedes this retry's source set without proving its outcome.
                Repairs = state.Repairs.Select(repair => repair.Status == OperationalRepairStatuses.Running
                                                         && state.Plans.Any(plan => plan.Id == repair.PlanId
                                                             && plan.ExpectedCheckpoint != checkpoint.Cursor.Value)
                    ? repair with { Status = OperationalRepairStatuses.Indeterminate }
                    : repair).ToArray()
            };
        }, ct, retainUnchanged: true).ConfigureAwait(false);

        if (_repairPlan is { } active &&
            !_state.Repairs.Any(r => r.PlanId == active && r.Status == OperationalRepairStatuses.Running))
        {
            _repairPlan = null;
        }

        if (_repairPlan is { } running && !_state.Approvals.Any(a => a.PlanId == running
                                                                     && !a.Revoked && a.ExpiresAt > clock.GetUtcNow()))
        {
            await ChangeAsync(
                    state => CompleteRepair(state, OperationalRepairStatuses.Invalidated, null, state.Checkpoint), ct)
                .ConfigureAwait(false);
            _repairPlan = null;
            return false;
        }

        if (_state.Block is null)
            return RetryAt is not { } eligibleAt || clock.GetUtcNow() >= eligibleAt;


        if (_repairPlan is not null)
            return true;

        var queued = _state.Repairs.FirstOrDefault(r => r.Status == OperationalRepairStatuses.Queued);

        if (queued is null)
            return false;

        RepairPlan? claimed = null;
        await ChangeAsync(state =>
        {
            try
            {
                claimed = PortiaOperations.RequireCurrentPlan(state, queued.PlanId, clock.GetUtcNow());
                PortiaOperations.RequireApproval(state, queued.PlanId, clock.GetUtcNow());
            }
            catch (Exception ex) when (ex is InvalidOperationException or UnauthorizedAccessException)
            {
                return state with
                {
                    Repairs = state.Repairs.Select(r => r.Id == queued.Id
                        ? r with { Status = OperationalRepairStatuses.Invalidated }
                        : r).ToArray()
                };
            }

            return state with
            {
                ConsecutiveFailures = 0,
                Repairs = state.Repairs.Select(r => r.Id == queued.Id
                    ? r with { Status = OperationalRepairStatuses.Running }
                    : r).ToArray()
            };
        }, ct).ConfigureAwait(false);

        if (!_state.Repairs.Any(r => r.Id == queued.Id && r.Status == OperationalRepairStatuses.Running))
            return false;

        _repairPlan = queued.PlanId;
        var failedAttempt = _state.Attempts.Single(a => a.Id == claimed!.FailedAttemptId);

        if (claimed!.Action == RepairActions.Resume && failedAttempt.Outcome is
            OperationalAttemptOutcomes.CommittedCleanupFailed or OperationalAttemptOutcomes.Indeterminate)
        {
            await ChangeAsync(state => CompleteRepair(state with
            {
                Block = null,
                ConsecutiveFailures = 0,
                BlockClearance = new OperationalBlockClearance(OperationalBlockClearanceReason.ApprovedResume, _repairPlan)
            },
                failedAttempt.Outcome == OperationalAttemptOutcomes.Indeterminate
                    ? OperationalRepairStatuses.Indeterminate
                    : OperationalRepairStatuses.Committed,
                failedAttempt.Id, checkpoint.Cursor.Value), ct).ConfigureAwait(false);
            _repairPlan = null;
        }


        return true;
    }

    internal ProjectionRunOptions BoundOptions(ProjectionRunOptions normal)
    {
        var sources = ActivePlan?.Sources ?? InterruptedSources;
        return sources is { Count: > 0 }
            ? normal with { MaxBatchSize = sources.Count, MaxEventsPerPass = sources.Count }
            : normal;
    }

    internal async ValueTask<Guid> BeginAsync(
        IReadOnlyList<DomainEventRecord> records,
        ProjectionCheckpoint checkpoint,
        CancellationToken ct
    )
    {
        var sources = records.Select(OperationalSource.From).ToArray();
        var expected = ActivePlan?.Sources ?? InterruptedSources;

        if (expected is { Count: > 0 } && !expected.SequenceEqual(sources))
        {
            throw new ProcessorFailureException(_target.Identity, checkpoint, ProcessorFailureStage.Handling,
                error: RequestError.Validation("The original recovery source set changed before invocation."));
        }

        var id = Guid.NewGuid();
        var started = clock.GetUtcNow();
        _trace = new OperationalTraceBuffer(options.MaxTraceEntries);
        await ChangeAsync(state =>
        {
            if (_repairPlan is { } planId)
            {
                _ = PortiaOperations.RequireCurrentPlan(state, planId, clock.GetUtcNow());
                PortiaOperations.RequireApproval(state, planId, clock.GetUtcNow());
            }
            else if (state.Block is not null)
            {
                throw new InvalidOperationException("The processor is durably blocked.");
            }

            // A durable start whose acknowledgement was lost is this same pending invocation.
            // Reconfirm it after reloading instead of appending its identity a second time.
            if (state.Attempts.SingleOrDefault(candidate => candidate.Id == id) is { } existing)
            {
                if (existing.OwnerSession != _owner || existing.StartedAt != started
                                                    || existing.Outcome != OperationalAttemptOutcomes.Running ||
                                                    existing.ExpectedCheckpoint != checkpoint.Cursor.Value
                                                    || existing.NextCheckpoint != sources[^1].NextCursor ||
                                                    !existing.Sources.SequenceEqual(sources))
                {
                    throw new InvalidDataException("The persisted attempt start does not match this invocation.");
                }

                return state;
            }

            var attempt = new OperationalAttempt(id, _owner, started, null, OperationalAttemptOutcomes.Running,
                checkpoint.Cursor.Value,
                sources[^1].NextCursor, sources, [],
                "local awaited generated dispatch; opaque dependencies and detached work unknown");
            return state with { Attempts = [.. state.Attempts, attempt] };
        }, ct, "attempt-start").ConfigureAwait(false);
        _attempt = id;
        return id;
    }

    internal IDisposable Observe()
    {
        // Detached children can outlive a handler. Their ambient sink must keep the original
        // buffer, rather than append to the next attempt's evidence.
        var trace = _trace;
        return ProcessingObservation.Capture(trace.Record);
    }

    internal async ValueTask CommitReactionAsync(
        IOperationalReactionCheckpointStore checkpoints,
        ProjectionCheckpoint expected,
        ProjectionCheckpoint next,
        CancellationToken ct
    )
    {
        var id = _attempt ?? throw new InvalidOperationException("A durable attempt start is required.");
        await RequiredAsync("reactor-completion", async () =>
        {
            var state = await ReadOwnedAsync(ct).ConfigureAwait(false);
            // A lost commit acknowledgement is settled by the atomically stored receipt.
            if (state.Attempts.Single(a => a.Id == id).Outcome == OperationalAttemptOutcomes.Committed)
            {
                _state = state;
                return true;
            }

            var completed = OperationalIncidentEvidence.AfterTransition(state, Succeed(state, id, next.Cursor.Value), options);
            var replacement = Retain(completed, options, clock.GetUtcNow(), id) with
            {
                Revision = checked(state.Revision + 1)
            };

            var accepted = await MeasureWriteAsync("reactor-completion", async () =>
                checkpoints is IOwnedOperationalStore owned
                    ? await owned.CommitOwnedAsync(replacement, state, id, expected.Cursor.Value, next.Cursor.Value, ct)
                        .ConfigureAwait(false)
                    : new OperationalWrite(await checkpoints.CommitAsync(replacement, state.Revision, _owner, id,
                        expected.Cursor.Value, next.Cursor.Value, ct).ConfigureAwait(false)), ct).ConfigureAwait(false);

            if (!accepted)
                return false;

            _state = replacement;
            return true;
        }, ct).ConfigureAwait(false);
        _attempt = null;
        _repairPlan = null;
        InterruptedSources = null;
    }

    internal async ValueTask ConfirmProjectionAsync(ProjectionCheckpoint next, CancellationToken ct)
    {
        var id = _attempt ?? throw new InvalidOperationException("A durable attempt start is required.");
        await ChangeAsync(state =>
        {
            // The confirmation and its clearance may already have committed before the response was lost.
            var attempt = state.Attempts.Single(a => a.Id == id);

            if (attempt.Outcome != OperationalAttemptOutcomes.Committed)
                return Succeed(state, id, next.Cursor.Value);

            if (attempt.NextCheckpoint != next.Cursor.Value)
                throw new InvalidDataException("The persisted projector confirmation has a different checkpoint.");

            return state;
        }, ct, "projector-confirmation").ConfigureAwait(false);
        _attempt = null;
        _repairPlan = null;
        InterruptedSources = null;
    }

    internal async ValueTask RecordFailureAsync(
        Exception exception,
        ProjectionCheckpoint? committed,
        CancellationToken ct,
        bool outcomeUnknown = false,
        bool isolate = false
    )
    {
        if (_failureRecorded)
            return;

        var diagnostic = exception as ProcessorFailureException;
        var id = _attempt ?? Guid.NewGuid();
        var sizeRefusal = exception as OperationalJournalSizeException
                          ?? diagnostic?.InnerException as OperationalJournalSizeException;

        try
        {
            try
            {
                await PersistAsync(sizeRefusal).ConfigureAwait(false);
            }
            catch (OperationalJournalSizeException refusal) when (sizeRefusal is null)
            {
                await PersistAsync(refusal).ConfigureAwait(false);
            }
        }
        catch (OperationalJournalSizeException refusal)
        {
            throw new OperationalJournalConfigurationException("recording the compact operational block", refusal);
        }

        _attempt = null;
        // An isolated batch ends its pass normally, so that pass can still record another failure.
        _failureRecorded = !isolate;

        if (isolate)
            InterruptedSources = null;

        async ValueTask PersistAsync(OperationalJournalSizeException? refusal)
        {
            var compact = refusal is not null;
            var detail = OperationalFailureDetail.Capture(refusal ?? exception, compact ? null : redactor);
            LatestFailureDetail = detail;

            await ChangeAsync(state =>
            {
                // Runner completion is recorded once, even after acknowledgement loss.
                if (state.Attempts.Any(a => a.Id == id && a.Outcome != OperationalAttemptOutcomes.Running))
                    return state;

                var now = clock.GetUtcNow();
                var prior = state.Attempts.SingleOrDefault(a => a.Id == id)
                            ?? new OperationalAttempt(id, _owner, now, null, OperationalAttemptOutcomes.Running,
                                state.Checkpoint, null,
                                ActivePlan?.Sources ?? InterruptedSources ?? [], [], "no handler invocation recorded");
                var transient = !compact && (diagnostic?.IsTransient ?? !FatalFailure.Contains(exception));
                // Isolation finds the failing event. That event's own attempts use the retry budget.
                var failures = isolate ? state.ConsecutiveFailures : checked(state.ConsecutiveFailures + 1);
                var terminal = !isolate && (committed is not null || !transient
                                                                  || failures >= state.Settings.FailureAttemptLimit);
                var attempt = prior with
                {
                    CompletedAt = now,
                    Outcome = outcomeUnknown
                        ? OperationalAttemptOutcomes.Indeterminate
                        : committed is null
                            ? OperationalAttemptOutcomes.Failed
                            : OperationalAttemptOutcomes.CommittedCleanupFailed,
                    Trace = compact || _attempt is null ? [] : TraceSnapshot(),
                    Coverage = compact ? "optional diagnostics omitted" : _attempt is null ? prior.Coverage : Coverage(prior),
                    FailureStage = diagnostic?.Stage.ToString() ?? "Pass",
                    FailureKind = compact ? OperationalJournalSizeException.Reason
                        : outcomeUnknown ? "commit_outcome_unknown" : diagnostic?.Error?.Kind.ToString() ?? exception.GetType().Name,
                    IsTransient = transient,
                    FailureDetail = compact ? null : detail,
                    NextCheckpoint = committed?.Cursor.Value ?? prior.NextCheckpoint
                };
                var next = state with
                {
                    Checkpoint = committed?.Cursor.Value ?? state.Checkpoint,
                    ConsecutiveFailures = failures,
                    Attempts = [.. state.Attempts.Where(a => a.Id != id), attempt],
                    Block = terminal ? new OperationalBlock(id, checked(state.Revision + 1)) : state.Block,
                    BlockClearance = terminal && state.Block is not null
                        ? new OperationalBlockClearance(OperationalBlockClearanceReason.Superseded, _repairPlan)
                        : null
                };
                return terminal
                    ? CompleteRepair(next,
                        outcomeUnknown ? OperationalRepairStatuses.Indeterminate :
                        committed is null ? OperationalRepairStatuses.Failed : OperationalRepairStatuses.Committed,
                        id, committed?.Cursor.Value)
                    : next;
            }, ct, "failure-recording").ConfigureAwait(false);
        }
    }

    OperationalProcessorState Succeed(OperationalProcessorState state, Guid id, string? checkpoint)
        => InvalidateObsoleteQueuedRepairs(CompleteRepair(state with
        {
            Checkpoint = checkpoint,
            ConsecutiveFailures = _repairPlan is null ? state.ConsecutiveFailures : 0,
            Block = null,
            BlockClearance = state.Block is null ? null : new OperationalBlockClearance(
                ActivePlan?.Action == RepairActions.Resume
                    ? OperationalBlockClearanceReason.ApprovedResume
                    : OperationalBlockClearanceReason.ConfirmedRepair, _repairPlan),
            Attempts = state.Attempts.Select(a => a.Id == id
                ? a with
                {
                    Outcome = OperationalAttemptOutcomes.Committed,
                    CompletedAt = clock.GetUtcNow(),
                    NextCheckpoint = checkpoint,
                    Trace = TraceSnapshot(),
                    Coverage = Coverage(a)
                }
                : a).ToArray()
        }, OperationalRepairStatuses.Committed, id, checkpoint));

    OperationalProcessorState CompleteRepair(
        OperationalProcessorState state,
        string status,
        Guid? attempt,
        string? checkpoint
    )
        => _repairPlan is not { } id
            ? state
            : state with
            {
                Repairs = state.Repairs.Select(r => r.PlanId == id
                    ? r with { Status = status, AttemptId = attempt, Checkpoint = checkpoint }
                    : r).ToArray()
            };

    OperationalProcessorState InvalidateObsoleteQueuedRepairs(OperationalProcessorState state)
    {
        OperationalRepair[]? repairs = null;

        for (var index = 0; index < state.Repairs.Count; index++)
        {
            var repair = state.Repairs[index];

            if (repair.Status != OperationalRepairStatuses.Queued)
                continue;

            try
            {
                _ = PortiaOperations.RequireCurrentPlan(state, repair.PlanId, clock.GetUtcNow());
            }
            catch (Exception exception) when (exception is InvalidOperationException or KeyNotFoundException)
            {
                // Queued work has not started. Its exact plan becoming stale settles it without
                // changing the outcome of a running or indeterminate repair, or clearing a block.
                repairs ??= [.. state.Repairs];
                repairs[index] = repair with { Status = OperationalRepairStatuses.Invalidated };
            }
        }


        return repairs is null ? state : state with { Repairs = repairs };
    }

    OperationalTraceEntry[] TraceSnapshot() => _trace.Snapshot();

    string Coverage(OperationalAttempt attempt) =>
        attempt.Coverage + (_trace.Limited ? "; trace limit reached" : string.Empty);

    async ValueTask<OperationalProcessorState> ReadOwnedAsync(CancellationToken ct)
    {
        var state = await ReadCurrentAsync(ct).ConfigureAwait(false);

        if (state?.OwnerSession != _owner)
            throw new OperationalOwnershipException();

        return state;
    }

    ValueTask<OperationalProcessorState?> ReadCurrentAsync(CancellationToken ct) =>
        store is IOwnedOperationalStore owned ? owned.ReadCurrentAsync(_target, _state, ct) : store.ReadAsync(_target, ct);

    ValueTask<bool> CompareExchangeAsync(
        OperationalProcessorState replacement,
        OperationalProcessorState? expected,
        string transition,
        CancellationToken ct
    ) => MeasureWriteAsync(transition, async () => store is IOwnedOperationalStore owned
        ? await owned.CompareExchangeOwnedAsync(replacement, expected, ct).ConfigureAwait(false)
        : new OperationalWrite(await store.CompareExchangeAsync(replacement, expected?.Revision ?? 0,
            expected?.OwnerSession ?? Guid.Empty, ct).ConfigureAwait(false)), ct);

    async ValueTask<bool> MeasureWriteAsync(
        string transition,
        Func<ValueTask<OperationalWrite>> write,
        CancellationToken ct
    )
    {
        var started = PortiaTelemetry.StartTimestamp();
        var outcome = "fault";
        long? bytes = null;

        try
        {
            var result = await write().ConfigureAwait(false);
            outcome = result.Accepted ? "success" : "conflict";
            bytes = result.Bytes;
            return result.Accepted;
        }
        catch (Exception exception)
        {
            outcome = PortiaTelemetry.ExceptionOutcome(exception, ct);
            throw;
        }
        finally
        {
            PortiaTelemetry.JournalWriteFinished(started, _target.Processor, transition, outcome, bytes);
        }
    }

    async ValueTask ChangeAsync(
        Func<OperationalProcessorState, OperationalProcessorState> change,
        CancellationToken ct,
        string transition = "journal-transition",
        bool retainUnchanged = false
    )
    {
        await RequiredAsync(transition, async () =>
        {
            var current = await ReadOwnedAsync(ct).ConfigureAwait(false);
            var next = InvalidateObsoleteQueuedRepairs(change(current));
            next = OperationalIncidentEvidence.AfterTransition(current, next, options);

            if (retainUnchanged || !ReferenceEquals(next, current))
                next = Retain(next, options, clock.GetUtcNow(), _attempt);

            if (ReferenceEquals(next, current))
            {
                _state = current;
                return true;
            }


            next = next with { Revision = checked(current.Revision + 1) };

            if (!await CompareExchangeAsync(next, current, transition, ct).ConfigureAwait(false))
                return false;

            _state = next;
            return true;
        }, ct).ConfigureAwait(false);
    }

    internal static OperationalProcessorState Retain(
        OperationalProcessorState state,
        OperationalOptions options,
        DateTimeOffset now,
        Guid? requiredReceipt = null
    )
    {
        state = OperationalIncidentEvidence.Expire(state, options, now);
        var cutoff = now - options.CompletedRecordRetention;
        var plans = state.Plans.Where(p => p.ExpiresAt >= cutoff || state.Repairs.Any(r =>
                                                                     r.PlanId == p.Id &&
                                                                     r.Status is OperationalRepairStatuses.Queued
                                                                         or OperationalRepairStatuses.Running
                                                                         or OperationalRepairStatuses.Indeterminate)
                                                                 || state.Block?.AttemptId == p.FailedAttemptId)
            .ToArray();
        var referenced = plans.Select(p => p.FailedAttemptId).Append(state.Block?.AttemptId ?? Guid.Empty).ToHashSet();
        var resolved = state.Plans.Where(p =>
                state.Repairs.Any(r => r.PlanId == p.Id && r.Status is
                    OperationalRepairStatuses.Committed or OperationalRepairStatuses.Resumed))
            .Select(p => p.FailedAttemptId).ToHashSet();
        var attempts = state.Attempts.Where(a => a.Id == requiredReceipt ||
                                                                       a.CompletedAt is null || a.CompletedAt >= cutoff
                                                                       || referenced.Contains(a.Id) ||
                                                                       a.Outcome == OperationalAttemptOutcomes
                                                                           .Indeterminate
                                                                       || a.Outcome is OperationalAttemptOutcomes.Failed
                                                                           or OperationalAttemptOutcomes.Interrupted &&
                                                                       !resolved.Contains(a.Id) &&
                                                                       !state.Attempts.Any(success =>
                                                                           success.Outcome == OperationalAttemptOutcomes
                                                                               .Committed &&
                                                                           success.StartedAt >= a.CompletedAt
                                                                           && (a.Sources.Count == 0
                                                                               ? success.ExpectedCheckpoint ==
                                                                                 a.ExpectedCheckpoint
                                                                               // Order means its last event settles it.
                                                                               : success.Sources
                                                                                   .Contains(a.Sources[^1]))))
            .ToArray();

        var retainedPlans = plans.Select(plan => plan.Id).ToHashSet();
        var repairs = state.Repairs.Where(repair => retainedPlans.Contains(repair.PlanId)
            || options.IncidentEvidenceRetention is not null && repair.RequestedAt >= cutoff
            && repair.Status is not (OperationalRepairStatuses.Queued or OperationalRepairStatuses.Running)).ToArray();

        if (plans.Length == state.Plans.Count && attempts.Length == state.Attempts.Count &&
            repairs.Length == state.Repairs.Count)
        {
            return state;
        }

        return state with
        {
            Plans = plans,
            Attempts = attempts,
            Approvals = state.Approvals.Where(a => retainedPlans.Contains(a.PlanId)).ToArray(),
            Repairs = repairs,
            RetainedSince = attempts.Length < state.Attempts.Count ? cutoff : state.RetainedSince
        };
    }

    async ValueTask RequiredAsync(string transition, Func<ValueTask<bool>> operation, CancellationToken ct)
    {
        OperationalJournalWait? wait = null;

        try
        {
            while (true)
            {
                var next = await TryRequiredAsync(transition, operation, wait, ct).ConfigureAwait(false);

                if (next is null)
                    return;

                wait = next;
                observeWait?.Invoke(wait);
                var remaining = wait.NextRetryAt - clock.GetUtcNow();
                await Task.Delay(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero, clock, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            if (wait is not null)
                observeWait?.Invoke(null);
        }
    }

    async ValueTask<OperationalJournalWait?> TryRequiredAsync(
        string transition,
        Func<ValueTask<bool>> operation,
        OperationalJournalWait? previous,
        CancellationToken ct
    )
    {
        ct.ThrowIfCancellationRequested();
        string reason;

        try
        {
            if (await operation().ConfigureAwait(false))
                return null;

            reason = "stale-revision";
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && OperationalJournalRetry.IsRetryable(ex))
        {
            reason = ex switch
            {
                OperationalJournalIndexConflictException => "index-conflict",
                OperationalJournalWorkloadLockException => "workload-lock-conflict",
                ProjectionConcurrencyException => "projection-contention",
                OperationalJournalTransientException { InnerException: { } cause } => cause.GetType().Name,
                _ => ex.GetType().Name
            };
        }

        var now = clock.GetUtcNow();
        var failures = previous?.Failures ?? 0;
        var delay = JournalRetryDelay(transition, reason, failures);
        return new OperationalJournalWait(transition, reason, previous?.Since ?? now, now + delay,
            failures == int.MaxValue ? failures : failures + 1);
    }

    TimeSpan JournalRetryDelay(string transition, string reason, int failures)
    {
        if (reason == "index-conflict")
        {
            var indexCeiling = Math.Min(TimeSpan.FromMilliseconds(10).Ticks * (1L << Math.Min(failures, 5)),
                TimeSpan.FromMilliseconds(250).Ticks);
            return TimeSpan.FromTicks(indexCeiling / 2 + Random.Shared.NextInt64(indexCeiling / 2));
        }

        if (transition != "ownership-acquisition")
            return options.JournalRetryDelay;

        return OwnershipRetryDelay(options.JournalRetryDelay, failures);
    }

    internal static TimeSpan OwnershipRetryDelay(TimeSpan initialDelay, int failures)
    {
        var maximum = TimeSpan.FromSeconds(5).Ticks;
        var initial = Math.Min(initialDelay.Ticks, maximum);
        var exponent = Math.Min(failures, 62);
        var ceiling = initial > (maximum >> exponent) ? maximum : initial << exponent;
        var floor = ceiling / 2;
        return TimeSpan.FromTicks(Math.Max(1, floor + Random.Shared.NextInt64(Math.Max(1, ceiling - floor))));
    }

}

/// <summary>Live, bounded evidence while a required operational journal call is retrying.</summary>
sealed record OperationalJournalWait(
    string Transition,
    string Reason,
    DateTimeOffset Since,
    DateTimeOffset NextRetryAt,
    int Failures)
{
    internal bool IsHandoff => Transition == "ownership-acquisition" &&
                               Reason is "workload-lock-conflict" or "stale-revision";
}

static class OperationalJournalRetry
{
    internal static bool IsRetryable(Exception exception)
    {
        if (FatalFailure.Contains(exception) || exception is InvalidDataException)
            return false;

        return exception switch
        {
            ProjectionConcurrencyException and not OperationalCheckpointConflictException => true,
            IOException => true,
            TimeoutException => true,
            System.Net.Sockets.SocketException => true,
            System.Data.Common.DbException { IsTransient: true } => true,
            OperationalJournalTransientException => true,
            _ => false
        };
    }
}

/// <summary>Marks a provider failure that the provider recognizes as a temporary journal outage.</summary>
sealed class OperationalJournalTransientException(string message, Exception innerException)
    : Exception(message, innerException);

sealed class OperationalJournalIndexConflictException(string message, Exception innerException)
    : ProjectionConcurrencyException(message, innerException);

sealed class OperationalJournalWorkloadLockException(string message, Exception innerException)
    : ProjectionConcurrencyException(message, innerException);

sealed class OperationalOwnershipException() : InvalidOperationException("Operational workload ownership changed.");

sealed class OperationalCheckpointConflictException()
    : ProjectionConcurrencyException("The authoritative checkpoint changed before operational completion.");

sealed class OperationalExecution
{
    internal OperationalSession? Session { get; set; }
}

sealed class OperationalTraceBuffer(int limit)
{
    readonly List<OperationalTraceEntry> _entries = [];
    internal bool Limited { get; private set; }

    internal void Record(string kind, string component, string? identity, string? execution, string outcome)
    {
        lock (_entries)
        {
            if (_entries.Count < limit)
                _entries.Add(new OperationalTraceEntry(kind, component, identity, execution, outcome));
            else
                Limited = true;
        }
    }

    internal OperationalTraceEntry[] Snapshot()
    {
        lock (_entries)
            return _entries.ToArray();
    }
}
