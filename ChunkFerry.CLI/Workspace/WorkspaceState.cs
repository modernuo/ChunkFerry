namespace ChunkFerry.CLI.Workspace;

/// <summary>.chunkferry/state.json.</summary>
public sealed class WorkspaceState
{
    /// <summary>Schema version (<see cref="WorkspaceManager.SchemaVersion"/>); loading refuses any other.</summary>
    public int SchemaVersion { get; set; } = 1;

    public DateTime LastUpdated { get; set; }

    public List<ActiveBuildInfo> ActiveBuilds { get; set; } = new();

    public List<PendingPublishInfo> PendingPublish { get; set; } = new();

    public List<RecentOperationInfo> RecentOperations { get; set; } = new();
}

public sealed class ActiveBuildInfo
{
    public required string Channel { get; set; }

    public required string Version { get; set; }

    public DateTime StartedAt { get; set; }

    public string? MachineName { get; set; }

    public int ProcessId { get; set; }
}

public sealed class PendingPublishInfo
{
    public required string Channel { get; set; }

    public required string Version { get; set; }

    public DateTime StagedAt { get; set; }
}

public sealed class RecentOperationInfo
{
    /// <summary>build, publish, promote, republish or clean.</summary>
    public required string Type { get; set; }

    public required string Channel { get; set; }

    public required string Version { get; set; }

    public DateTime Timestamp { get; set; }

    /// <summary>success, failed or cancelled.</summary>
    public required string Status { get; set; }

    public string? ErrorMessage { get; set; }
}
