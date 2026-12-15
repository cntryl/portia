using System.Text;

namespace Cntryl.Portia;

/// <summary>Exercises failure evidence through the operational journal and authorized APIs.</summary>
public sealed class OperationalFailureDetailTests
{
    /// <summary>A journal retry reuses the redacted diagnostic, with reads restricted to the exact scope.</summary>
    /// <param name="redactorThrows">Whether the optional redactor throws.</param>
    /// <param name="sqlState">The provider's original code.</param>
    [Theory]
    [InlineData(null, "42P01")]
    [InlineData(false, "42P01")]
    [InlineData(true, "42P01")]
    [InlineData(null, "sql!?")]
    public async Task ShouldRetainSafeDetailGivenWrappedFailureAndLostAcknowledgement(bool? redactorThrows, string sqlState)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var target = new OperationalTarget("projector", "stream://tenant/events/*", new OperationalScope("tenant"));
        var options = new OperationalOptions
        {
            JournalRetryDelay = TimeSpan.FromMilliseconds(1),
            BlockNotificationScopes = [target.Scope, OperationalScope.Global]
        };
        var client = new FakeKvClient();
        var journal = new FitzOperationalStore(client, "kv://test/state/progress", options.BlockNotificationScopes);
        var topology = new EmptyApplicationTopology();
        var redactor = redactorThrows is { } throws ? new Redactor(throws) : null;
        var session = new OperationalSession(journal, options, topology, TimeProvider.System, redactor: redactor);
        await session.AcquireAsync(target, ProcessorKinds.Projector, new OperationalProcessingSettings(1, 1, 1, 1, 1),
            ProjectionCheckpoint.Start, ct);
        var cause = new Cntryl.Cassie.CassieException("private-provider-message", sqlState);
        var wrapped = new ProcessorFailureException(target.Identity, ProjectionCheckpoint.Start,
            ProcessorFailureStage.Handling, innerException: cause);
        var api = new PortiaOperations(TestOperationalAuthorizer.Configuration(), journal, options, topology,
            new TestOperationalAuthorizer(), null);
        var tenant = TestOperationalAuthorizer.AdministratorActor(scope: "tenant");
        var global = TestOperationalAuthorizer.AdministratorActor();
        client.CommitAcknowledgementFailure = new IOException("response lost");

        // Act
        await session.RecordFailureAsync(wrapped, null, ct);

        // Assert
        var block = session.State.Block!;
        var attempt = await api.TraceCausalityAsync(tenant, target, block.AttemptId, ct);
        var detail = Assert.IsType<OperationalFailureDetail>(attempt.FailureDetail);
        Assert.Equal(cause.GetType().FullName, detail.ExceptionType);
        Assert.Equal(sqlState == "42P01" ? "42P01" : null, detail.ProviderCode);
        Assert.Equal(redactor is null ? 0 : 1, redactor?.Calls ?? 0);
        Assert.Equal(redactorThrows == false ? new string('a', 1020) + "🙂" : null, detail.Message);

        foreach (var value in client.Committed.Values)
        {
            var stored = Encoding.UTF8.GetString(value);
            Assert.DoesNotContain("private-provider-message", stored, StringComparison.Ordinal);
            Assert.DoesNotContain("stack_trace", stored, StringComparison.Ordinal);
        }

        Assert.Equal(1, (await api.GetSystemHealthAsync(tenant, target.Scope, ct)).Notifications!.Pending);
        Assert.Equal(0, (await api.GetSystemHealthAsync(global, OperationalScope.Global, ct)).Notifications!.Pending);
        Assert.IsType<UnauthorizedAccessException>(await Record.ExceptionAsync(() =>
            api.GetSystemHealthAsync(global, target.Scope, ct).AsTask()));
        Assert.IsType<UnauthorizedAccessException>(await Record.ExceptionAsync(() =>
            api.TraceCausalityAsync(global, target, block.AttemptId, ct).AsTask()));
    }

    sealed class Redactor(bool throws) : IOperationalFailureRedactor
    {
        internal int Calls { get; private set; }

        public string Redact(Exception exception)
        {
            Calls++;
            return throws ? throw new InvalidOperationException("private-redactor-message") : new string('a', 1020) + "🙂🙂";
        }
    }
}
