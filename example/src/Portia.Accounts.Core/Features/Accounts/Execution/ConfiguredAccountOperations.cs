namespace Portia.Accounts.Core.Features.Accounts.Execution;

sealed class ConfiguredAccountOperations(IConfiguration configuration) : IAccountOperations
{
    public bool IsAvailable(TenantId tenant) =>
        !bool.TryParse(configuration["Accounts:Paused"], out var paused) || !paused;
}
