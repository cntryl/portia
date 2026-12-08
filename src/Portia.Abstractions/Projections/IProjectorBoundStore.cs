namespace Cntryl.Portia;

/// <summary>A projection store that validates its identity and ability to process events.</summary>
interface IProjectorBoundStore
{
    void EnsureServes(CheckpointIdentity identity);

    void EnsureWritable()
    {
    }
}
