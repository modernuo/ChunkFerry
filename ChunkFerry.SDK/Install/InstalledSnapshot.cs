using ChunkFerry.Common.Release;
using ChunkFerry.SDK.Release;

namespace ChunkFerry.SDK.Install;

/// <summary>
/// The installed release's <see cref="ReleaseSnapshot"/> in <c>.chunkferry/release.bin</c>: what update packs start
/// from, and how the installed files with supplied boundaries were cut. Untrusted on read and only an optimisation: anything wrong with
/// it means the full manifest and chunk table are downloaded.
/// </summary>
internal static class InstalledSnapshot
{
    // "CFIR", the 64 hex digits of the release's manifest.json.zst hash, then the snapshot as one zstd frame.
    private static readonly byte[] Magic = "CFIR"u8.ToArray();
    private const int HeaderSize = 4 + 64;

    /// <summary>The snapshot saved for the release with <paramref name="manifestSha256"/>, or null.</summary>
    public static byte[]? TryLoad(string root, string? manifestSha256)
    {
        if (manifestSha256 is not { Length: 64 }) return null;
        try
        {
            var path = InstallLayout.InstalledReleasePath(root);
            var info = new FileInfo(path);
            if (!info.Exists || info.Length > ReleaseSnapshot.MaxSize) return null;
            if (!IsFor(path, manifestSha256)) return null;
            return ReleaseSnapshot.Decompress(File.ReadAllBytes(path).AsSpan(HeaderSize));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidReleaseException)
        {
            return null;
        }
    }

    /// <summary>
    /// Saves <paramref name="release"/>'s snapshot unless it is already there. A release that was not loaded from its files
    /// has none to save.
    /// </summary>
    /// <exception cref="IOException">The file could not be written.</exception>
    public static void Save(string root, LoadedRelease release)
    {
        release = release.Patched?.Full ?? release;
        if (release.ManifestJson.IsEmpty || release.ManifestSha256.Length != 64) return;
        var path = InstallLayout.InstalledReleasePath(root);
        if (release.IsInstalledSnapshot) return;
        if (ReleaseSnapshot.TryEncode(release.ManifestJson.Span, release.Chunks) is not { } snapshot) return;
        // The whole content is compared: a damaged file would cost every later update its pack.
        if (TryLoad(root, release.ManifestSha256) is { } saved && saved.AsSpan().SequenceEqual(snapshot)) return;

        var temp = path + ".tmp";
        using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            stream.Write(Magic);
            stream.Write(System.Text.Encoding.ASCII.GetBytes(release.ManifestSha256));
            stream.Write(ReleaseSnapshot.Compress(snapshot));
            stream.Flush(flushToDisk: true);
        }
        File.Move(temp, path, overwrite: true);
    }

    private static bool IsFor(string path, string manifestSha256)
    {
        Span<byte> header = stackalloc byte[HeaderSize];
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 1);
        return stream.ReadAtLeast(header, HeaderSize, throwOnEndOfStream: false) == HeaderSize
               && header[..4].SequenceEqual(Magic)
               && System.Text.Ascii.Equals(header[4..], manifestSha256);
    }
}
