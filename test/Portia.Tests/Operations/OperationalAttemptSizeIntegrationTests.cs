using System.Text.Json;
using Microsoft.Extensions.Hosting;

namespace Cntryl.Portia;

/// <summary>Pins what one processing attempt costs the journal as the application around it grows.</summary>
[Collection(FitzBrokerCollectionDefinition.Name)]
[Trait("Category", "BrokerIntegration")]
public sealed class OperationalAttemptSizeIntegrationTests(FitzBrokerFixture broker)
{
    // Timestamps drop trailing zeroes, so two records of the same attempt can differ by a few bytes.
    const int TimestampVariance = 32;

    /// <summary>Thousands of registered requests and processors add nothing to an attempt's record.</summary>
    [Fact]
    public async Task ShouldKeepAttemptRecordSizeGivenLargerApplication()
    {
        // Arrange
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(45));
        await using var client = await broker.CreateClientAsync();

        // Act
        var small = await RecordAttemptAsync(client, static (application, _) => application, deadline.Token);
        var large = await RecordAttemptAsync(client, static (application, realm) => application
            .AddLargeRequestCatalog()
            .AddIdleReactors(EventStreamPattern.ForPattern(realm, "idle"), 64), deadline.Token);

        // Assert
        Assert.Equal(small.Topology.Requests.Count + LargeApplication.RequestCount, large.Topology.Requests.Count);
        Assert.Equal(small.Topology.Processors.Count + 64, large.Topology.Processors.Count);
        TestContext.Current.TestOutputHelper!.WriteLine($"Attempt record: {small.Bytes} and {large.Bytes} bytes.");
        Assert.InRange(large.Bytes, small.Bytes - TimestampVariance, small.Bytes + TimestampVariance);
    }

    static async Task<(int Bytes, ApplicationTopology Topology)> RecordAttemptAsync(
        FitzClient client,
        Func<PortiaBuilder, string, PortiaBuilder> grow,
        CancellationToken ct
    )
    {
        var realm = "attempt-size-" + Uuid.CreateVersion4();
        var target = new OperationalTarget("attempt-size", $"stream://{realm}/source/*", OperationalScope.Global);
        var serializer = TestJson.DomainSerializer(new DomainEventTypeCatalog().Register<ValueChanged>(1, "value-changed"));
        var events = new FitzEventStore(client.Stream, serializer);
        var id = Uuid.CreateVersion4();
        await events.AppendAsync(new EventStreamAddress(realm, "source", id.ToString()), 0,
            [DomainEventSeed.Attach(new ValueChanged(1), id, 1)], ct);
        var services = new ServiceCollection();
        _ = services.AddSingleton<IDomainEventSerializer>(serializer);
        _ = grow(services.AddPortia()
            .AddFitz(client, fitz => fitz.DisableRequestWorkers().UseOperations($"kv://{realm}/portia/checkpoints"))
            .AddReactor<AttemptSizeReactor>(target.Processor, target.Identity.Pattern), realm)
            .AddWorkers();
        await using var provider = services.BuildServiceProvider();
        using var worker = provider.GetServices<IHostedService>().OfType<PortiaWorkloadService>().Single();
        await provider.GetRequiredService<PortiaDependencyStartup>().RunOrJoinAsync(ct);
        await worker.StartAsync(ct);

        try
        {
            var journal = provider.GetRequiredService<FitzOperationalStore>();

            while (true)
            {
                if (await journal.ReadAsync(target, ct) is
                    { Attempts: [{ Outcome: OperationalAttemptOutcomes.Committed } attempt] })
                {
                    return (JsonSerializer.SerializeToUtf8Bytes(attempt, FitzJsonContext.Default.OperationalAttempt).Length,
                        provider.GetRequiredService<IApplicationTopology>().Describe());
                }

                await Task.Delay(50, ct);
            }
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    internal sealed class AttemptSizeReactor : IReactorHandler<ValueChanged>
    {
        public ValueTask<Result> HandleAsync(IReactorContext<ValueChanged> context, CancellationToken ct) =>
            ValueTask.FromResult(Result.Success);
    }
}
