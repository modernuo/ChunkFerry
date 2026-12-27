using System.Security.Cryptography;

namespace ChunkFerry.SDK.Internal;

internal static class FileHash
{
    /// <summary>Whether the file's SHA-256 is <paramref name="sha256"/> (hex, any case).</summary>
    public static bool Matches(string fullPath, string sha256)
    {
        using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20);
        return Convert.ToHexString(SHA256.HashData(stream)).Equals(sha256, StringComparison.OrdinalIgnoreCase);
    }
}
