using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Cntryl.Portia;

/// <summary>
///     Encodes Fitz KV checkpoint keys and the standalone checkpoint store's values. Projection stores
///     share the key encoding and commit their source evidence with the cursor.
/// </summary>
static class FitzKvCheckpoints
{
    static ReadOnlySpan<byte> FormatPrefix => "portia-checkpoint-v1\0"u8;

    /// <summary>
    ///     Validates a Fitz KV route up front, so a misshapen one fails at construction rather than on
    ///     every read and write the broker then rejects for the life of the process.
    /// </summary>
    public static string Route(string? route, string parameterName)
    {
        var segments = route?.StartsWith("kv://", StringComparison.Ordinal) == true
            ? route[5..].Split('/')
            : [];
        return segments.Length == 3 && segments.All(FleetRunOptions.IsSegment)
            ? route!
            : throw new ArgumentException(
                "A Fitz KV route must be kv://{realm}/{area}/{resource} with exact nonblank segments.",
                parameterName);
    }

    /// <summary>Builds the deterministic key for one checkpoint identity.</summary>
    public static ReadOnlyMemory<byte> Key(CheckpointIdentity identity) =>
        Encoding.UTF8.GetBytes(string.Join(
            '\0', "checkpoint", identity.ComponentName, identity.Pattern, identity.RebuildId ?? string.Empty));

    /// <summary>Encodes a backend-owned cursor; the prefix alone represents <see cref="EventCursor.Start" />.</summary>
    public static ReadOnlyMemory<byte> Encode(EventCursor cursor)
    {
        var cursorBytes = Encoding.UTF8.GetBytes(cursor.ToString());
        var value = new byte[FormatPrefix.Length + cursorBytes.Length];
        FormatPrefix.CopyTo(value);
        cursorBytes.CopyTo(value.AsSpan(FormatPrefix.Length));
        return value;
    }

    /// <summary>Decodes the versioned opaque cursor format; unknown encodings are rejected.</summary>
    public static EventCursor Decode(ReadOnlySpan<byte> value)
    {
        if (value.StartsWith(FormatPrefix))
        {
            return value.Length == FormatPrefix.Length
                ? EventCursor.Start
                : new EventCursor(Encoding.UTF8.GetString(value[FormatPrefix.Length..]));
        }

        throw new InvalidDataException("The persisted Fitz checkpoint has an unknown encoding.");
    }

    /// <summary>
    ///     Reads the stored checkpoint for an identity, or <see cref="ProjectionCheckpoint.Start" />
    ///     when nothing has been saved yet.
    /// </summary>
    public static async ValueTask<ProjectionCheckpoint> LoadAsync(
        IKvClient client,
        string route,
        CheckpointIdentity identity,
        CancellationToken ct
    )
    {
        var result = await GetAsync(client, route, Key(identity), ct).ConfigureAwait(false);
        return result switch
        {
            KvFound { Value: var bytes } when FitzKvProjectionStore.IsProjectionProgress(bytes.Span) =>
                FitzKvProjectionStore.DecodeProgress(result, identity).Checkpoint,
            KvFound { Value: var bytes } => new ProjectionCheckpoint(Decode(bytes.Span)),
            _ => ProjectionCheckpoint.Start
        };
    }

    /// <summary>Reads one committed KV value in a batched call.</summary>
    public static async Task<KvGetResult> GetAsync(
        IKvClient client,
        string route,
        ReadOnlyMemory<byte> key,
        CancellationToken ct
    )
    {
        var results = await client.GetBatchAsync([new KvGetBatchRequest(route, key)], ct).ConfigureAwait(false);

        if (results.Count != 1)
            throw new InvalidDataException("Fitz returned an invalid number of results for one batched KV read.");

        return results[0];
    }

    /// <summary>
    ///     Opens a Fitz KV transaction, translating a concurrent writer into the shared
    ///     <see cref="ProjectionConcurrencyException" />. Fitz KV locks a resource at BEGIN rather than
    ///     detecting the conflict at COMMIT, so a losing writer is rejected before it ever stages
    ///     anything — that has to reach the caller as the same retryable failure a commit conflict does,
    ///     or a hosted component sees an untranslated broker exception and never reloads its checkpoint.
    /// </summary>
    public static async Task<IKvTransaction> BeginAsync(
        IKvClient client,
        string route,
        KvMode mode,
        string subject,
        CheckpointIdentity identity,
        CancellationToken ct
    )
    {
        try
        {
            return await client.BeginAsync(route, mode, ct).ConfigureAwait(false);
        }
        catch (KvException ex) when (ex.DomainCode == FitzErrorCodes.KvIsolationConflict)
        {
            throw Conflict(subject, identity, ex);
        }
    }

    /// <summary>
    ///     Derives the Fitz KV resource one workload — a component in one realm — transacts against
    ///     from a configured base route. Fitz KV locks a resource exclusively for a ReadWrite
    ///     transaction's whole lifetime rather than the keys it touches, so any two workloads sharing a
    ///     resource contend for that one lock purely because they were pointed at one route: different
    ///     reactors behind the app's single checkpoint store, different projectors given the same route,
    ///     or — since every tenant instance of a per-tenant component shares its name and runs
    ///     concurrently — every tenant of one component. Deriving the resource from the component and
    ///     realm makes that sharing impossible to configure. The suffix is a stable hash rather than
    ///     the raw values, since neither is guaranteed to be a legal route segment on its own.
    /// </summary>
    public static string WorkloadRoute(string route, string componentName, string realm)
    {
        _ = IdentityText.Require(componentName, nameof(componentName));
        _ = IdentityText.Require(realm, nameof(realm));
        return DerivedRoute(route, [componentName, realm]);
    }

    static string DerivedRoute(string route, string[] fields)
    {
        var segments = route[5..].Split('/');
        var identity = JsonSerializer.SerializeToUtf8Bytes(fields,
            FitzJsonContext.Default.StringArray);
        var suffix = Convert.ToHexStringLower(SHA256.HashData(identity))[..16];
        return $"kv://{segments[0]}/{segments[1]}/{segments[2]}-{suffix}";
    }

    /// <summary>
    ///     Derives the resource for the workload a checkpoint belongs to. A bound per-tenant pattern's
    ///     realm is its tenant.
    /// </summary>
    public static string WorkloadRoute(string route, CheckpointIdentity identity) =>
        WorkloadRoute(route, identity.ComponentName, identity.Pattern.Realm);

    /// <summary>Isolates a projection candidate by its complete bound checkpoint identity.</summary>
    public static string ProjectionRoute(string route, CheckpointIdentity identity) =>
        identity.RebuildId is { } candidate
            ? DerivedRoute(route, [identity.ComponentName, identity.Pattern.ToString(), candidate])
            : WorkloadRoute(route, identity);

    public static string VersionRoute(string route, CheckpointIdentity identity) =>
        DerivedRoute(route, ["portia", "projection-versions", identity.ComponentName, identity.Pattern.ToString()]);

    /// <summary>
    ///     Builds the shared conflict failure, so BEGIN and COMMIT conflicts read alike. It names the
    ///     component and stream area but not the pattern: a per-tenant pattern's realm is the tenant,
    ///     and this message reaches error logs and trace exception events.
    /// </summary>
    public static ProjectionConcurrencyException Conflict(
        string subject,
        CheckpointIdentity identity,
        Exception cause
    ) =>
        new($"{subject} for '{identity.ComponentName}' in stream area '{identity.Pattern.Area ?? "*"}' conflicted "
            + "with a concurrent writer; reload the authoritative checkpoint before retrying.", cause);

    /// <summary>Rejects undefined persistence choices before opening a transaction.</summary>
    public static KvDurability RequireDurability(KvDurability durability) => Enum.IsDefined(durability)
        ? durability
        : throw new ArgumentOutOfRangeException(nameof(durability), durability, "Unknown Fitz KV durability.");

    /// <summary>Best-effort rollback that never replaces the failure that caused it.</summary>
    public static async Task RollbackAsync(IKvTransaction transaction)
    {
        try
        {
            await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // Preserve the put or commit failure that caused the rollback.
        }
    }
}
