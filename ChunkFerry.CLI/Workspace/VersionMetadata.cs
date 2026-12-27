using ChunkFerry.Common.Manifest;

namespace ChunkFerry.CLI.Workspace;

public enum VersionStatus
{
    Building,

    Staged,

    Publishing,

    Live,

    Superseded,

    /// <summary>Removed from CDN, metadata retained locally</summary>
    Archived,

    Failed
}

/// <summary>A version's version.json.</summary>
public sealed class VersionMetadata
{
    /// <summary>Schema version (<see cref="WorkspaceManager.SchemaVersion"/>); loading refuses any other.</summary>
    public int SchemaVersion { get; set; } = 1;

    public required string Version { get; set; }

    public required string Channel { get; set; }

    public required BuildInfo Build { get; set; }

    public required InputInfo Input { get; set; }

    public required OutputInfo Output { get; set; }

    public required ChunkingInfo Chunking { get; set; }

    public VersionStatus Status { get; set; } = VersionStatus.Staged;

    public PublishInfo? Publish { get; set; }

    public ComparisonInfo? Comparison { get; set; }

    public string? Notes { get; set; }

    public List<string>? Tags { get; set; }

    /// <summary>Null for a build without a base version.</summary>
    public BasedOnInfo? BasedOn { get; set; }

    /// <summary>Null when the version was built in this channel.</summary>
    public PromotedFromInfo? PromotedFrom { get; set; }

    /// <summary>The earlier version of the channel whose content this is; publish copies its bundles on the remote.</summary>
    public string? RepublishedFrom { get; set; }

    /// <summary>Keyed by relative file path.</summary>
    public Dictionary<string, FileOverride>? FileOverrides { get; set; }
}

public sealed class BuildInfo
{
    public DateTime BuiltAt { get; set; }

    public string? BuiltBy { get; set; }

    public string? BuildNumber { get; set; }

    public double Duration { get; set; }

    public string? ChunkFerryVersion { get; set; }
}

public sealed class InputInfo
{
    public required string Path { get; set; }

    public string? Hash { get; set; }

    public int FileCount { get; set; }

    public long TotalSize { get; set; }
}

public sealed class OutputInfo
{
    public string? ManifestHash { get; set; }

    public int BundleCount { get; set; }

    /// <summary>Stored (compressed) size of all bundles in bytes</summary>
    public long BundleTotalSize { get; set; }

    /// <summary>Sum of all file chunk lengths, counting duplicates (equals the total input size)</summary>
    public long RawBytes { get; set; }

    /// <summary>Raw size of each distinct chunk counted once (after cross-file dedup)</summary>
    public long UniqueRawBytes { get; set; }
}

public sealed class ChunkingInfo
{
    public required string Algorithm { get; set; }

    public int MinChunkSize { get; set; }

    public int AvgChunkSize { get; set; }

    public int MaxChunkSize { get; set; }

    public long TotalChunks { get; set; }
}

public sealed class PublishInfo
{
    public string? Profile { get; set; }

    public DateTime? PublishedAt { get; set; }

    public string? ManifestUrl { get; set; }

    /// <summary>Remote key prefix for this version, e.g. "prod/versions/1.0.0".</summary>
    public string? RemotePath { get; set; }

    /// <summary>Uploaded files, for resume and verification.</summary>
    public List<UploadedFile>? Files { get; set; }

    public long TotalBytes { get; set; }

    public long UploadedBytes { get; set; }

    public DateTime? LastUploadAt { get; set; }
}

public sealed class UploadedFile
{
    public required string LocalPath { get; set; }

    public required string RemoteKey { get; set; }

    public required string ETag { get; set; }

    public long Size { get; set; }
}

public sealed class ComparisonInfo
{
    public string? PreviousVersion { get; set; }

    public int NewFiles { get; set; }

    public int ModifiedFiles { get; set; }

    public int DeletedFiles { get; set; }

    public int UnchangedFiles { get; set; }

    /// <summary>Estimated bytes a client would need to download for delta update</summary>
    public long EstimatedDeltaDownload { get; set; }
}

public sealed class BasedOnInfo
{
    public required string Channel { get; set; }

    public required string Version { get; set; }

    public DateTime? BaseBuiltAt { get; set; }

    public bool IsCrossChannel { get; set; }
}

public sealed class PromotedFromInfo
{
    public required string SourceChannel { get; set; }

    /// <summary>May differ from the current version string when the promote renamed it.</summary>
    public required string SourceVersion { get; set; }

    public DateTime PromotedAt { get; set; }

    public string? PromotedBy { get; set; }
}

public sealed class FileOverride
{
    public required UpdateStrategy Strategy { get; set; }

    public DateTime SetAt { get; set; }

    public string? Reason { get; set; }
}
