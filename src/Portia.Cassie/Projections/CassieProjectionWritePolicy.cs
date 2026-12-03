namespace Cntryl.Portia;

/// <summary>Controls the durability declaration for Cassie projection transactions.</summary>
public enum CassieProjectionWritePolicy
{
    /// <summary>Use Cassie's buffered default durability.</summary>
    CassieDefault,

    /// <summary>Allow replayable durability; retained events and checkpoint-based recovery are required.</summary>
    Replayable
}
