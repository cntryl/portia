using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.Net;
using Acme.Accounts.Tests.Support;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Acme.Accounts.Functional.Tests;

/// <summary>Observes the process-wide read-cache meter in isolation.</summary>
[Trait("Category", "DockerIntegration")]
[Collection(typeof(AccountReadCacheMetrics))]
public sealed class AccountReadCacheTests(PortiaXunitFixture fixture, FitzTestFixture fitz, CassieTestFixture cassie)
    : AccountHostTest(fixture, fitz, cassie)
{
    /// <summary>Two authorized queries can share the database read and still verify their evidence independently.</summary>
    [Fact]
    public async Task ShouldVerifyForEachCallerGivenOneSharedSnapshotLoad()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var account = Uuid.CreateVersion4();
        await using var test = await Fixture.CreateTestAsync(AddFitzAndPostgresAsync, ct);
        var database = test.GetResource<PostgresTestDatabase>();
        var settings = PostgresSettings(database.ConnectionString);
        var options = new PortiaHostOptions
        {
            Settings = settings.Settings,
            ConfigureServices = services => services.AddSingleton<IDomainEventReader>(static scope =>
                new BalanceEvidenceCounter(scope.GetRequiredService<IEventStore>()))
        };
        await using var api = await test.StartWebHostAsync<AccountsApi>("api", options, ct);
        await using var worker = await test.StartHostAsync<AccountsWorker>("worker", settings, ct);
        using var client = AuthenticatedClient(api, account);
        using var outsider = AuthenticatedClient(api, Uuid.CreateVersion4());
        using var opened = await OpenFundedAsync(client, account, ct);
        _ = await WaitForBalanceAsync(client, account, 500, ct);
        var evidence = (BalanceEvidenceCounter)api.Services.GetRequiredService<IDomainEventReader>();
        var before = evidence.ExactReads;
        await using var connection = new NpgsqlConnection(database.ConnectionString);
        await connection.OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await using var command = new NpgsqlCommand("LOCK TABLE account_ledger_balance IN ACCESS EXCLUSIVE MODE", connection, transaction);
        _ = await command.ExecuteNonQueryAsync(ct);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var joined = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var metrics = new MeterListener
        {
            InstrumentPublished = static (instrument, owner) =>
            {
                if (instrument.Meter.Name == PortiaTelemetry.SourceName && instrument.Name == "portia.read_cache.operation")
                    owner.EnableMeasurementEvents(instrument);
            }
        };
        metrics.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            foreach (var (key, value) in tags)
            {
                if (key == "portia.operation" && value is "miss")
                    _ = started.TrySetResult();

                if (key == "portia.operation" && value is "shared-load")
                    _ = joined.TrySetResult();
            }
        });
        metrics.Start();

        // Act
        var firstRead = client.GetAsync(Route(account), ct);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        var secondRead = client.GetAsync(Route(account), ct);
        await joined.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        using var denied = await outsider.GetAsync(Route(account), ct);
        await transaction.CommitAsync(ct);
        using var first = await firstRead;
        using var second = await secondRead;

        // Assert
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Equal(4, evidence.ExactReads - before);
    }

    sealed class BalanceEvidenceCounter(IDomainEventReader inner) : IDomainEventReader
    {
        int _exactReads;

        internal int ExactReads => Volatile.Read(ref _exactReads);

        public ValueTask<DomainEventRecord?> ReadRecordAsync(EventStreamAddress stream, ulong offset, CancellationToken ct)
        {
            _ = Interlocked.Increment(ref _exactReads);
            return inner.ReadRecordAsync(stream, offset, ct);
        }

        public IAsyncEnumerable<DomainEventRecord> ReadAsync(EventStreamAddress stream, ulong fromOffset, CancellationToken ct) =>
            inner.ReadAsync(stream, fromOffset, ct);

        public IAsyncEnumerable<DomainEventRecord> ReadAsync(EventStreamPattern pattern, EventCursor cursor, CancellationToken ct) =>
            inner.ReadAsync(pattern, cursor, ct);
    }
}
