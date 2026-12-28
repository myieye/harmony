using System.Security.Cryptography;
using System.Text;

namespace SIL.Harmony.Core;

/// <summary>
/// A lookup key as snapshots store it: a hash in the shape of an id, in the list of the object's references. So finding
/// objects by key is the lookup that finds the objects referencing an id, with the same indexes.
/// </summary>
internal static class LookupKey
{
    /// <summary>The hash is stored and compared on every client, so it must never change.</summary>
    public static Guid ToId(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        return new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(key)).AsSpan(0, 16), bigEndian: true);
    }
}
