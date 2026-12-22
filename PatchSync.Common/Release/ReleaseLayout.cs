namespace PatchSync.Common.Release;

/// <summary>Names and paths of release artifacts on the CDN / in a workspace version directory.</summary>
public static class ReleaseLayout
{
    public const string ManifestFileName = "manifest.json";
    public const string ChunkTableFileName = "chunks.bin";
    public const string BundlesDirectory = "bundles";

    public static string BundlePath(int index) => $"{BundlesDirectory}/{index:D4}.psb";

    public static string VersionPrefix(string version) => $"versions/{version}/";
}
