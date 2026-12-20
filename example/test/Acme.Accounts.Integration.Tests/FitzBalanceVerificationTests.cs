using System.Collections.Generic;
using System.Linq;
using Acme.Accounts.Common.Features.Transactions.Events;
using Acme.Accounts.Core.Features.Accounts.Aggregates;
using Acme.Accounts.Core.Features.Transactions.Aggregates;
using Cntryl.Fitz;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Acme.Accounts.Integration.Tests;

/// <summary>Exercises host-wide admission and request-owned verification of Fitz balance evidence.</summary>
public sealed class FitzBalanceVerificationTests
{
    const int Slots = 8;

    /// <summary>A canceled waiter has already loaded its snapshot and issues no live reads.</summary>
    [Fact]
    public async Task ShouldCancelWithoutReadingEvidenceGivenAllVerificationSlotsAreOccupied()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var host = new BalanceHost();
        var occupied = host.OccupySlots(ct);
        using var canceled = CancellationTokenSource.CreateLinkedTokenSource(ct);

        // Act
        var waiting = host.GetAsync(canceled.Token);
        await canceled.CancelAsync();
        var error = await Record.ExceptionAsync(() => waiting);
        var readsWhileOccupied = host.Evidence.OpeningReads;
        host.Evidence.Release();
        var completed = await Task.WhenAll(occupied).WaitAsync(ct);

        // Assert
        _ = Assert.IsAssignableFrom<OperationCanceledException>(error);
        Assert.Equal(Slots + 1, host.Snapshots);
        Assert.Equal(Slots, readsWhileOccupied);
        Assert.All(completed, result => Assert.Equal(host.Balance, result.Value));
        Assert.Equal(Slots, host.Evidence.OpeningReads);
        Assert.Equal(Slots, host.Evidence.PostingReads);
    }

    /// <summary>A provider timeout releases its slot and the next caller verifies both records.</summary>
    [Fact]
    public async Task ShouldAdmitNextCallerGivenProviderFailureInAnOccupiedSlot()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var host = new BalanceHost();
        var occupied = host.OccupySlots(ct);
        var waiting = host.GetAsync(ct);
        var readsWhileOccupied = host.Evidence.OpeningReads;

        // Act
        host.Evidence.FailFirst();
        var failure = await occupied[0].WaitAsync(ct);
        var completed = await waiting.WaitAsync(TimeSpan.FromSeconds(5), ct);
        host.Evidence.Release();
        var others = await Task.WhenAll(occupied.Skip(1)).WaitAsync(ct);

        // Assert
        Assert.Equal(Slots, readsWhileOccupied);
        Assert.Equal(RequestErrorKind.Unavailable, failure.Error?.Kind);
        Assert.Equal(host.Balance, completed.Value);
        Assert.All(others, result => Assert.Equal(host.Balance, result.Value));
        Assert.Equal(Slots + 1, host.Evidence.OpeningReads);
        Assert.Equal(Slots, host.Evidence.PostingReads);
    }

    /// <summary>A queued reader refuses a snapshot whose posting has been replaced or dropped.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldRejectUnconfirmedBalanceGivenPostingChangesWhileWaiting(bool drop)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var host = new BalanceHost();
        var occupied = host.OccupySlots(ct);
        var waiting = host.GetAsync(ct);
        var readsWhileOccupied = host.Evidence.OpeningReads;
        var snapshotsWhileOccupied = host.Snapshots;

        // Act
        host.Evidence.ChangePosting(drop);
        host.Evidence.Release();
        var results = await Task.WhenAll(occupied.Append(waiting)).WaitAsync(ct);

        // Assert
        Assert.Equal(Slots, readsWhileOccupied);
        Assert.Equal(Slots + 1, snapshotsWhileOccupied);
        Assert.All(results, result => Assert.Equal(RequestErrorKind.Unavailable, result.Error?.Kind));
        Assert.Equal(Slots + 1, host.Evidence.OpeningReads);
        Assert.Equal(Slots + 1, host.Evidence.PostingReads);
    }

    /// <summary>Two callers can share a snapshot while all live verification slots are occupied.</summary>
    [Fact]
    public async Task ShouldShareSnapshotGivenNoVerificationSlotsAreFree()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        await using var host = new BalanceHost(shareSnapshots: true);
        var occupied = new Task<Result<AccountReadModel>>[Slots];

        for (var index = 0; index < occupied.Length; index++)
        {
            occupied[index] = host.GetAsync(ct);
            await host.Evidence.WaitForOpeningAsync(index, ct);
        }

        using var snapshot = host.PauseNextSnapshot();

        // Act
        var first = host.GetAsync(ct);
        await snapshot.Started.WaitAsync(TimeSpan.FromSeconds(5), ct);
        var second = host.GetAsync(ct);
        snapshot.Release();
        host.Evidence.Release();
        var results = await Task.WhenAll(occupied.Append(first).Append(second)).WaitAsync(ct);

        // Assert
        Assert.Equal(Slots + 1, host.Snapshots);
        Assert.All(results, result => Assert.Equal(host.Balance, result.Value));
        Assert.Equal(Slots + 2, host.Evidence.OpeningReads);
        Assert.Equal(Slots + 2, host.Evidence.PostingReads);
    }

    sealed class BalanceHost : IAsyncDisposable
    {
        static readonly TenantId Tenant = new("north");
        readonly ServiceProvider _services;
        SnapshotPause? _snapshotPause;
        int _snapshots;

        internal BalanceHost(bool shareSnapshots = false)
        {
            var id = Uuid.CreateVersion4();
            var postingId = Uuid.CreateVersion4();
            Balance = new AccountReadModel(id, 25);
            var opening = Record(Account.StreamFor(Tenant, id),
                new AccountOpened(new ActorAttribution("operator", "test")), id);
            var posting = Record(Transaction.StreamFor(Tenant, postingId), new TransactionPosted(id, 25), postingId);
            var history = new AccountProjectionHistory(DomainEventPosition.FromRecord(opening), DomainEventPosition.FromRecord(posting));
            var accountKey = "account\0" + id;
            var snapshot = new Dictionary<string, KvGetResult>(StringComparer.Ordinal)
            {
                [accountKey] = new KvFound(FitzBalanceReadTests.Encode(new AccountProjectionEntry(Balance, history),
                    AccountsJsonContext.Default.AccountProjectionEntry))
            };
            FitzBalanceReadTests.AddPublication(snapshot);
            var kv = FitzBalanceReadTests.ReadProbe.Create(snapshot, key =>
            {
                if (key != accountKey)
                    return Task.CompletedTask;

                _ = Interlocked.Increment(ref _snapshots);
                return Interlocked.Exchange(ref _snapshotPause, null)?.PauseAsync() ?? Task.CompletedTask;
            });
            Evidence = new EvidenceReader(opening, posting);
            var services = new ServiceCollection();
            _ = services.AddSingleton<IDomainEventReader>(Evidence);
            var declaration = AccountsPortiaExtensions.BalanceProjection.ForVersion(AccountsPortiaExtensions.BalanceVersion);
            _ = services.AddScoped(_ => new FitzAccountRepository(kv, "kv://portia/accounts/test", declaration));
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["Accounts:ShareBalanceReads"] = shareSnapshots.ToString() })
                .Build();
            _ = services.AddPortia().AddAccountsFitzStorage(configuration);
            _services = services.BuildServiceProvider();
        }

        internal AccountReadModel Balance { get; }
        internal EvidenceReader Evidence { get; }
        internal int Snapshots => Volatile.Read(ref _snapshots);

        internal Task<Result<AccountReadModel>>[] OccupySlots(CancellationToken ct) =>
            Enumerable.Range(0, Slots).Select(_ => GetAsync(ct)).ToArray();

        internal SnapshotPause PauseNextSnapshot()
        {
            var pause = new SnapshotPause();
            Volatile.Write(ref _snapshotPause, pause);
            return pause;
        }

        internal async Task<Result<AccountReadModel>> GetAsync(CancellationToken ct)
        {
            await using var scope = _services.CreateAsyncScope();
            var reader = scope.ServiceProvider.GetRequiredService<IAccountReadRepository>();
            return await reader.GetAsync(Tenant, Balance.AccountId, ct);
        }

        public ValueTask DisposeAsync()
        {
            Evidence.Release();
            return _services.DisposeAsync();
        }

        static DomainEventRecord Record(EventStreamAddress stream, DomainEvent value, Uuid aggregate)
        {
            value.AttachMetadata(new DomainEventMetadata(Uuid.CreateVersion4(), aggregate, 1, DateTimeOffset.UnixEpoch));
            return new DomainEventRecord(stream, value, 0, new EventCursor("1"));
        }
    }

    sealed class SnapshotPause : IDisposable
    {
        readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal Task Started => _started.Task;

        internal Task PauseAsync()
        {
            _started.SetResult();
            return _release.Task;
        }

        internal void Release() => _release.TrySetResult();

        public void Dispose() => Release();
    }

    sealed class EvidenceReader(DomainEventRecord opening, DomainEventRecord posting) : IDomainEventReader
    {
        readonly TaskCompletionSource[] _started = Enumerable.Range(0, Slots)
            .Select(_ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
        readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        readonly TaskCompletionSource _first = new(TaskCreationOptions.RunContinuationsAsynchronously);
        readonly DomainEventRecord _originalPosting = posting;
        DomainEventRecord? _posting = posting;
        int _openingReads;
        int _postingReads;

        internal int OpeningReads => Volatile.Read(ref _openingReads);
        internal int PostingReads => Volatile.Read(ref _postingReads);

        internal Task WaitForOpeningAsync(int index, CancellationToken ct) =>
            _started[index].Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

        internal void Release() => _release.TrySetResult();
        internal void FailFirst() => _first.TrySetException(new TimeoutException("Fitz did not answer the live read."));

        internal void ChangePosting(bool drop)
        {
            var replacement = _originalPosting.Event with { };
            replacement.AttachMetadata(_originalPosting.Event.Metadata with { EventId = Uuid.CreateVersion4() });
            Volatile.Write(ref _posting, drop ? null : _originalPosting with { Event = replacement });
        }

        public async ValueTask<DomainEventRecord?> ReadRecordAsync(EventStreamAddress stream, ulong offset, CancellationToken ct)
        {
            if (stream == opening.Stream)
            {
                var call = Interlocked.Increment(ref _openingReads);

                if (call <= Slots)
                    _started[call - 1].SetResult();

                if (call == 1)
                    await Task.WhenAny(_first.Task, _release.Task).Unwrap().WaitAsync(ct);
                else if (call <= Slots)
                    await _release.Task.WaitAsync(ct);

                return opening;
            }

            Assert.Equal(_originalPosting.Stream, stream);
            Assert.Equal(_originalPosting.ResourceOffset, offset);
            _ = Interlocked.Increment(ref _postingReads);
            return Volatile.Read(ref _posting);
        }

        public IAsyncEnumerable<DomainEventRecord> ReadAsync(EventStreamAddress stream, ulong fromOffset, CancellationToken ct) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<DomainEventRecord> ReadAsync(EventStreamPattern pattern, EventCursor cursor, CancellationToken ct) =>
            throw new NotSupportedException();
    }
}
