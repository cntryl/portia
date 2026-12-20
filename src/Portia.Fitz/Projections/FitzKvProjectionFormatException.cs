namespace Cntryl.Portia;

/// <summary>Indicates that an existing Fitz projection row cannot be interpreted by the configured table.</summary>
public sealed class FitzKvProjectionFormatException : NotSupportedException
{
    internal FitzKvProjectionFormatException(string format, Exception? inner = null)
        : base($"The stored Fitz projection value does not match format '{format}'. Rebuild into a new projection generation.", inner)
    {
    }
}
