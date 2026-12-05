namespace Portia.Accounts.Core.Features.Accounts.Execution;

sealed class ConfiguredAccountTenantScope(TenantId configuredTenant) : IAccountTenantScope
{
    public bool Serves(TenantId tenant) => tenant == configuredTenant;
}
