namespace Cntryl.Portia;

// Directory participation gates execution after actor and resource authorization succeeds.
static class TenantParticipationAdmission
{
    internal static async ValueTask<Result> CheckAsync(
        ITenantDirectory? directory,
        TenantId tenant,
        CancellationToken ct
    )
    {
        ct.ThrowIfCancellationRequested();
        var participation = TenantParticipation.Unknown;

        if (directory is not null)
        {
            try
            {
                participation = await directory.GetParticipationAsync(tenant, ct).ConfigureAwait(false);
            }
            catch (Exception failure) when (!ct.IsCancellationRequested && !FatalFailure.Contains(failure))
            {
                // A failed snapshot has no confirmed membership.
            }
        }

        ct.ThrowIfCancellationRequested();

        return participation switch
        {
            TenantParticipation.Active => Result.Success,
            TenantParticipation.Inactive => RequestError.Validation("The application does not serve the request's tenant."),
            _ => RequestError.Unavailable("The tenant directory cannot confirm participation.")
        };
    }
}
