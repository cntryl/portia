using System.Text;

namespace Cntryl.Portia;

/// <summary>Encodes keys for tables sharing a Fitz projection resource.</summary>
public static class FitzKvProjectionKey
{
    /// <summary>Combines a nonempty table prefix and logical text key with a NUL separator.</summary>
    public static ReadOnlyMemory<byte> Text(string prefix, string key)
    {
        _ = IdentityText.Require(prefix, nameof(prefix));
        _ = IdentityText.Require(key, nameof(key));
        return Encoding.UTF8.GetBytes(prefix + '\0' + key);
    }
}
