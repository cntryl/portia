using System.Reflection;
using Cntryl.Fitz;

namespace Acme.Accounts.Integration.Tests;

/// <summary>Balance reads report broker outages as retryable unavailability instead of server errors.</summary>
public sealed class FitzAccountRepositoryAvailabilityTests
{
    /// <summary>A read that loses the broker before, during, or after sending reports unavailable.</summary>
    /// <param name="failure">The broker failure the Fitz SDK raises.</param>
    [Theory]
    [InlineData("timeout")]
    [InlineData("connection")]
    public async Task ShouldReportUnavailableGivenBrokerFailureDuringRead(string failure)
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        Exception error = failure == "timeout"
            ? new RequestTimeoutException("The broker did not answer in time.")
            : new ConnectionException("The broker connection closed.");
        var declaration = AccountsPortiaExtensions.BalanceProjection.ForVersion(AccountsPortiaExtensions.BalanceVersion);
        var repository = new FitzAccountRepository(FailingKvClient.Create(error), "kv://portia/accounts/test", declaration);
        var identity = declaration.BindTenant(new TenantId("north")).Checkpoint;

        // Act
        var result = await repository.ReadAsync(identity, Uuid.CreateVersion4(), ct);

        // Assert
        Assert.False(result.IsSuccess);
        Assert.Equal(RequestErrorKind.Unavailable, result.Error?.Kind);
    }

    /// <summary>Fails every Fitz KV call with one SDK exception.</summary>
    public class FailingKvClient : DispatchProxy
    {
        Exception? _error;

        /// <summary>Creates a client whose every call throws <paramref name="error" />.</summary>
        /// <param name="error">The failure to raise.</param>
        /// <returns>The failing client.</returns>
        public static IKvClient Create(Exception error)
        {
            var client = Create<IKvClient, FailingKvClient>();
            ((FailingKvClient)(object)client)._error = error;
            return client;
        }

        /// <inheritdoc />
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => throw _error!;
    }
}
