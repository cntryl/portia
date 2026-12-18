using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Cntryl.Portia;

/// <summary>Stores tenant rosters and their event cursors atomically in Fitz KV.</summary>
/// <remarks>Commits default to <see cref="KvDurability.Buffered"/>; lost snapshots are rebuilt by replay.</remarks>
public sealed class FitzKvTenantDirectorySnapshotStore : ITenantDirectorySnapshotStore
{
    const int FormatVersion = 2;
    const int PreferredChunkBytes = 64 * 1024;
    const int MaximumReadBatchCount = 128;
    const int PutOverheadBytes = FitzLimits.MinFrameSize + 8 + 3 * 4;
    static readonly ReadOnlyMemory<byte> ManifestKey = "tenant-directory-snapshot-v1"u8.ToArray();
    const string ChunkKeyPrefix = "tenant-directory-snapshot-v1/chunk/";

    readonly IKvClient _client;
    readonly string _route;
    readonly KvDurability _durability;
    readonly int _frameSize;

    /// <summary>Creates a tenant snapshot store with the default Fitz frame size and buffered commits.</summary>
    /// <param name="client">The Fitz KV client.</param>
    /// <param name="route">The snapshot base route.</param>
    public FitzKvTenantDirectorySnapshotStore(IKvClient client, string route)
        : this(client, route, KvDurability.Buffered, FitzLimits.MaxFrameSize)
    {
    }

    /// <summary>Creates a tenant snapshot store with the default buffered persistence choice.</summary>
    /// <param name="client">The Fitz KV client.</param>
    /// <param name="route">The snapshot base route.</param>
    /// <param name="frameSize">The largest transport frame accepted by this client's Fitz connection.</param>
    public FitzKvTenantDirectorySnapshotStore(IKvClient client, string route, int frameSize)
        : this(client, route, KvDurability.Buffered, frameSize)
    {
    }

    /// <summary>Creates a tenant snapshot store with an explicit KV persistence choice.</summary>
    /// <param name="client">The Fitz KV client.</param>
    /// <param name="route">The snapshot base route.</param>
    /// <param name="durability">The persistence requested when committing a snapshot.</param>
    public FitzKvTenantDirectorySnapshotStore(IKvClient client, string route, KvDurability durability)
        : this(client, route, durability, FitzLimits.MaxFrameSize)
    {
    }

    /// <summary>Creates a tenant snapshot store with explicit persistence and transport limits.</summary>
    /// <param name="client">The Fitz KV client.</param>
    /// <param name="route">The snapshot base route.</param>
    /// <param name="durability">The persistence requested when committing a snapshot.</param>
    /// <param name="frameSize">The largest transport frame accepted by this client's Fitz connection.</param>
    public FitzKvTenantDirectorySnapshotStore(IKvClient client, string route, KvDurability durability, int frameSize)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _route = FitzKvCheckpoints.Route(route, nameof(route));
        _durability = FitzKvCheckpoints.RequireDurability(durability);
        ArgumentOutOfRangeException.ThrowIfLessThan(frameSize, FitzLimits.MinFrameSize, nameof(frameSize));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(frameSize, FitzLimits.MaxFrameSize, nameof(frameSize));
        _frameSize = frameSize;
    }

    /// <inheritdoc />
    public async ValueTask<TenantDirectorySnapshot?> LoadAsync(
        EventStreamPattern pattern,
        CancellationToken ct = default
    )
    {
        ArgumentNullException.ThrowIfNull(pattern);
        var route = Route(pattern);
        var stored = await FitzKvCheckpoints.GetAsync(_client, route, ManifestKey, ct).ConfigureAwait(false);

        if (stored is not KvFound { Value: var storedBytes })
            return null;

        var manifest = DecodeManifest(storedBytes.Span);
        var tenants = new List<TenantId>();
        var maximumChunkBytes = ChunkValueBudget(route, 0);
        var batchCount = ReadBatchCount(route, maximumChunkBytes);

        for (var offset = 0; offset < manifest.ChunkCount;)
        {
            var count = Math.Min(batchCount, manifest.ChunkCount - offset);
            var requests = new KvGetBatchRequest[count];

            for (var index = 0; index < count; index++)
                requests[index] = new KvGetBatchRequest(route, ChunkKey(offset + index));

            var values = await _client.GetBatchAsync(requests, ct).ConfigureAwait(false);

            if (values.Count != count)
                throw new InvalidDataException("Fitz returned an invalid number of tenant snapshot chunks.");

            foreach (var value in values)
            {
                if (value is not KvFound { Value: var bytes })
                    throw new InvalidDataException("A Fitz tenant snapshot manifest references a missing chunk.");

                var decoded = JsonSerializer.Deserialize(bytes.Span, FitzJsonContext.Default.StringArray)
                              ?? throw new InvalidDataException("A Fitz tenant snapshot chunk is empty.");

                foreach (var tenant in decoded)
                    tenants.Add(new TenantId(tenant));
            }

            offset += count;
        }

        return new TenantDirectorySnapshot(DecodeCursor(manifest.Cursor), tenants);
    }

    /// <inheritdoc />
    public async ValueTask<bool> TrySaveAsync(
        EventStreamPattern pattern,
        EventCursor? expectedCursor,
        TenantDirectorySnapshot snapshot,
        CancellationToken ct = default
    )
    {
        ArgumentNullException.ThrowIfNull(pattern);
        ArgumentNullException.ThrowIfNull(snapshot);
        var route = Route(pattern);
        IKvTransaction tx;

        try
        {
            tx = await _client.BeginAsync(route, KvMode.ReadWrite, ct).ConfigureAwait(false);
        }
        catch (KvException ex) when (ex.DomainCode == FitzErrorCodes.KvIsolationConflict)
        {
            // Another directory is saving this pattern's roster. Its transaction holds the
            // resource lock, so this pass can keep its own cursor and retry on a later pass.
            return false;
        }

        await using (tx)
        {
            var committed = false;

            try
            {
                var stored = await tx.GetAsync(ManifestKey, ct).ConfigureAwait(false);
                var current = stored is KvFound { Value: var storedBytes } ? DecodeManifest(storedBytes.Span) : null;
                var actual = current is null ? (EventCursor?)null : DecodeCursor(current.Cursor);

                if (actual != expectedCursor)
                    return false;

                var chunks = EncodeChunks(route, snapshot.ActiveTenants);
                var manifestBytes = JsonSerializer.SerializeToUtf8Bytes(
                    new FitzTenantDirectorySnapshotManifest(FormatVersion, snapshot.Cursor.Value, chunks.Count),
                    FitzJsonContext.Default.FitzTenantDirectorySnapshotManifest);

                if (manifestBytes.Length > ValueBudget(route, ManifestKey.Length))
                    throw new InvalidOperationException("The Fitz frame cannot hold the tenant snapshot manifest.");

                for (var index = 0; index < chunks.Count; index++)
                    await tx.PutAsync(ChunkKey(index), chunks[index], ct).ConfigureAwait(false);

                for (var index = chunks.Count; index < (current?.ChunkCount ?? 0); index++)
                    await tx.DeleteAsync(ChunkKey(index), ct).ConfigureAwait(false);

                // The roster chunks and their cursor become visible together with this manifest.
                await tx.PutAsync(ManifestKey, manifestBytes, ct).ConfigureAwait(false);
                await tx.CommitAsync(_durability, ct).ConfigureAwait(false);
                committed = true;
                return true;
            }
            finally
            {
                if (!committed)
                    await FitzKvCheckpoints.RollbackAsync(tx).ConfigureAwait(false);
            }
        }
    }

    string Route(EventStreamPattern pattern) =>
        FitzKvCheckpoints.WorkloadRoute(_route, "tenant-directory", pattern.ToString());

    List<byte[]> EncodeChunks(string route, IReadOnlyList<TenantId> activeTenants)
    {
        var tenants = activeTenants.Select(tenant => tenant.Value).Order(StringComparer.Ordinal);
        var chunks = new List<byte[]>();
        var current = new List<string>();
        var currentBytes = 2;
        var maximumBytes = Math.Min(PreferredChunkBytes, ChunkValueBudget(route, 0));

        foreach (var tenant in tenants)
        {
            var encodedBytes = JsonEncodedText.Encode(tenant).EncodedUtf8Bytes.Length + 2;
            var nextBytes = currentBytes + (current.Count == 0 ? 0 : 1) + encodedBytes;

            if (nextBytes > maximumBytes && current.Count > 0)
            {
                chunks.Add(SerializeChunk(current));
                current.Clear();
                currentBytes = 2;
                nextBytes = currentBytes + encodedBytes;
            }

            if (nextBytes > maximumBytes)
                throw new InvalidOperationException("A tenant identity is too large for the configured Fitz frame.");

            current.Add(tenant);
            currentBytes = nextBytes;
        }

        if (current.Count > 0)
            chunks.Add(SerializeChunk(current));

        return chunks;
    }

    static byte[] SerializeChunk(List<string> tenants) =>
        JsonSerializer.SerializeToUtf8Bytes(tenants.ToArray(), FitzJsonContext.Default.StringArray);

    int ChunkValueBudget(string route, int index) => ValueBudget(route, ChunkKey(index).Length);

    int ValueBudget(string route, int keyBytes)
    {
        var budget = _frameSize - PutOverheadBytes - Encoding.UTF8.GetByteCount(route) - keyBytes;
        return budget > 0
            ? budget
            : throw new InvalidOperationException("The Fitz frame cannot hold a tenant snapshot KV entry.");
    }

    int ReadBatchCount(string route, int chunkBytes)
    {
        var key = ChunkKey(0);
        var itemBytes = FitzOperationalFrames.BatchItemBytes(new KvGetBatchRequest(route, key));
        var responseItemBytes = chunkBytes + itemBytes + 8;
        var responseBudget = _frameSize - FitzOperationalFrames.BatchHeaderBytes;
        var requestBudget = responseBudget / itemBytes;
        var responseCount = responseBudget / responseItemBytes;
        return Math.Max(1, Math.Min(MaximumReadBatchCount, Math.Min(requestBudget, responseCount)));
    }

    static ReadOnlyMemory<byte> ChunkKey(int index) =>
        Encoding.UTF8.GetBytes(ChunkKeyPrefix + index.ToString("D10", CultureInfo.InvariantCulture));

    static FitzTenantDirectorySnapshotManifest DecodeManifest(ReadOnlySpan<byte> value)
    {
        var manifest = JsonSerializer.Deserialize(value, FitzJsonContext.Default.FitzTenantDirectorySnapshotManifest)
                       ?? throw new InvalidDataException("The persisted tenant directory snapshot is empty.");

        if (manifest.Version != FormatVersion || manifest.ChunkCount < 0)
            throw new InvalidDataException("The persisted tenant directory snapshot has an unsupported format.");

        return manifest;
    }

    static EventCursor DecodeCursor(string? cursor) =>
        cursor is null ? EventCursor.Start : new EventCursor(cursor);
}

sealed record FitzTenantDirectorySnapshotManifest(int Version, string? Cursor, int ChunkCount);
