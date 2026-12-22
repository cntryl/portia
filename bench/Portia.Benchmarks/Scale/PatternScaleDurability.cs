using System.Diagnostics;
using Cntryl.Fitz;
using Cntryl.Portia.Testing;

namespace Cntryl.Portia;

/// <summary>Verifies the broker's committed state independently of worker output.</summary>
sealed class PatternScaleDurability(FitzClient client, ScaleShape shape, bool operations, IEventStore events)
{
    readonly List<KvGetBatchRequest> _effects = [];
    internal int EffectCount => _effects.Count;
    string? _takeoverTenant;
    ProjectionCheckpoint _before;
    OperationalProcessorState? _priorOwner;
    string OperationsRoute => $"kv://{shape.Run}/scale/operations";

    // Probes are serialized, so the source tail stays fixed until every matching processor has
    // reached it. A duplicate callback cannot stand in for another processor's checkpoint or data.
    internal async Task VerifyAsync(string tenant, string area, Guid probe, TimeSpan timeout, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeout);
        var token = deadline.Token;
        var pattern = EventStreamPattern.ForPattern(tenant, area);
        var tail = await events.GetTailCursorAsync(pattern, token);
        var targets = TargetsFor(tenant, area, pattern);
        await WaitForProgressAsync(tail, targets, token);
        var key = probe.ToByteArray();
        var added = targets.Select(target => new KvGetBatchRequest(target.Effects, key)).ToArray();
        await CheckEffectsAsync(added, token);
        _effects.AddRange(added);
    }

    internal async Task<(long CaughtUp, int Effects)> VerifyInstallationAsync(ScaleInstallation installation, CancellationToken ct)
    {
        var tenant = shape.Tenant(0);

        for (var index = 0; index < shape.Areas; index++)
        {
            var area = shape.Area(index);
            var pattern = EventStreamPattern.ForPattern(tenant, area);
            var tail = await events.GetTailCursorAsync(pattern, ct);
            await WaitForProgressAsync(tail, TargetsFor(tenant, area, pattern), ct);
        }

        var caughtUp = Stopwatch.GetTimestamp();
        var count = 0;

        for (var index = 0; index < shape.Areas; index++)
        {
            var area = shape.Area(index);
            var pattern = EventStreamPattern.ForPattern(tenant, area);
            var targets = TargetsFor(tenant, area, pattern);
            var keys = installation.FactsForArea(index).Select(probe => probe.ToByteArray()).ToArray();
            await CheckEffectsAsync(targets.SelectMany(target => keys.Select(key => new KvGetBatchRequest(target.Effects, key))), ct);
            count += targets.Count * keys.Length;

            if (installation.ReadMode != InstallationReadMode.Standard)
            {
                var unrelated = installation.FactsForArea(index, handled: false).Select(probe => probe.ToByteArray()).ToArray();
                await CheckEffectsAsync(targets.SelectMany(target => unrelated.Select(key => new KvGetBatchRequest(target.Effects, key))),
                    ct, shouldExist: false);
            }
        }

        return (caughtUp, count);
    }

    List<DurableTarget> TargetsFor(string tenant, string area, EventStreamPattern pattern)
    {
        var targets = new List<DurableTarget>();

        for (var slot = 0; slot < shape.Projectors; slot++)
        {
            if (shape.Area(slot) != area)
                continue;

            var identity = new CheckpointIdentity($"scale-projector-{slot}", pattern);
            var route = FitzKvCheckpoints.ProjectionRoute(shape.ProjectionRoute, identity);
            targets.Add(new DurableTarget(new KvGetBatchRequest(route, FitzKvCheckpoints.Key(identity)), route));
        }

        var checkpointRoute = operations ? OperationsRoute : shape.CheckpointRoute;

        for (var slot = 0; slot < shape.Reactors; slot++)
        {
            if (shape.Area(slot) != area)
                continue;

            var identity = new CheckpointIdentity($"scale-reactor-{slot}", pattern);
            var route = FitzKvCheckpoints.WorkloadRoute(checkpointRoute, identity);
            targets.Add(new DurableTarget(new KvGetBatchRequest(route, FitzKvCheckpoints.Key(identity)),
                ScaleShape.EffectRoute(tenant, slot)));
        }

        return targets;
    }

    sealed record DurableTarget(KvGetBatchRequest Checkpoint, string Effects);

    async Task WaitForProgressAsync(EventCursor tail, IReadOnlyList<DurableTarget> requests, CancellationToken token)
    {
        if (tail == EventCursor.Start || requests.Count == 0)
            throw new InvalidOperationException("The scale probe has no source event or matching processors.");

        foreach (var batch in requests.Chunk(64))
        {
            var reads = Array.ConvertAll(batch, entry => entry.Checkpoint);

            while (true)
            {
                var stored = await client.Kv.GetBatchAsync(reads, token);

                if (stored.Count == batch.Length &&
                    stored.All(result => result is KvFound found && FitzKvCheckpoints.Decode(found.Value.Span) == tail))
                {
                    break;
                }

                await Task.Delay(TimeSpan.FromMilliseconds(25), token);
            }
        }

    }

    async Task CheckEffectsAsync(IEnumerable<KvGetBatchRequest> expected, CancellationToken ct, bool shouldExist = true)
    {
        foreach (var batch in expected.Chunk(64))
        {
            var stored = await client.Kv.GetBatchAsync(batch, ct);

            if (stored.Count != batch.Length || !stored.All(result => shouldExist
                    ? result is KvFound found && found.Value.Span.SequenceEqual("applied"u8)
                    : result is KvNotFound))
            {
                throw new InvalidOperationException(shouldExist
                    ? "A committed scale checkpoint is missing its expected effect."
                    : "An unrelated installation event committed a write or effect.");
            }
        }
    }

    // Pick a tenant placed on the actual victim, and retain its pre-loss cursor. The second
    // append must be handled on the same stream pattern by the replacement owner.
    internal async Task PrepareTakeoverAsync(
        int victim,
        int workers,
        TimeSpan timeout,
        CancellationToken ct
    )
    {
        var options = new FleetRunOptions { MembershipSelector = shape.MembershipSelector };
        var shards = new FleetAssignmentCache().GetAssignments(Enumerable.Range(0, options.ShardCount)
                .Select(shard => FitzWorkloadShards.Route(options, shard)).ToArray(),
            Enumerable.Range(0, workers).Select(ScaleShape.WorkerId), ScaleShape.WorkerId(victim));
        _takeoverTenant = Enumerable.Range(0, shape.Tenants).Select(shape.Tenant)
            .First(tenant => shards.Contains(FitzWorkloadShards.Route(options,
                new WorkloadIdentity("probe", new TenantId(tenant)))));
        _before = await AppendAsync(_takeoverTenant, timeout, ct);

        if (operations && shape.Reactors > 0)
        {
            var pattern = EventStreamPattern.ForPattern(_takeoverTenant, shape.Area(0));
            var target = new OperationalTarget("scale-reactor-0", pattern.ToString(), new OperationalScope(_takeoverTenant));
            var store = new FitzOperationalStore(client.Kv, OperationsRoute);
            _priorOwner = await store.ReadAsync(target, ct)
                          ?? throw new InvalidOperationException("The original owner has no committed reactor journal.");
        }
    }

    internal async Task VerifyTakeoverAsync(TimeSpan timeout, CancellationToken ct)
    {
        var tenant = _takeoverTenant ?? throw new InvalidOperationException("No victim checkpoint was captured.");
        var after = await AppendAsync(tenant, timeout, ct);

        if (after == _before)
            throw new InvalidOperationException("The new owner did not advance the victim's checkpoint.");

        var pattern = EventStreamPattern.ForPattern(tenant, shape.Area(0));

        if (_priorOwner is { } prior)
        {
            var store = new FitzOperationalStore(client.Kv, OperationsRoute);
            var current = await store.ReadAsync(prior.Target, ct);

            if (current is null || current.OwnerSession == prior.OwnerSession || current.Checkpoint != after.Cursor.Value)
                throw new InvalidOperationException("The replacement owner did not commit the operational reactor checkpoint.");

            var stale = prior with { Revision = checked(prior.Revision + 1) };

            if (await store.CompareExchangeAsync(stale, prior.Revision, prior.OwnerSession, ct) ||
                await store.LoadAsync(prior.Target.Identity, ct) != after)
            {
                throw new InvalidOperationException("The old journal owner changed committed state after takeover.");
            }
        }
        else if (shape.Reactors > 0)
        {
            var identity = new CheckpointIdentity("scale-reactor-0", pattern);
            var store = new FitzKvCheckpointStore(client.Kv, shape.CheckpointRoute);

            try
            {
                await ((IConditionalProjectionCheckpointStore)store).SaveAsync(identity, _before, _before, ct);
                throw new InvalidOperationException("The reactor checkpoint accepted a stale write after takeover.");
            }
            catch (ProjectionConcurrencyException)
            {
                if (await store.LoadAsync(identity, ct) != after)
                    throw new InvalidOperationException("The reactor checkpoint changed during stale write rejection.");
            }
        }

        if (shape.Projectors > 0)
        {
            var identity = new CheckpointIdentity("scale-projector-0", pattern);
            var store = new ProjectionProbe(client.Kv, shape.ProjectionRoute, identity.ComponentName);

            try
            {
                await using var stale = await store.BeginAsync(new ProjectionBatchContext(identity, _before), ct);
                throw new InvalidOperationException("The projection accepted a stale batch after takeover.");
            }
            catch (ProjectionConcurrencyException)
            {
                if (await store.LoadCheckpointAsync(identity, ct) != after)
                    throw new InvalidOperationException("The projection checkpoint changed during stale batch rejection.");
            }
        }

        await CheckEffectsAsync(_effects, ct);
    }

    async Task<ProjectionCheckpoint> AppendAsync(string tenant, TimeSpan timeout, CancellationToken ct)
    {
        var area = shape.Area(0);
        var probe = Guid.NewGuid();
        var aggregate = Uuid.CreateVersion4();
        await events.AppendAsync(new EventStreamAddress(tenant, area, aggregate.ToString()), 0,
            [DomainEventSeed.Attach(new ScaleBenchmarkEvent(probe), aggregate, 1)], ct);
        await VerifyAsync(tenant, area, probe, timeout, ct);
        return new ProjectionCheckpoint(await events.GetTailCursorAsync(EventStreamPattern.ForPattern(tenant, area), ct));
    }

    sealed class ProjectionProbe(IKvClient kv, string route, string projector) : FitzKvProjectionStore(kv, route, projector);
}
