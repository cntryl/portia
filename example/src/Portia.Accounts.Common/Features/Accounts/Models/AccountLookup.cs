namespace Portia.Accounts.Common.Features.Accounts.Models;

/// <summary>Identifies the account to read from a tenant's projection snapshot.</summary>
public sealed record AccountLookup(TenantId Tenant, Uuid AccountId);
