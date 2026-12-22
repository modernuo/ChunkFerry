using PatchSync.Common.Chunking;
using PatchSync.Common.Manifest;

namespace PatchSync.Common.Release;

/// <summary>Thrown when a release manifest or chunk table is malformed or violates a format limit.</summary>
public sealed class InvalidReleaseException : FormatException
{
    public InvalidReleaseException(string message) : base(message) { }
}

/// <summary>The schema 2 release manifest (<c>manifest.json</c>).</summary>
public sealed record ReleaseManifest
{
    public const int CurrentSchemaVersion = 2;

    public required int SchemaVersion { get; init; }
    public required string Version { get; init; }
    public required DateTime BuildDate { get; init; }
    public required ChunkingParameters Chunking { get; init; }
    public required ChunkTableRef ChunkTable { get; init; }
    public required IReadOnlyList<BundleRef> Bundles { get; init; }
    public required IReadOnlyList<ReleaseFile> Files { get; init; }
    /// <summary>The managed set (D7). Always written; absent in JSON = exact (the listed files).</summary>
    public ManagedSet Managed { get; init; } = ManagedSet.Exact;
    public IReadOnlyDictionary<string, string>? Metadata { get; init; }
}

/// <summary>Chunking parameters recorded in the manifest.</summary>
public sealed record ChunkingParameters(string Algorithm, int MinSize, int AverageSize, int MaxSize, int Normalization)
{
    public ChunkingOptions ToOptions() => new()
    {
        MinSize = MinSize,
        AverageSize = AverageSize,
        MaxSize = MaxSize,
        Normalization = Normalization,
    };

    public static ChunkingParameters From(string algorithm, ChunkingOptions options) =>
        new(algorithm, options.MinSize, options.AverageSize, options.MaxSize, options.Normalization);
}

/// <summary>Reference to <c>chunks.bin</c>, pinned by size and SHA-256.</summary>
public sealed record ChunkTableRef(string Path, long Size, string Sha256, int ChunkCount);

/// <summary>A bundle file: concatenated independent zstd frames.</summary>
public sealed record BundleRef(string Path, long Size);

/// <summary>A file in the release. Its chunk list is at the same index in the chunk table.</summary>
public sealed record ReleaseFile
{
    public required string Path { get; init; }
    public required long Size { get; init; }
    public required string Sha256 { get; init; }
    public UpdateStrategy Strategy { get; init; } = UpdateStrategy.Delta;
    /// <summary>Container format id (null = plain file).</summary>
    public string? Format { get; init; }
    public string? BaseHash { get; init; }
    public bool IsStrategyOverride { get; init; }
}
