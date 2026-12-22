using PatchSync.CLI.Formats;
using PatchSync.Common.Manifest;
using PatchSync.Common.Release;
using PatchSync.SDK.Release;

namespace PatchSync.CLI.Workspace;

/// <summary>
/// Main workspace configuration stored in patchsync.workspace.json
/// </summary>
public sealed class WorkspaceConfig
{
    /// <summary>JSON schema version for forward compatibility</summary>
    public int SchemaVersion { get; set; } = 1;

    /// <summary>Project identification and metadata</summary>
    public required ProjectInfo Project { get; set; }

    /// <summary>Default settings for builds</summary>
    public BuildDefaults? Defaults { get; set; }

    /// <summary>Channel configurations keyed by channel ID (e.g., "prod", "beta", "dev")</summary>
    public Dictionary<string, ChannelConfig> Channels { get; set; } = new();

    /// <summary>Publish profiles keyed by profile name</summary>
    public Dictionary<string, PublishProfile> PublishProfiles { get; set; } = new();

    /// <summary>Release signing (paths only). Null: sign only when PATCHSYNC_SIGNING_KEY is set, else unsigned.</summary>
    public SigningConfig? Signing { get; set; }
}

/// <summary>
/// Where the release signing keys live. Holds paths only: there is deliberately no property that can hold key
/// material. Relative paths are resolved against the workspace root.
/// </summary>
public sealed class SigningConfig
{
    /// <summary>Private key file. Null: the key comes from the PATCHSYNC_SIGNING_KEY environment variable.</summary>
    public string? KeyPath { get; set; }

    /// <summary>More private key files whose signatures are added beside the first (key rotation).</summary>
    public List<string> AdditionalKeyPaths { get; set; } = [];

    /// <summary>
    /// Public key PEM files clients trust. When set, publish refuses a signature none of these keys verifies. Empty: the
    /// signing keys' own public halves are used.
    /// </summary>
    public List<string> TrustedKeyPaths { get; set; } = [];
}

/// <summary>
/// Project identification and metadata
/// </summary>
public sealed class ProjectInfo
{
    /// <summary>Human-readable project name</summary>
    public required string Name { get; set; }

    /// <summary>Machine-readable project identifier (lowercase, no spaces)</summary>
    public required string Id { get; set; }

    /// <summary>Optional project description</summary>
    public string? Description { get; set; }
}

/// <summary>
/// Default settings applied to all builds unless overridden
/// </summary>
public sealed class BuildDefaults
{
    /// <summary>Default input directory for game files</summary>
    public string? InputPath { get; set; }

    /// <summary>Chunking algorithm settings</summary>
    public ChunkingDefaults? Chunking { get; set; }

    /// <summary>Compression settings for fallback files</summary>
    public CompressionDefaults? Compression { get; set; }

    /// <summary>The managed set (D7) written into every release. Null: exact (exactly the built files).</summary>
    public ManagedConfig? Managed { get; set; }
}

/// <summary>
/// The workspace's managed set (D7): a preset, rules and excludes. The rules are, in order: the preset's, then
/// <see cref="Rules"/>, then one exclude rule per <see cref="Exclude"/> pattern; the last matching rule decides, so the
/// excludes win. Patterns are <see cref="GlobPattern"/>s.
/// </summary>
public sealed class ManagedConfig
{
    /// <summary><c>exact</c> or <c>rules</c>. Null: <c>rules</c> when there is any rule, else <c>exact</c>.</summary>
    public string? Mode { get; set; }

    /// <summary>A named rule set from <see cref="ManagedPresets"/> (<c>uo-pack</c>, <c>vanilla-uo</c>).</summary>
    public string? Preset { get; set; }

    /// <summary>Rules after the preset's.</summary>
    public List<ManagedRuleConfig>? Rules { get; set; }

    /// <summary>Patterns never managed (exclude rules after every other rule), e.g. <c>Mods/**</c>.</summary>
    public List<string>? Exclude { get; set; }

    /// <summary>The managed set this config describes, validated as a manifest's would be.</summary>
    /// <exception cref="WorkspaceException">Unknown preset or mode, or an invalid rule (the message names it).</exception>
    public ManagedSet ToManagedSet()
    {
        var rules = new List<ManagedRule>();
        if (Preset is not null)
        {
            if (!ManagedPresets.TryGet(Preset, out var preset))
                throw new WorkspaceException(
                    $"Unknown managed preset '{Preset}' (valid: {string.Join(", ", ManagedPresets.Names)}).");
            rules.AddRange(preset.Rules);
        }

        foreach (var (rule, i) in (Rules ?? []).Select((r, i) => (r, i)))
        {
            if (rule is null) throw new WorkspaceException($"Invalid managed config: rule {i} is empty.");
            ManagedRuleKind kind = rule.Kind?.ToLowerInvariant() switch
            {
                "include" => ManagedRuleKind.Include,
                "exclude" => ManagedRuleKind.Exclude,
                _ => throw new WorkspaceException(
                    $"Invalid managed config: rule {i} has kind '{rule.Kind}' (expected include or exclude)."),
            };
            if (rule.Pattern is null) throw new WorkspaceException($"Invalid managed config: rule {i} has no pattern.");
            rules.Add(new ManagedRule(kind, rule.Pattern, rule.Strategy));
        }
        foreach (var (pattern, i) in (Exclude ?? []).Select((p, i) => (p, i)))
        {
            if (pattern is null) throw new WorkspaceException($"Invalid managed config: exclude {i} is null.");
            rules.Add(new ManagedRule(ManagedRuleKind.Exclude, pattern));
        }

        var mode = Mode?.ToLowerInvariant() switch
        {
            null => rules.Count > 0 ? ManagedMode.Rules : ManagedMode.Exact,
            "exact" => ManagedMode.Exact,
            "rules" => ManagedMode.Rules,
            _ => throw new WorkspaceException($"Invalid managed config: mode '{Mode}' (expected exact or rules)."),
        };

        var set = mode == ManagedMode.Exact && rules.Count == 0 ? ManagedSet.Exact : new ManagedSet { Mode = mode, Rules = rules };
        try
        {
            ManagedScope.Create(set, []); // the manifest validator's rules: patterns, strategies, counts
        }
        catch (InvalidReleaseException ex)
        {
            throw new WorkspaceException($"Invalid managed config: {ex.Message}");
        }
        return set;
    }
}

/// <summary>One managed-set rule of the workspace config.</summary>
public sealed class ManagedRuleConfig
{
    /// <summary><c>include</c> or <c>exclude</c>.</summary>
    public string Kind { get; set; } = null!;

    /// <summary>A <see cref="GlobPattern"/>.</summary>
    public string Pattern { get; set; } = null!;

    /// <summary>Strategy for the files an include rule decides (never on an exclude rule, never Delete).</summary>
    public UpdateStrategy? Strategy { get; set; }
}

/// <summary>
/// Default chunking algorithm settings
/// </summary>
public sealed class ChunkingDefaults
{
    /// <summary>Algorithm identifier (e.g., "fastcdc-v1")</summary>
    public string Algorithm { get; set; } = "fastcdc-v1";

    /// <summary>Minimum chunk size in bytes</summary>
    public int MinChunkSize { get; set; } = 16384;

    /// <summary>Average/target chunk size in bytes</summary>
    public int AvgChunkSize { get; set; } = 65536;

    /// <summary>Maximum chunk size in bytes</summary>
    public int MaxChunkSize { get; set; } = 262144;

    /// <summary>Minimum file size to use delta updates (smaller files use full download)</summary>
    public int MinDeltaSize { get; set; } = 65536;
}

/// <summary>
/// Default compression settings for fallback files
/// </summary>
public sealed class CompressionDefaults
{
    /// <summary>Whether to generate compressed fallback files</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Compression algorithm (e.g., "zstd", "gzip")</summary>
    public string Algorithm { get; set; } = "zstd";

    /// <summary>Compression level (algorithm-specific)</summary>
    public int Level { get; set; } = 9;
}

/// <summary>
/// Configuration for a release channel (e.g., prod, beta, dev)
/// </summary>
public sealed class ChannelConfig
{
    /// <summary>Human-readable channel name</summary>
    public required string DisplayName { get; set; }

    /// <summary>Optional channel description</summary>
    public string? Description { get; set; }

    /// <summary>Whether this is the default channel for commands</summary>
    public bool IsDefault { get; set; }

    /// <summary>Regex pattern that version strings must match for this channel</summary>
    public string? VersionPattern { get; set; }

    /// <summary>Number of versions to retain (older versions are eligible for cleanup)</summary>
    public int RetainVersions { get; set; } = 10;

    /// <summary>Publish settings for this channel</summary>
    public ChannelPublishConfig? Publish { get; set; }
}

/// <summary>
/// Channel-specific publish configuration
/// </summary>
public sealed class ChannelPublishConfig
{
    /// <summary>Name of the publish profile to use</summary>
    public required string Profile { get; set; }

    /// <summary>Optional path prefix for this channel's files on CDN</summary>
    public string? Prefix { get; set; }
}

/// <summary>
/// Configuration for uploading to a storage provider
/// </summary>
public sealed class PublishProfile
{
    /// <summary>Storage type (e.g., "s3")</summary>
    public string Type { get; set; } = "s3";

    /// <summary>S3-compatible endpoint URL</summary>
    public required string Endpoint { get; set; }

    /// <summary>S3 bucket name</summary>
    public required string Bucket { get; set; }

    /// <summary>AWS region</summary>
    public string? Region { get; set; }

    /// <summary>Base path prefix within the bucket</summary>
    public string? Prefix { get; set; }

    /// <summary>Public URL for accessing uploaded files</summary>
    public string? PublicUrl { get; set; }

    /// <summary>
    /// Advisory only (P7 R-4): "environment", "stored" or "prompt". Credentials always resolve environment first, then the
    /// stored file. Read so existing workspaces load; new workspaces do not write it (null).
    /// </summary>
    public string? CredentialSource { get; set; }

    /// <summary>Use path-style URLs for S3 requests</summary>
    public bool PathStyle { get; set; } = true;

    /// <summary>CDN configuration for cache management</summary>
    public CdnConfig? Cdn { get; set; }
}

/// <summary>
/// CDN configuration for cache purging
/// </summary>
public sealed class CdnConfig
{
    /// <summary>CDN provider: "cloudflare", "fastly", etc.</summary>
    public string? Provider { get; set; }

    /// <summary>Cloudflare Zone ID</summary>
    public string? ZoneId { get; set; }

    /// <summary>Whether to automatically purge channel.json on publish</summary>
    public bool AutoPurge { get; set; } = true;
}
