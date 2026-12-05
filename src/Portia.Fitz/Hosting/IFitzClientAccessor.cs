namespace Cntryl.Portia;

/// <summary>Provides Portia's managed Fitz client to explicitly configured provider adapters.</summary>
public interface IFitzClientAccessor
{
    /// <summary>Gets the shared authenticated client used for normal application traffic.</summary>
    IFitzClient Client { get; }
}
