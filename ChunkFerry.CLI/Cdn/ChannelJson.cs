using System.Text.Json.Serialization;

namespace ChunkFerry.CLI.Cdn;

/// <summary>The channel pointer at the channel root. Served no-cache: every publish and rollback rewrites it.</summary>
public sealed class ChannelJson
{
    [JsonPropertyName("schemaVersion")]
    public int SchemaVersion { get; set; } = 1;

    /// <summary>e.g. "prod", "beta"; clients with an expected channel refuse any other.</summary>
    [JsonPropertyName("channelId")]
    public required string ChannelId { get; set; }

    /// <summary>Strictly increasing on every write of this channel's channel.json; clients refuse a lower one (replay).</summary>
    [JsonPropertyName("sequence")]
    public required long Sequence { get; set; }

    [JsonPropertyName("current")]
    public required ChannelVersionInfo Current { get; set; }

    /// <summary>Most recent first.</summary>
    [JsonPropertyName("available")]
    public List<ChannelVersionInfo> Available { get; set; } = [];

    [JsonPropertyName("updatedAt")]
    public DateTime UpdatedAt { get; set; }
}

public sealed class ChannelVersionInfo
{
    [JsonPropertyName("version")]
    public required string Version { get; set; }

    /// <summary>Relative to the channel root.</summary>
    [JsonPropertyName("manifestUrl")]
    public required string ManifestUrl { get; set; }

    /// <summary>Lowercase hex SHA-256 of the exact manifest.json.zst bytes; clients refuse any other manifest.</summary>
    [JsonPropertyName("manifestSha256")]
    public required string ManifestSha256 { get; set; }

    [JsonPropertyName("publishedAt")]
    public DateTime? PublishedAt { get; set; }

    [JsonPropertyName("size")]
    public long Size { get; set; }

    [JsonPropertyName("fileCount")]
    public int FileCount { get; set; }
}
