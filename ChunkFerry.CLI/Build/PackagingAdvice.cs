using ChunkFerry.CLI.Services;
using ChunkFerry.CLI.Workspace;
using ChunkFerry.Common.Hashing;
using ChunkFerry.Common.Manifest;
using ChunkFerry.Common.Release;

namespace ChunkFerry.CLI.Build;

/// <summary>Finds files whose packaging makes updates large, for <c>analyze</c> and as warnings of <c>build</c>.</summary>
internal static class PackagingAdvice
{
    public const string Guide = "https://chunkferry.dev/packaging-game-files";

    /// <summary>Smaller files cost little however they are packed.</summary>
    internal const long MinCompressedSize = 1 << 20;
    internal const long MinChangedSize = 8 << 20;
    private const double MostlyNew = 0.90;
    private const double Incompressible = 0.95;

    /// <summary>The most files <c>build</c> warns about.</summary>
    internal const int MaxBuildWarnings = 5;

    // Media is compressed by nature and one file is one asset.
    private static readonly HashSet<string> Media = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp3", ".ogg", ".opus", ".m4a", ".aac", ".flac", ".wma", ".mp4", ".webm", ".mkv", ".mov", ".bik", ".bk2", ".usm",
        ".jpg", ".jpeg", ".png", ".webp", ".gif", ".avif", ".jxl",
    };

    /// <summary>One file with a problem.</summary>
    /// <param name="Cause">A few words for a table.</param>
    public sealed record Finding(string Cause, ServiceWarning Warning);

    /// <param name="path">The release path.</param>
    /// <param name="inPrevious">The previous version has a file at this path.</param>
    /// <param name="newBytes">Bytes of the file in chunks the previous version does not have.</param>
    /// <param name="newStored">Those chunks, compressed.</param>
    public static Finding? Check(string path, string fullPath, long size, bool inPrevious, long newBytes, long newStored)
    {
        if (size < MinCompressedSize) return null;
        if (CompressedStreamDetector.Detect(fullPath) is { } format)
            return new Finding($"compressed as one stream ({format})", new ServiceWarning("build.compressedAsOne",
                $"'{path}' is compressed as one stream ({format}): a small change can make players download most of it again. " +
                $"Compress each asset on its own instead: {Guide}", path));
        if (inPrevious && size >= MinChangedSize && newBytes >= size * MostlyNew && newStored >= newBytes * Incompressible
            && !Media.Contains(Path.GetExtension(path)))
            return new Finding("almost everything changed", new ServiceWarning("build.mostlyChanged",
                $"Almost everything in '{path}' changed since the previous version. Usual causes: many assets compressed as one stream, " +
                $"a changed compression setting, encryption, or a build that is not repeatable. See {Guide}", path));
        return null;
    }

    /// <summary>The warnings of a finished build, largest files first. Only advice: a file or release it cannot read is skipped.</summary>
    /// <param name="previousPath">The previous release's folder; null when there is none.</param>
    public static IReadOnlyList<ServiceWarning> ForBuild(string inputPath, string versionPath, ReleaseManifest manifest, string? previousPath)
    {
        try
        {
            var table = ReadTable(versionPath, manifest);
            var (oldFiles, oldChunks) = ReadPrevious(previousPath);
            var findings = new List<(long Size, ServiceWarning Warning)>();
            for (var i = 0; i < manifest.Files.Count; i++)
            {
                var file = manifest.Files[i];
                if (file.Strategy == UpdateStrategy.Delete || file.Size < MinCompressedSize) continue;
                long newBytes = 0, newStored = 0;
                foreach (var index in table.GetFileChunks(i))
                {
                    var chunk = table.Chunks[index];
                    if (oldChunks.Contains(chunk.Hash)) continue;
                    newBytes += chunk.Length;
                    newStored += chunk.CompressedLength;
                }
                var fullPath = Path.Combine(inputPath, file.Path.Replace('/', Path.DirectorySeparatorChar));
                if (Check(file.Path, fullPath, file.Size, oldFiles.Contains(file.Path), newBytes, newStored) is { } finding)
                    findings.Add((file.Size, finding.Warning));
            }
            return Limit([.. findings.OrderByDescending(f => f.Size).Select(f => f.Warning)], MaxBuildWarnings);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidReleaseException)
        {
            return [];
        }
    }

    /// <summary>The first <paramref name="max"/> warnings; the last one says how many were left out.</summary>
    internal static IReadOnlyList<ServiceWarning> Limit(List<ServiceWarning> warnings, int max)
    {
        if (warnings.Count <= max) return warnings;
        var last = warnings[max - 1];
        return [.. warnings.Take(max - 1), last with { Message = $"{last.Message} ({warnings.Count - max} more files have such a problem.)" }];
    }

    private static (HashSet<string> Files, HashSet<Hash256> Chunks) ReadPrevious(string? path)
    {
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (path is null || !File.Exists(Path.Combine(path, ReleaseLayout.ManifestFileName))) return (files, []);
        var manifest = ReleaseMetadata.DecodeManifest(File.ReadAllBytes(Path.Combine(path, ReleaseLayout.ManifestFileName)));
        ReleaseValidator.Validate(manifest);
        files.UnionWith(manifest.Files.Where(f => f.Strategy != UpdateStrategy.Delete).Select(f => f.Path));
        return (files, [.. ReadTable(path, manifest).Chunks.Select(c => c.Hash)]);
    }

    private static ChunkTable ReadTable(string path, ReleaseManifest manifest) => ReleaseMetadata.DecodeChunkTable(
        File.ReadAllBytes(Path.Combine(path, ReleaseLayout.ChunkTableFileName)), manifest.ChunkTable, manifest.Files.Count);
}
