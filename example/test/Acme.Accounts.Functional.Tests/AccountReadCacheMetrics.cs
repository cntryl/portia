namespace Acme.Accounts.Functional.Tests;

/// <summary>Isolates the test that observes the process-wide read-cache meter.</summary>
[CollectionDefinition(DisableParallelization = true)]
public sealed class AccountReadCacheMetrics;
