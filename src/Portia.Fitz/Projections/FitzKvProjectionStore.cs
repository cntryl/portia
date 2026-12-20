namespace Cntryl.Portia;

/// <summary>
///     Base for an application repository that projects into Fitz KV, sharing one
///     <see cref="IKvTransaction" /> between the repository's own domain writes and the checkpoint
///     Portia commits with them — the KV analog of an EF Core repository sharing one
///     <c>DbContext</c> transaction between application writes and checkpoint advancement. A derived
///     repository performs its own <c>GetAsync</c>/<c>PutAsync</c>/<c>DeleteAsync</c>/<c>ScanAsync</c>
///     calls against <see cref="GetBatchTransaction" /> while a batch is open; Portia commits both the
///     repository's writes and the checkpoint in that same Fitz KV transaction.
/// </summary>
/// <remarks>
///     The configured route is a base, not the resource every batch transacts against. Fitz KV locks a
///     resource exclusively for a ReadWrite transaction's whole lifetime, so each workload — one
///     projector in one realm, and so each tenant of a per-tenant projector — gets its own derived
///     resource; two workloads can never contend for one lock however the routes are configured.
///     The projector declaration owns the source pattern. A tenant template can bind to individual realms
///     while preserving its area and resource. Query-side reads derive the live resource from that declaration
///     and the supplied realm through <see cref="BeginReadAsync(string, CancellationToken)" />.
///     Commits default to <see cref="KvDurability.Buffered" />. Data and checkpoint remain atomic,
///     but a crash can lose recent batches and cause replay. Derived repositories can explicitly
///     select <see cref="KvDurability.Sync" /> through the durability constructor.
///     Candidate generations use independent resources derived from their full checkpoint identities.
/// </remarks>
/// <param name="client">The Fitz KV client to open transactions against.</param>
/// <param name="route">The Fitz KV base route this repository's per-workload resources derive from.</param>
/// <param name="projector">The declaration also registered with <c>AddProjector</c>.</param>
public abstract partial class FitzKvProjectionStore(IKvClient client, string route, ProjectorIdentity projector)
    : IProjectionSourceStore, IProjectorBoundStore, IVersionedProjectionStore
{
    readonly IKvClient _client = client ?? throw new ArgumentNullException(nameof(client));

    readonly string _route = FitzKvCheckpoints.Route(route, nameof(route));

    readonly ProjectorIdentity _projector = projector ?? throw new ArgumentNullException(nameof(projector));
    readonly string _componentName = projector.Name;
    readonly KvDurability _durability = projector.Checkpoint.Version is null ? KvDurability.Buffered : KvDurability.Sync;
    readonly object _writeOwner = new();
    int _batchActive;

    /// <summary>Creates a projection repository with an explicit KV persistence choice.</summary>
    /// <param name="client">The Fitz KV client.</param>
    /// <param name="route">The projection base route.</param>
    /// <param name="projector">The serving projector declaration.</param>
    /// <param name="durability">The persistence requested when committing a batch.</param>
    protected FitzKvProjectionStore(IKvClient client, string route, ProjectorIdentity projector, KvDurability durability)
        : this(client, route, projector)
    {
        if (projector.Checkpoint.Version is not null && durability != KvDurability.Sync)
            throw new ArgumentException("Versioned Fitz projections require synchronous commit durability.", nameof(durability));

        _durability = FitzKvCheckpoints.RequireDurability(durability);
    }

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
    ///     batch go through <see cref="GetBatchTransaction" />.
    /// </exception>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("ApiDesign", "RS0027", Justification = "Realm and checkpoint identity select distinct read targets.")]
    protected ValueTask<IKvTransaction> BeginReadAsync(string realm, CancellationToken ct = default)
    {
        if (_projector.ModelVersion is not null)
            throw new InvalidOperationException("Use the serving generation or an explicit checkpoint identity to read a versioned Fitz projector.");

        _ = IdentityText.Require(realm, nameof(realm));
        var source = _projector.Checkpoint.Pattern;

        if (!source.IsTenantTemplate && source.Realm != realm)
            throw new InvalidOperationException($"Fitz projector '{_componentName}' serves source '{source}' and received read realm '{realm}'.");

        return OpenReadAsync(FitzKvCheckpoints.WorkloadRoute(_route, _componentName, realm), ct);
    }

    /// <summary>Opens the committed projection resource for a bound live or candidate identity.</summary>
    /// <param name="identity">The checkpoint identity to query.</param>
    /// <param name="ct">A token that can cancel the operation.</param>
    /// <returns>A read-only transaction owned by the caller.</returns>
    protected internal ValueTask<IKvTransaction> BeginReadAsync(CheckpointIdentity identity, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(identity);
        EnsureOwnProjector(identity);
        return OpenReadAsync(FitzKvCheckpoints.ProjectionRoute(_route, identity), ct);
    }

    async ValueTask<IKvTransaction> OpenReadAsync(string route, CancellationToken ct)
    {
        if (Volatile.Read(ref _batchActive) != 0)
        {
            throw new InvalidOperationException(
                "A projection batch is open on this store, and a query-side read cannot see its staged writes. "
                + "Read through the projection write batch while a batch is open.");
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

    /// <summary>Gets a borrowed view for native KV operations in the supplied batch.</summary>
    /// <param name="batch">The exact projection batch that owns the transaction.</param>
    /// <returns>A view that supports data access while Portia owns the transaction lifetime.</returns>
    protected internal IKvTransaction GetBatchTransaction(ProjectionWriteBatch batch) => batch.GetState<Batch>(_writeOwner).Borrow();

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

    /// <summary>Reads a value within the supplied batch, including its staged writes.</summary>
    /// <param name="batch">The current projection write batch.</param>
    /// <param name="key">The application value's key.</param>
    /// <param name="ct">Cancels the read.</param>
    /// <returns>The stored bytes, or null when the key is absent.</returns>
    protected ValueTask<ReadOnlyMemory<byte>?> ReadBatchValueAsync(
        ProjectionWriteBatch batch,
        ReadOnlyMemory<byte> key,
        CancellationToken ct = default
    ) => GetValueAsync(batch.GetState<Batch>(_writeOwner).ActiveTransaction, key, ct);

    /// <summary>Stages a value in the supplied batch for Portia to commit with its checkpoint.</summary>
    /// <param name="batch">The current projection write batch.</param>
    /// <param name="key">The application value's key.</param>
    /// <param name="value">The bytes to stage.</param>
    /// <param name="ct">Cancels the write.</param>
    /// <returns>A task that completes when the value is staged.</returns>
    protected ValueTask WriteBatchValueAsync(
        ProjectionWriteBatch batch,
        ReadOnlyMemory<byte> key,
        ReadOnlyMemory<byte> value,
        CancellationToken ct = default
    ) => new(batch.GetState<Batch>(_writeOwner).ActiveTransaction.PutAsync(key, value, ct));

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
    public async ValueTask<ProjectionCheckpoint> LoadCheckpointAsync(
        CheckpointIdentity identity,
        CancellationToken ct = default
    )
    {
        ArgumentNullException.ThrowIfNull(identity);
        EnsureOwnProjector(identity);
        var stored = await FitzKvCheckpoints.GetAsync(_client, FitzKvCheckpoints.ProjectionRoute(_route, identity),
            FitzKvCheckpoints.Key(identity), ct).ConfigureAwait(false);
        return DecodeProgress(stored, identity).Checkpoint;
    }

    /// <inheritdoc />
    public async ValueTask<IProjectionBatch> BeginAsync(ProjectionBatchContext context, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        EnsureOwnProjector(context.Identity);
        // Reserve the store before the native BEGIN yields so another batch cannot reuse its scope.
        if (Interlocked.CompareExchange(ref _batchActive, 1, 0) != 0)
        {
            throw new InvalidOperationException(
                "A projection batch is already open or is being opened on this store; dispose it before beginning another.");
        }

        IKvTransaction? transaction = null;

        try
        {
            transaction = await FitzKvCheckpoints
                .BeginAsync(_client, FitzKvCheckpoints.ProjectionRoute(_route, context.Identity), KvMode.ReadWrite,
                    "Projection batch", context.Identity, ct)
                .ConfigureAwait(false);

            if (_projector.ModelVersion is not null || context.Identity.Version is not null)
                await ValidateWriteFenceAsync(transaction, context.Identity, ct).ConfigureAwait(false);

            var checkpoint = await transaction.GetAsync(FitzKvCheckpoints.Key(context.Identity), ct)
                .ConfigureAwait(false);
            var current = DecodeProgress(checkpoint, context.Identity).Checkpoint;

            if (current != context.Checkpoint)
            {
                throw new ProjectionConcurrencyException(
                    $"Projection batch for '{context.Identity.ComponentName}' started from stale checkpoint "
                    + $"'{context.Checkpoint.Cursor}'; authoritative checkpoint is '{current.Cursor}'.");
            }

            return new Batch(this, transaction, context.Identity, ct);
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

    void IProjectorBoundStore.EnsureServes(CheckpointIdentity identity) => EnsureProjectorSource(identity);

    void EnsureOwnProjector(CheckpointIdentity identity)
    {
        EnsureProjectorSource(identity);

        if (identity.Pattern.IsTenantTemplate)
            throw new InvalidOperationException($"Bind the source '{identity.Pattern}' to a tenant before accessing Fitz projector '{_componentName}'.");
    }

    void EnsureProjectorSource(CheckpointIdentity identity)
    {
        if (identity.ComponentName != _componentName)
        {
            throw new InvalidOperationException(
                $"Repository '{GetType().FullName}' serves projector '{_componentName}' but was given workload "
                + $"'{identity.ComponentName}'. Register the projector under the name this repository is "
                + "constructed with, so its query-side reads find the data it writes.");
        }

        var source = _projector.Checkpoint.Pattern;
        var pattern = identity.Pattern;

        if (source == pattern || source.IsTenantTemplate && !pattern.IsTenantTemplate &&
            source.Area == pattern.Area && source.Resource == pattern.Resource)
        {
            return;
        }

        throw new InvalidOperationException(
            $"Repository '{GetType().FullName}' serves source '{source}' for projector '{_componentName}' and received source '{pattern}'.");
    }

    sealed class Batch : IProjectionBatch, IProjectionCommitEvidence
    {
        readonly FitzKvProjectionStore _store;
        readonly IKvTransaction _transaction;
        BorrowedTransaction? _borrowed;
        int _commitStarted;
        int _disposed;

        public Batch(FitzKvProjectionStore store, IKvTransaction transaction, CheckpointIdentity identity, CancellationToken ct)
        {
            _store = store;
            _transaction = transaction;
            Writes = new ProjectionWriteBatch(identity, store._writeOwner, this, ct);
        }

        public ProjectionWriteBatch Writes { get; }

        public IKvTransaction ActiveTransaction
        {
            get
            {
                _ = Writes.GetState<Batch>(_store._writeOwner);
                return _transaction;
            }
        }

        public IKvTransaction Borrow()
        {
            _ = ActiveTransaction;
            return _borrowed ??= new BorrowedTransaction(this);
        }

        public DomainEventPosition? Source { get; set; }
        public ProjectionCommitOutcome CommitOutcome { get; private set; }

        public async ValueTask CommitAsync(ProjectionCheckpoint checkpoint, CancellationToken ct = default)
        {
            if (Volatile.Read(ref _disposed) != 0 || Interlocked.Exchange(ref _commitStarted, 1) != 0)
                throw new InvalidOperationException("This projection batch has already finished.");

            Writes.Close();
            var tx = _transaction;

            try
            {
                await tx.PutAsync(FitzKvCheckpoints.Key(Writes.Identity), EncodeProgress(checkpoint, Source), ct)
                    .ConfigureAwait(false);

                CommitOutcome = ProjectionCommitOutcome.Unconfirmed;
                await tx.CommitAsync(_store._durability, ct).ConfigureAwait(false);
                CommitOutcome = ProjectionCommitOutcome.Committed;
            }
            catch (Exception ex)
            {
                await FitzKvCheckpoints.RollbackAsync(tx).ConfigureAwait(false);

                if (ex is KvException { DomainCode: FitzErrorCodes.KvIsolationConflict })
                {
                    CommitOutcome = ProjectionCommitOutcome.NotCommitted;
                    throw FitzKvCheckpoints.Conflict("Projection batch", Writes.Identity, ex);
                }

                throw;
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            Writes.Close();
            var tx = _transaction;

            try
            {
                if (Volatile.Read(ref _commitStarted) == 0)
                    await FitzKvCheckpoints.RollbackAsync(tx).ConfigureAwait(false);

                await tx.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                Volatile.Write(ref _store._batchActive, 0);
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
