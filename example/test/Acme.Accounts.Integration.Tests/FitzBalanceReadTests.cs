using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Cntryl.Fitz;

namespace Acme.Accounts.Integration.Tests;

/// <summary>A verified balance only needs its own history and the persisted generation format.</summary>
public sealed class FitzBalanceReadTests
{
    static readonly JsonSerializerOptions ProgressJson = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    /// <summary>The balance and source progress share the same native snapshot after the generation is selected.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldReadOnlyBalanceAndFormatGivenCurrentGeneration(bool wrongAccount)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var account = Uuid.CreateVersion4();
        var position = new DomainEventPosition(new EventStreamAddress("north", AccountsPortiaExtensions.StreamArea, account.ToString()),
            0, Uuid.CreateVersion4());
        var entry = new AccountProjectionEntry(new AccountReadModel(wrongAccount ? Uuid.CreateVersion4() : account, 25), new AccountProjectionHistory(position, position));
        var key = "account\0" + account;
        var declaration = AccountsPortiaExtensions.BalanceProjection.ForVersion(AccountsPortiaExtensions.BalanceVersion);
        var identity = declaration.BindTenant(new TenantId("north")).Checkpoint;
        var checkpointKey = string.Join('\0', "checkpoint", identity.ComponentName, identity.Pattern, identity.RebuildId);
        var reads = new List<string>();
        var checkpoint = new ProjectionCheckpoint(new EventCursor("current"));
        var snapshot = new Dictionary<string, KvGetResult>(StringComparer.Ordinal)
        {
            [checkpointKey] = new KvFound(EncodeProgress(checkpoint, position)),
            [key] = new KvFound(Encode(entry, AccountsJsonContext.Default.AccountProjectionEntry))
        };
        AddPublication(snapshot);
        var kv = ReadProbe.Create(snapshot, key =>
        {
            reads.Add(key);
            return Task.CompletedTask;
        });
        var repository = new FitzAccountRepository(kv, "kv://portia/accounts/test", declaration);

        // Act
        var result = await repository.ReadBalanceAsync(identity, account, ct);

        // Assert
        if (wrongAccount)
            Assert.Equal(RequestErrorKind.Unavailable, result.Error?.Kind);
        else
            Assert.Equal(entry, result.Value);

        Assert.Equal(["portia-projection-fence\0", checkpointKey, key], reads);
    }

    internal static void AddPublication(Dictionary<string, KvGetResult> values)
    {
        var model = AccountsPortiaExtensions.BalanceVersion;
        values["portia-projection-versions\0"] = new KvFound(JsonSerializer.SerializeToUtf8Bytes(new
        {
            format = 1,
            active = new { generation = model, model_version = model, owner = "test", fence = 1, target = "" }
        }));
        values["portia-projection-fence\0"] = new KvFound(JsonSerializer.SerializeToUtf8Bytes(new
        {
            format = 1,
            owner = "test",
            fence = 1,
            model_version = model,
            @sealed = false
        }));
    }

    internal static byte[] EncodeProgress(ProjectionCheckpoint checkpoint, DomainEventPosition? position) =>
        [.. "portia-projection-progress-v1\0"u8, .. JsonSerializer.SerializeToUtf8Bytes(
            new { cursor = checkpoint.Cursor.ToString(), position }, ProgressJson)];

    internal static byte[] Encode<T>(T value, JsonTypeInfo<T> type) =>
        [.. "accounts-projection-v1\0"u8, .. JsonSerializer.SerializeToUtf8Bytes(value, type)];

    /// <summary>Records native reads issued by the repository in the snapshot transaction.</summary>
    public class ReadProbe : DispatchProxy
    {
        Dictionary<string, KvGetResult> _values = null!;
        Func<string, Task> _onRead = null!;

        internal static IKvClient Create(Dictionary<string, KvGetResult> values, Func<string, Task> onRead)
        {
            var client = Create<IKvClient, ReadProbe>();
            var probe = (ReadProbe)(object)client;
            probe._values = values;
            probe._onRead = onRead;
            return client;
        }

        /// <inheritdoc />
        protected override object Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == nameof(IKvClient.BeginAsync))
            {
                var transaction = Create<IKvTransaction, ReadProbe>();
                var probe = (ReadProbe)(object)transaction;
                probe._values = _values;
                probe._onRead = _onRead;
                return Task.FromResult(transaction);
            }

            if (targetMethod?.Name == nameof(IKvClient.GetBatchAsync))
            {
                var requests = (IReadOnlyList<KvGetBatchRequest>)args![0]!;
                return Task.FromResult<IReadOnlyList<KvGetResult>>(requests.Select(request =>
                    _values.GetValueOrDefault(Encoding.UTF8.GetString(request.Key.Span), KvNotFound.Instance)).ToArray());
            }

            if (targetMethod?.Name == nameof(IKvTransaction.GetAsync))
            {
                var key = Encoding.UTF8.GetString(((ReadOnlyMemory<byte>)args![0]!).Span);
                return GetAsync(key);
            }

            return targetMethod?.Name == nameof(IAsyncDisposable.DisposeAsync)
                ? ValueTask.CompletedTask : throw new InvalidOperationException($"Unexpected call '{targetMethod?.Name}'.");
        }

        async Task<KvGetResult> GetAsync(string key)
        {
            await _onRead(key);
            return _values.GetValueOrDefault(key, KvNotFound.Instance);
        }
    }
}
