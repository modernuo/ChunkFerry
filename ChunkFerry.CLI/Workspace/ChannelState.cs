namespace ChunkFerry.CLI.Workspace;

/// <summary>channels/{channel}/channel.json.</summary>
public sealed class ChannelState
{
    /// <summary>Schema version (<see cref="WorkspaceManager.SchemaVersion"/>); loading refuses any other.</summary>
    public int SchemaVersion { get; set; } = 1;

    public required string ChannelId { get; set; }

    public required string DisplayName { get; set; }

    public CurrentVersionInfo? Current { get; set; }

    /// <summary>The sequence of the last channel.json written; the next write uses a higher one.</summary>
    public long ChannelJsonSequence { get; set; }

    public List<VersionHistoryEntry> History { get; set; } = new();

    /// <summary>Whether <paramref name="version"/> was live on the channel at some time (or still is).</summary>
    public bool WasPublished(string version) => History.Any(h => h.Version == version && h.PublishedAt is not null);
}

public sealed class CurrentVersionInfo
{
    public required string Version { get; set; }

    public DateTime PublishedAt { get; set; }

    public string? ManifestUrl { get; set; }
}

public sealed class VersionHistoryEntry
{
    public required string Version { get; set; }

    public VersionStatus Status { get; set; }

    public DateTime BuiltAt { get; set; }

    /// <summary>Null until published.</summary>
    public DateTime? PublishedAt { get; set; }

    public int FileCount { get; set; }

    public long TotalSize { get; set; }
}
