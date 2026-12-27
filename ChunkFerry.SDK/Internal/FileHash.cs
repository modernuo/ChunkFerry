using System.Security.Cryptography;

namespace ChunkFerry.SDK.Internal;

internal static class FileHash
{
    /// <summary>The file's SHA-256 as lowercase hex.</summary>
    public static string Compute(string fullPath)
    {
        using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    /// <summary>Whether the file's SHA-256 is <paramref name="sha256"/> (hex, any case).</summary>
    public static bool Matches(string fullPath, string sha256) => Same(Compute(fullPath), sha256);

    /// <summary>Whether two hex hashes are equal in any case.</summary>
    public static bool Same(string a, string b) => a.Equals(b, StringComparison.OrdinalIgnoreCase);
}
