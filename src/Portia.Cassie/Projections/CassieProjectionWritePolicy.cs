namespace Cntryl.Portia;

/// <summary>Controls the durability declaration for Cassie projection transactions.</summary>
public enum CassieProjectionWritePolicy
{
    /// <summary>Use Cassie's configured default, which may use background cloud durability.</summary>
    CassieDefault,

    /// <summary>Request synchronous local or strict cloud durability.</summary>
    Strict,

    /// <summary>Allow replayable durability; retained events and checkpoint-based recovery are required.</summary>
    Replayable
}
