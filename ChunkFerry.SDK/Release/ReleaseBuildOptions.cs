using ChunkFerry.Common.Chunking;
using ChunkFerry.Common.Manifest;
using ChunkFerry.Common.Release;

namespace ChunkFerry.SDK.Release;

public enum ReleaseBuildPhase { Scanning, Chunking, Compressing, Writing, Complete }

public readonly record struct ReleaseBuildProgress(
    ReleaseBuildPhase Phase, int FilesDone, int FilesTotal, long BytesDone, long BytesTotal, string? CurrentFile);

/// <param name="DeleteEntries">Number of <see cref="UpdateStrategy.Delete"/> entries (tombstones and owner-set deletes) in the manifest.</param>
public sealed record ReleaseBuildResult(
    ReleaseManifest Manifest, int UniqueChunks, long RawBytes, long UniqueRawBytes, long StoredBytes, int DeleteEntries)
{
    /// <summary>Non-fatal problems, in file order (see <see cref="ReleaseBuildWarningCodes"/>).</summary>
    public IReadOnlyList<ReleaseBuildWarning> Warnings { get; init; } = [];
}

/// <summary>A non-fatal build problem.</summary>
/// <param name="Code">One of <see cref="ReleaseBuildWarningCodes"/>.</param>
/// <param name="Path">The release-relative path it concerns.</param>
public sealed record ReleaseBuildWarning(string Code, string Message, string? Path = null);

public static class ReleaseBuildWarningCodes
{
    /// <summary>A format plugin could not read a file it detected; the file was built plain (no format).</summary>
    public const string FormatFallback = "build.formatFallback";
}

/// <summary>Options for <see cref="ReleaseBuilder"/>.</summary>
public sealed class ReleaseBuildOptions
{
    public ChunkingOptions Chunking { get; init; } = ChunkingOptions.LargeFiles;
    public int CompressionLevel { get; init; } = 19;
    public long TargetBundleSize { get; init; } = 64L << 20;
    public int MaxConcurrency { get; init; } = Environment.ProcessorCount;

    /// <summary>Files smaller than this get <see cref="UpdateStrategy.HashCheck"/> instead of Delta.</summary>
    public long MinDeltaSize { get; init; } = 64 * 1024;

    /// <summary>
    /// Asks for the <see cref="ContentBoundaries"/> of a file (release path, size in bytes): the ascending offsets where its
    /// pieces start, or null to cut it as usual. Supplied boundaries win over format plugins. Called in parallel. Offsets
    /// that do not fit the file fail the build.
    /// </summary>
    public Func<string, long, IReadOnlyList<long>?>? Boundaries { get; init; }

    /// <summary>Compressed media where delta is useless (strategy AlwaysCompressed).</summary>
    public IReadOnlySet<string> CompressedMediaExtensions { get; init; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".mp3", ".ogg", ".mp4", ".webm", ".m4a", ".aac",
        ".jpg", ".jpeg", ".png", ".webp", ".gif",
        ".zip", ".gz", ".bz2", ".xz", ".zst"
    };

    /// <summary>
    /// <see cref="GlobPattern"/>s (relative '/' paths, case-insensitive; a pattern without '/' matches at any depth)
    /// for source files never listed. ".chunkferry/**" is always excluded. An invalid pattern makes
    /// <see cref="ReleaseBuilder.BuildAsync"/> throw <see cref="ArgumentException"/> before any I/O.
    /// </summary>
    public IReadOnlyList<string> ExcludePatterns { get; init; } =
        ["*.pdb", "*.log", "**/.git/**", ".gitignore", "*.tmp", "*.pstmp"];

    /// <summary>
    /// Absolute file or folder paths never listed, whatever their names (a folder excludes everything below it); paths
    /// outside the source matter only when a link in the source leads to them. For files the caller owns beside the game files, such as a workspace's own state
    /// and signing keys when the source folder contains the workspace. Compared case-insensitively on Windows.
    /// </summary>
    public IReadOnlyList<string> ExcludePaths { get; init; } = [];

    /// <summary>
    /// <see cref="GlobPattern"/>s; the first matching one wins and marks the file as a strategy override. Precedence:
    /// override &gt; the deciding managed rule's strategy &gt; the default (size and extension based).
    /// </summary>
    public IReadOnlyList<(string Pattern, UpdateStrategy Strategy)> StrategyOverrides { get; init; } = [];

    /// <summary>
    /// The release's managed set, written to the manifest. In rules mode only source files in scope are listed.
    /// </summary>
    public ManagedSet Managed { get; init; } = ManagedSet.Exact;

    /// <summary>
    /// The release this one replaces. Each path it listed that is no longer listed (including its own tombstones)
    /// becomes a <see cref="UpdateStrategy.Delete"/> tombstone, unless it has left the managed scope.
    /// </summary>
    public ReleaseManifest? PreviousManifest { get; init; }

    /// <summary>Defaults to <see cref="DateTime.UtcNow"/>; the only non-deterministic manifest field.</summary>
    public DateTime? BuildDate { get; init; }

    public IReadOnlyDictionary<string, string>? Metadata { get; init; }
}
