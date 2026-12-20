using System.Collections.Generic;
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

    /// <summary>Once a generation is initialized, the balance snapshot needs two reads in one transaction.</summary>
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
        var identity = new CheckpointIdentity(AccountsPortiaExtensions.BalanceProjection.Name,
            EventStreamPattern.ForPattern("north", AccountsPortiaExtensions.StreamArea));
        var checkpointKey = string.Join('\0', "checkpoint", identity.ComponentName, identity.Pattern, "");
        var reads = new List<string>();
        var progress = JsonSerializer.SerializeToUtf8Bytes(
            new { cursor = "current", position }, ProgressJson);
        var kv = ReadProbe.Create(new Dictionary<string, KvGetResult>(StringComparer.Ordinal)
        {
            [checkpointKey] = new KvFound((byte[])[.. "portia-projection-progress-v1\0"u8, .. progress]),
            [key] = new KvFound(Encode(entry, AccountsJsonContext.Default.AccountProjectionEntry))
        }, key =>
        {
            reads.Add(key);
            return Task.CompletedTask;
        });
        var repository = new FitzAccountRepository(kv, "kv://portia/accounts/test");

        // Act
        var result = await repository.ReadBalanceAsync(identity, account, ct);

        // Assert
        if (wrongAccount)
            Assert.Equal(RequestErrorKind.Unavailable, result.Error?.Kind);
        else
            Assert.Equal(entry, result.Value);

        Assert.Equal([checkpointKey, key], reads);
    }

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
