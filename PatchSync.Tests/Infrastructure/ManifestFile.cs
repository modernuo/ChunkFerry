using System.Text;
using PatchSync.Common.Release;

namespace PatchSync.Tests.Infrastructure;

/// <summary>Reads and rewrites a published <c>manifest.json.zst</c> as JSON text, for tests that tamper with it.</summary>
public static class ManifestFile
{
    public static string ReadJson(string path) => ToJson(File.ReadAllBytes(path));

    public static string ToJson(byte[] file) =>
        Encoding.UTF8.GetString(ReleaseMetadata.Decompress(file, ReleaseMetadata.MaxManifestSize, "manifest"));

    /// <summary>Compresses any text, valid JSON or not.</summary>
    public static void WriteJson(string path, string json) =>
        File.WriteAllBytes(path, ReleaseMetadata.Compress(Encoding.UTF8.GetBytes(json)));
}
