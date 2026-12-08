namespace Cntryl.Portia;

/// <summary>A projection store that validates the identity it serves before processing.</summary>
interface IProjectorBoundStore
{
    void EnsureServes(CheckpointIdentity identity);
}
