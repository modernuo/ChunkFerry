namespace ChunkFerry.Common.Release;

/// <summary>Names and paths of release artifacts on the CDN / in a workspace version directory.</summary>
public static class ReleaseLayout
{
    public const string ManifestFileName = "manifest.json.zst";
    public const string ChunkTableFileName = "chunks.bin.zst";
    public const string BundlesDirectory = "bundles";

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
