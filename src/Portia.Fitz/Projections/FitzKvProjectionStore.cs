namespace Cntryl.Portia;

/// <summary>
///     Base for an application repository that projects into Fitz KV, sharing one
///     <see cref="IKvTransaction" /> between the repository's own domain writes and the checkpoint
///     Portia commits with them — the KV analog of an EF Core repository sharing one
///     <c>DbContext</c> transaction between application writes and checkpoint advancement. A derived
///     repository performs its own <c>GetAsync</c>/<c>PutAsync</c>/<c>DeleteAsync</c>/<c>ScanAsync</c>
///     calls against <see cref="Transaction" /> while a batch is open; Portia commits both the
///     repository's writes and the checkpoint in that same Fitz KV transaction.
/// </summary>
/// <remarks>
///     The configured route is a base, not the resource every batch transacts against. Fitz KV locks a
///     resource exclusively for a ReadWrite transaction's whole lifetime, so each workload — one
///     projector in one realm, and so each tenant of a per-tenant projector — gets its own derived
///     resource; two workloads can never contend for one lock however the routes are configured.
///     A repository serves the one projector it names at construction, so its query-side reads
///     derive that resource from the realm alone through <see cref="BeginReadAsync(string, CancellationToken)" />, and a
///     projector registered under any other name is rejected rather than writing where no read looks.
///     Commits default to <see cref="KvDurability.Buffered" />. Data and checkpoint remain atomic,
///     but a crash can lose recent batches and cause replay. Derived repositories can explicitly
///     select <see cref="KvDurability.Sync" /> through the durability constructor.
///     Candidate generations use independent resources derived from their full checkpoint identities.
/// </remarks>
/// <param name="client">The Fitz KV client to open transactions against.</param>
/// <param name="route">The Fitz KV base route this repository's per-workload resources derive from.</param>
/// <param name="componentName">
///     The workload name of the projector this repository serves: the ID it is registered under with
///     <c>AddProjector</c>, which is also its checkpoint name.
/// </param>
public abstract class FitzKvProjectionStore(IKvClient client, string route, string componentName)
    : IProjectionSourceStore, IProjectorBoundStore
{
    readonly IKvClient _client = client ?? throw new ArgumentNullException(nameof(client));

    readonly string _route = FitzKvCheckpoints.Route(route, nameof(route));

    readonly string _componentName = IdentityText.Require(componentName, nameof(componentName));
    readonly KvDurability _durability = KvDurability.Buffered;

    Batch? _open;
    int _batchActive;

    /// <summary>Creates a projection repository with an explicit KV persistence choice.</summary>
    /// <param name="client">The Fitz KV client.</param>
    /// <param name="route">The projection base route.</param>
    /// <param name="componentName">The projector workload name.</param>
    /// <param name="durability">The persistence requested when committing a batch.</param>
    protected FitzKvProjectionStore(IKvClient client, string route, string componentName, KvDurability durability)
        : this(client, route, componentName) => _durability = FitzKvCheckpoints.RequireDurability(durability);

    /// <summary>
    ///     Opens a read-only transaction on the resource this repository's projector writes for one
    ///     realm, so a query-side read — which runs outside any batch — sees what the projector
    ///     committed. It is read-only so a query never holds the write lock the projector needs.
    /// </summary>
    /// <param name="realm">
    ///     The realm to read: the tenant ID for a <c>PerTenant</c> projector, otherwise the realm of its
    ///     <see cref="EventStreamPattern" />.
    /// </param>
    /// <param name="ct">A token that can cancel the operation.</param>
    /// <returns>A transaction the caller disposes when the read is finished.</returns>
    /// <exception cref="ArgumentException">The realm is blank or contains NUL or malformed UTF-16 text.</exception>
    /// <exception cref="InvalidOperationException">
    ///     A batch is open on this store. This transaction would see only committed data, never the
    ///     batch's staged writes, so a write computed from it would silently lose updates; reads during a
    ///     batch go through <see cref="Transaction" />.
    /// </exception>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("ApiDesign", "RS0027", Justification = "Realm and checkpoint identity select distinct read targets.")]
    protected ValueTask<IKvTransaction> BeginReadAsync(string realm, CancellationToken ct = default) =>
        OpenReadAsync(FitzKvCheckpoints.WorkloadRoute(_route, _componentName, realm), ct);

    /// <summary>Opens the committed projection resource for a bound live or candidate identity.</summary>
    /// <param name="identity">The checkpoint identity to query.</param>
    /// <param name="ct">A token that can cancel the operation.</param>
    /// <returns>A read-only transaction owned by the caller.</returns>
    protected ValueTask<IKvTransaction> BeginReadAsync(CheckpointIdentity identity, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(identity);
        EnsureOwnProjector(identity);
        return OpenReadAsync(FitzKvCheckpoints.ProjectionRoute(_route, identity), ct);
    }

    /// <summary>Reads progress in the same read transaction as projection data.</summary>
    /// <remarks>Open the transaction with <see cref="BeginReadAsync(CheckpointIdentity, CancellationToken)" /> for this identity.</remarks>
    protected async ValueTask<ProjectionCheckpoint> ReadCheckpointAsync(
        IKvTransaction transaction,
        CheckpointIdentity identity,
        CancellationToken ct
    )
    {
        ArgumentNullException.ThrowIfNull(transaction);
        ArgumentNullException.ThrowIfNull(identity);
        EnsureOwnProjector(identity);
        var checkpoint = await transaction.GetAsync(FitzKvCheckpoints.Key(identity), ct).ConfigureAwait(false);
        return checkpoint is KvFound { Value: var bytes }
            ? new ProjectionCheckpoint(FitzKvCheckpoints.Decode(bytes.Span))
            : ProjectionCheckpoint.Start;
    }

    async ValueTask<IKvTransaction> OpenReadAsync(string route, CancellationToken ct)
    {
        if (Volatile.Read(ref _batchActive) != 0)
        {
            throw new InvalidOperationException(
                "A projection batch is open on this store, and a query-side read cannot see its staged writes. "
                + "Read through Transaction while a batch is open.");
        }

        return await _client
            .BeginAsync(route, KvMode.ReadOnly, ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    ///     Opens a read-only transaction on the resource this repository's projector writes for one tenant:
    ///     the typed form of <see cref="BeginReadAsync(string, CancellationToken)" /> for a <c>PerTenant</c>
    ///     projector, so a query that already carries a <see cref="TenantId" /> never reduces it to a string.
    /// </summary>
    /// <param name="tenant">The tenant whose resource to read.</param>
    /// <param name="ct">A token that can cancel the operation.</param>
    /// <returns>A transaction the caller disposes when the read is finished.</returns>
    /// <exception cref="ArgumentException">The tenant is <c>default</c>.</exception>
    /// <exception cref="InvalidOperationException">A batch is open on this store.</exception>
    protected ValueTask<IKvTransaction> BeginTenantReadAsync(TenantId tenant, CancellationToken ct = default) =>
        BeginReadAsync(tenant.Value, ct);

    /// <summary>
    ///     Gets a borrowed view of the active batch for native KV operations such as indexed
    ///     directory access. Portia retains ownership of commit, rollback, and disposal.
    ///     Use this view only while the corresponding batch is open.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    ///     No projection batch is open. Reading this outside a batch would otherwise hand back the
    ///     previous batch's disposed transaction, where a repository write is staged into a unit of
    ///     work that has already ended and is silently lost.
    /// </exception>
    protected IKvTransaction Transaction => ActiveBatch.Borrow();

    Batch ActiveBatch => _open ?? throw new InvalidOperationException(
        "No projection batch is open on this store. A repository write must happen between "
        + "BeginAsync and the returned batch's commit or disposal, so it shares the checkpoint's transaction.");

    /// <summary>Reads one committed value from the tenant's live projection.</summary>
    /// <param name="tenant">The tenant whose balance or other value is requested.</param>
    /// <param name="key">The application value's key.</param>
    /// <param name="ct">Cancels the read.</param>
    /// <returns>The stored bytes, or null when the key is absent.</returns>
    protected async ValueTask<ReadOnlyMemory<byte>?> ReadValueAsync(
        TenantId tenant,
        ReadOnlyMemory<byte> key,
        CancellationToken ct = default
    )
    {
        await using var transaction = await BeginTenantReadAsync(tenant, ct).ConfigureAwait(false);
        return await GetValueAsync(transaction, key, ct).ConfigureAwait(false);
    }

    /// <summary>Reads a value within the active batch, including writes staged in that batch.</summary>
    /// <param name="key">The application value's key.</param>
    /// <param name="ct">Cancels the read.</param>
    /// <returns>The stored bytes, or null when the key is absent.</returns>
    protected ValueTask<ReadOnlyMemory<byte>?> ReadBatchValueAsync(ReadOnlyMemory<byte> key, CancellationToken ct = default) =>
        GetValueAsync(ActiveBatch.ActiveTransaction, key, ct);

    /// <summary>Stages a value in the active batch for Portia to commit with its checkpoint.</summary>
    /// <param name="key">The application value's key.</param>
    /// <param name="value">The bytes to stage.</param>
    /// <param name="ct">Cancels the write.</param>
    /// <returns>A task that completes when the value is staged.</returns>
    protected ValueTask WriteBatchValueAsync(ReadOnlyMemory<byte> key, ReadOnlyMemory<byte> value, CancellationToken ct = default) =>
        new(ActiveBatch.ActiveTransaction.PutAsync(key, value, ct));

    static async ValueTask<ReadOnlyMemory<byte>?> GetValueAsync(
        IKvTransaction transaction,
        ReadOnlyMemory<byte> key,
        CancellationToken ct
    )
    {
        var result = await transaction.GetAsync(key, ct).ConfigureAwait(false);

        if (result is KvFound { Value: var value })
            return value;

        return null;
    }

    /// <inheritdoc />
    public ValueTask<ProjectionCheckpoint> LoadCheckpointAsync(
        CheckpointIdentity identity,
        CancellationToken ct = default
    )
    {
        ArgumentNullException.ThrowIfNull(identity);
        EnsureOwnProjector(identity);
        return FitzKvCheckpoints.LoadAsync(_client, FitzKvCheckpoints.ProjectionRoute(_route, identity), identity, ct);
    }

    /// <inheritdoc />
    /// <remarks>Portia stages source evidence for every batch. A caller committing a non-start
    /// checkpoint directly must stage the corresponding source through <see cref="IProjectionSourceStore"/>
    /// for the projector to resume it.</remarks>
    public async ValueTask<IProjectionBatch> BeginAsync(ProjectionBatchContext context, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        EnsureOwnProjector(context.Identity);
        // Reserve before the native BEGIN yields: otherwise a second acquisition can retarget
        // Transaction to another workload while the first batch still owns its checkpoint.
        if (Interlocked.CompareExchange(ref _batchActive, 1, 0) != 0)
        {
            throw new InvalidOperationException(
                "A projection batch is already open or is being opened on this store; dispose it before beginning another. "
                + "One store instance owns one Fitz KV transaction, so a second batch would retarget the first one's writes.");
        }

        IKvTransaction? transaction = null;

        try
        {
            transaction = await FitzKvCheckpoints
                .BeginAsync(_client, FitzKvCheckpoints.ProjectionRoute(_route, context.Identity), KvMode.ReadWrite,
                    "Projection batch", context.Identity, ct)
                .ConfigureAwait(false);
            var checkpoint = await transaction.GetAsync(FitzKvCheckpoints.Key(context.Identity), ct)
                .ConfigureAwait(false);
            var current = checkpoint is KvFound { Value: var checkpointBytes }
                ? new ProjectionCheckpoint(FitzKvCheckpoints.Decode(checkpointBytes.Span))
                : ProjectionCheckpoint.Start;

            if (current != context.Checkpoint)
            {
                throw new ProjectionConcurrencyException(
                    $"Projection batch for '{context.Identity.ComponentName}' started from stale checkpoint "
                    + $"'{context.Checkpoint.Cursor}'; authoritative checkpoint is '{current.Cursor}'.");
            }

            var batch = new Batch(this, transaction, context.Identity);
            _open = batch;
            return batch;
        }
        catch
        {
            if (transaction is not null)
            {
                await FitzKvCheckpoints.RollbackAsync(transaction).ConfigureAwait(false);

                try
                {
                    await transaction.DisposeAsync().ConfigureAwait(false);
                }
                catch
                {
                    // Preserve the checkpoint read, decode, cancellation, or validation failure.
                }
            }

            Volatile.Write(ref _batchActive, 0);
            throw;
        }
    }

    ValueTask<DomainEventPosition?> IProjectionSourceStore.ReadCheckpointSourceAsync(
        ProjectionBatchContext context,
        CancellationToken ct
    )
    {
        EnsureOwnProjector(context.Identity);
        return FitzCheckpointReceipt.ReadAsync(_client, FitzKvCheckpoints.ProjectionRoute(_route, context.Identity),
            context.Identity, context.Checkpoint, ct);
    }

    ValueTask IProjectionSourceStore.StageCheckpointSourceAsync(DomainEventPosition source, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(source.Stream);
        ct.ThrowIfCancellationRequested();
        ActiveBatch.StageSource(source);
        return ValueTask.CompletedTask;
    }

    void IProjectorBoundStore.EnsureServes(CheckpointIdentity identity) => EnsureServes(identity.ComponentName);

    void EnsureOwnProjector(CheckpointIdentity identity) => EnsureServes(identity.ComponentName);

    // Reads derive their resource from this repository's projector name, so a batch for any other
    // component would commit where no read ever looks: the cause is a projector registered under a
    // different name from the one this repository was constructed with.
    void EnsureServes(string componentName)
    {
        _ = IdentityText.Require(componentName, nameof(componentName));

        if (!string.Equals(componentName, _componentName, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Repository '{GetType().FullName}' serves projector '{_componentName}' but was given workload "
                + $"'{componentName}'. Register the projector under the name this repository is "
                + "constructed with, so its query-side reads find the data it writes.");
        }
    }

    sealed class Batch(FitzKvProjectionStore store, IKvTransaction transaction, CheckpointIdentity identity)
        : IProjectionBatch, IProjectionCommitEvidence
    {
        BorrowedTransaction? _borrowed;
        int _commitStarted;
        int _disposed;

        DomainEventPosition? _source;

        internal void StageSource(DomainEventPosition source)
        {
            _ = ActiveTransaction;

            if (!FitzEventStreamPatternOffsets.Matches(source.Stream, identity.Pattern) || source.EventId == Uuid.Empty)
                throw new ArgumentException("The source must identify an event in the active projection's pattern.", nameof(source));

            _source = source;
        }

        public IKvTransaction ActiveTransaction =>
            Volatile.Read(ref _commitStarted) == 0 && Volatile.Read(ref _disposed) == 0
                ? transaction
                : throw new InvalidOperationException("The projection batch has already finished.");

        public IKvTransaction Borrow()
        {
            _ = ActiveTransaction;
            return _borrowed ??= new BorrowedTransaction(this);
        }

        public ProjectionCommitOutcome CommitOutcome { get; private set; }

        public async ValueTask CommitAsync(ProjectionCheckpoint checkpoint, CancellationToken ct = default)
        {
            if (Volatile.Read(ref _disposed) != 0 || Interlocked.Exchange(ref _commitStarted, 1) != 0)
                throw new InvalidOperationException("This projection batch has already finished.");

            var tx = transaction;

            try
            {
                await FitzCheckpointReceipt.WriteAsync(tx, identity, checkpoint, _source, ct).ConfigureAwait(false);
                await tx.PutAsync(FitzKvCheckpoints.Key(identity), FitzKvCheckpoints.Encode(checkpoint.Cursor), ct)
                    .ConfigureAwait(false);
                CommitOutcome = ProjectionCommitOutcome.Unconfirmed;
                await tx.CommitAsync(store._durability, ct).ConfigureAwait(false);
                CommitOutcome = ProjectionCommitOutcome.Committed;
            }
            catch (Exception ex)
            {
                await FitzKvCheckpoints.RollbackAsync(tx).ConfigureAwait(false);

                if (ex is KvException { DomainCode: FitzErrorCodes.KvIsolationConflict })
                {
                    CommitOutcome = ProjectionCommitOutcome.NotCommitted;
                    throw FitzKvCheckpoints.Conflict("Projection batch", identity, ex);
                }

                throw;
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            var tx = transaction;

            if (ReferenceEquals(store._open, this))
                store._open = null;

            try
            {
                if (Volatile.Read(ref _commitStarted) == 0)
                    await FitzKvCheckpoints.RollbackAsync(tx).ConfigureAwait(false);

                await tx.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                Volatile.Write(ref store._batchActive, 0);
            }
        }
    }

    // Native directory helpers take IKvTransaction. Lend them data operations without handing
    // over the batch lifetime or allowing a captured view to reach another batch's transaction.
    sealed class BorrowedTransaction(Batch batch) : IKvTransaction
    {
        const string OwnerMessage = "Portia owns the projection transaction's commit, rollback, and disposal.";

        public string Route => batch.ActiveTransaction.Route;
        public bool SupportsExclusiveScan => batch.ActiveTransaction.SupportsExclusiveScan;

        public Task<KvGetResult> GetAsync(ReadOnlyMemory<byte> key, CancellationToken ct = default) =>
            batch.ActiveTransaction.GetAsync(key, ct);

        public Task PutAsync(ReadOnlyMemory<byte> key, ReadOnlyMemory<byte> value, CancellationToken ct = default) =>
            batch.ActiveTransaction.PutAsync(key, value, ct);

        public Task InsertAsync(ReadOnlyMemory<byte> key, ReadOnlyMemory<byte> value, CancellationToken ct = default) =>
            batch.ActiveTransaction.InsertAsync(key, value, ct);

        public Task DeleteAsync(ReadOnlyMemory<byte> key, CancellationToken ct = default) =>
            batch.ActiveTransaction.DeleteAsync(key, ct);

        public Task DeleteRangeAsync(ReadOnlyMemory<byte> startKey, ReadOnlyMemory<byte> endKey, CancellationToken ct = default) =>
            batch.ActiveTransaction.DeleteRangeAsync(startKey, endKey, ct);

        public Task<KvScanResult> ScanAsync(KvScanQuery query, CancellationToken ct = default) =>
            batch.ActiveTransaction.ScanAsync(query, ct);

        public Task CommitAsync(KvDurability durability, CancellationToken ct = default) =>
            Task.FromException(new InvalidOperationException(OwnerMessage));

        public Task RollbackAsync(CancellationToken ct = default) =>
            Task.FromException(new InvalidOperationException(OwnerMessage));

        public ValueTask DisposeAsync() => ValueTask.FromException(new InvalidOperationException(OwnerMessage));
    }
}
