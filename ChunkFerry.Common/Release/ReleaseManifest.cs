using System.Text.Json.Serialization;
using ChunkFerry.Common.Chunking;
using ChunkFerry.Common.Manifest;

namespace ChunkFerry.Common.Release;

/// <summary>Thrown when a release manifest or chunk table is malformed or violates a format limit.</summary>
public sealed class InvalidReleaseException : FormatException
{
    public InvalidReleaseException(string message) : base(message) { }
}

/// <summary>The release manifest (<c>manifest.json.zst</c>).</summary>
public sealed record ReleaseManifest
{
    public const int CurrentSchemaVersion = 1;

    public required int SchemaVersion { get; init; }
    public required string Version { get; init; }
    public required DateTime BuildDate { get; init; }
    public required ChunkingParameters Chunking { get; init; }
    public required ChunkTableRef ChunkTable { get; init; }
    public required IReadOnlyList<BundleRef> Bundles { get; init; }
    public required IReadOnlyList<ReleaseFile> Files { get; init; }
    /// <summary>The managed set: which install paths the release owns.</summary>
    public required ManagedSet Managed { get; init; }
    public IReadOnlyDictionary<string, string>? Metadata { get; init; }

    /// <summary>
    /// The features a client must know to install this release (<see cref="ReleaseFeatures"/>); null when it needs none.
    /// </summary>
    public IReadOnlyList<string>? Requires { get; init; }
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

/// <summary>
/// Reference to <c>chunks.bin.zst</c>, pinned by its size and SHA-256 as stored. <paramref name="RawSize"/> is its size
/// decompressed, so a reader can bound it first.
/// </summary>
public sealed record ChunkTableRef(string Path, long Size, string Sha256, int ChunkCount, long RawSize);

/// <summary>
/// A bundle file: concatenated independent zstd frames. <paramref name="Version"/> names the earlier release of the same
/// channel that holds it (<c>versions/{Version}/{Path}</c>); null means this release.
/// </summary>
/// <remarks>Readers support both; the 1.0 builder only writes bundles of its own release.</remarks>
public sealed record BundleRef(string Path, long Size, string? Version = null);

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
    /// <summary>A program: Unix clients set its executable bits. The builder detects it from the file's content.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Executable { get; init; }
}
