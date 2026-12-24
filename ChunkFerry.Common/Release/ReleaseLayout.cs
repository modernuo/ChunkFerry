namespace ChunkFerry.Common.Release;

/// <summary>Names and paths of release artifacts on the CDN / in a workspace version directory.</summary>
public static class ReleaseLayout
{
    public const string ManifestFileName = "manifest.json.zst";
    public const string ChunkTableFileName = "chunks.bin.zst";
    public const string BundlesDirectory = "bundles";

    /// <summary>Holds update packs, one per earlier release.</summary>
    public const string UpdatesDirectory = "updates";

    /// <summary>The index file of the update pack that starts from the release with this <c>manifest.json.zst</c> hash.</summary>
    public static string UpdatePackPath(string fromManifestSha256) => UpdateFile(fromManifestSha256, ".cfu");

    /// <summary>The data file of that update pack.</summary>
    public static string UpdateDataPath(string fromManifestSha256) => UpdateFile(fromManifestSha256, ".cfb");

    private static string UpdateFile(string sha256, string extension)
    {
        ArgumentNullException.ThrowIfNull(sha256);
        if (sha256.Length != 64) throw new ArgumentException("A lowercase hex SHA-256 is expected.", nameof(sha256));
        return $"{UpdatesDirectory}/{sha256[..16]}{extension}";
    }

    public static string BundlePath(int index) => $"{BundlesDirectory}/{index:D4}.cfb";

    /// <summary>Whether <paramref name="path"/> is exactly what <see cref="BundlePath"/> gives for some index.</summary>
    internal static bool IsBundlePath(string path)
    {
        const string prefix = BundlesDirectory + "/", suffix = ".cfb";
        return path.Length > prefix.Length + suffix.Length
            && int.TryParse(path.AsSpan(prefix.Length, path.Length - prefix.Length - suffix.Length),
                System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var index)
            && path == BundlePath(index);
    }

    public static string VersionPrefix(string version) => $"versions/{version}/";
}
