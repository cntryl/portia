namespace Cntryl.Portia;

/// <summary>Checks the matched release latency budget.</summary>
public sealed class AccountsLatencyQualificationTests
{
    /// <summary>Either command latency or durable visibility can fail the release budget.</summary>
    [Theory]
    [InlineData(110, 220, null)]
    [InlineData(111, 220, "command p95")]
    [InlineData(110, 221, "visibility p99")]
    public void ShouldApplyLatencyBudgetGivenMatchedCampaign(double command, double visibility, string? regression)
    {
        // Arrange
        var observations = Enumerable.Repeat((new AccountsLatency(100, 200), new AccountsLatency(command, visibility)), 6).ToArray();

        // Act
        var failure = Record.Exception(() => AccountsLatencyQualification.RequireWithinBudget(observations));

        // Assert
        if (regression is null)
            Assert.Null(failure);
        else
            Assert.Contains(regression, Assert.IsType<InvalidOperationException>(failure).Message, StringComparison.Ordinal);
    }

    /// <summary>A partial campaign cannot pass the performance budget.</summary>
    [Fact]
    public void ShouldRejectIncompleteEvidenceGivenMissingPairs()
    {
        // Arrange
        (AccountsLatency Baseline, AccountsLatency Candidate)[] one = [(new(100, 200), new(100, 200))];

        // Act
        var failure = Record.Exception(() => AccountsLatencyQualification.RequireWithinBudget(one));

        // Assert
        Assert.Contains("six", Assert.IsType<InvalidOperationException>(failure).Message, StringComparison.Ordinal);
    }
}
