namespace Cntryl.Portia;

/// <summary>The application directory's current observation of one tenant.</summary>
public enum TenantParticipation
{
    /// <summary>The directory cannot yet confirm whether the application serves the tenant.</summary>
    Unknown,

    /// <summary>The directory confirms the tenant is inactive.</summary>
    Inactive,

    /// <summary>The directory confirms the tenant is active.</summary>
    Active
}
