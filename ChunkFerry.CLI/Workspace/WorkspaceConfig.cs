using ChunkFerry.CLI.Formats;
using ChunkFerry.Common.Manifest;
using ChunkFerry.Common.Release;
using ChunkFerry.SDK.Release;

namespace ChunkFerry.CLI.Workspace;

/// <summary>chunkferry.workspace.json.</summary>
public sealed class WorkspaceConfig
{
    /// <summary>Schema version (<see cref="WorkspaceManager.SchemaVersion"/>); loading refuses any other.</summary>
    public int SchemaVersion { get; set; } = 1;

    public required ProjectInfo Project { get; set; }

    public BuildDefaults? Defaults { get; set; }

    /// <summary>Keyed by channel ID, e.g. "prod", "beta".</summary>
    public Dictionary<string, ChannelConfig> Channels { get; set; } = new();

    public Dictionary<string, PublishProfile> PublishProfiles { get; set; } = new();

    /// <summary>Release signing (paths only). Null: sign only when CHUNKFERRY_SIGNING_KEY is set, else unsigned.</summary>
    public SigningConfig? Signing { get; set; }
}

/// <summary>
/// Where the signing keys live. Paths only: no property can hold key material. Relative paths resolve against the
/// workspace root.
/// </summary>
public sealed class SigningConfig
{
    /// <summary>Private key file. Null: the key comes from the CHUNKFERRY_SIGNING_KEY environment variable.</summary>
    public string? KeyPath { get; set; }

    /// <summary>More private key files whose signatures are added beside the first (key rotation).</summary>
    public List<string> AdditionalKeyPaths { get; set; } = [];

    /// <summary>
    /// Public key PEM files clients trust. When set, publish refuses a signature none of these keys verifies. Empty: the
    /// signing keys' own public halves are used.
    /// </summary>
    public List<string> TrustedKeyPaths { get; set; } = [];
}

public sealed class ProjectInfo
{
    public required string Name { get; set; }

    /// <summary>Lowercase, no spaces.</summary>
    public required string Id { get; set; }

    public string? Description { get; set; }
}

public sealed class BuildDefaults
{
    public string? InputPath { get; set; }

    public ChunkingDefaults? Chunking { get; set; }

    /// <summary>The managed set written into every release. Null: exact (exactly the built files).</summary>
    public ManagedConfig? Managed { get; set; }

    /// <summary>Files made of records of one size, so a changed or moved record costs only itself. The first match wins.</summary>
    public List<BoundaryRuleConfig>? Boundaries { get; set; }

    /// <summary>
    /// How many earlier published versions get an update pack at each publish. Null:
    /// <see cref="DefaultUpdatePacks"/>; 0: none.
    /// </summary>
    public int? UpdatePacks { get; set; }

    public const int DefaultUpdatePacks = 3;

    /// <summary>Whether <c>build</c> warns about files packed in a way that makes updates large. Null: true.</summary>
    public bool? PackagingWarnings { get; set; }
}

/// <summary>The files matching <see cref="Pattern"/> are a header followed by records of one size.</summary>
public sealed class BoundaryRuleConfig
{
    /// <summary>A <see cref="GlobPattern"/>.</summary>
    public string? Pattern { get; set; }

    /// <summary>Bytes per record.</summary>
    public int RecordSize { get; set; }

    /// <summary>Bytes before the first record.</summary>
    public long HeaderSize { get; set; }
}

/// <summary>
/// The workspace's managed set: a preset, rules and excludes. The rules are, in order: the preset's, then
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

public sealed class ManagedRuleConfig
{
    /// <summary><c>include</c> or <c>exclude</c>.</summary>
    public string Kind { get; set; } = null!;

    /// <summary>A <see cref="GlobPattern"/>.</summary>
    public string Pattern { get; set; } = null!;

    /// <summary>Strategy for the files an include rule decides (never on an exclude rule, never Delete).</summary>
    public UpdateStrategy? Strategy { get; set; }
}

public sealed class ChunkingDefaults
{
    public string Algorithm { get; set; } = "fastcdc-v1";

    public int MinChunkSize { get; set; } = 16384;

    public int AvgChunkSize { get; set; } = 65536;

    public int MaxChunkSize { get; set; } = 262144;

    /// <summary>Smaller files are downloaded whole.</summary>
    public int MinDeltaSize { get; set; } = 65536;
}

public sealed class ChannelConfig
{
    public required string DisplayName { get; set; }

    public string? Description { get; set; }

    public bool IsDefault { get; set; }

    public string? VersionPattern { get; set; }

    /// <summary>Older versions are eligible for cleanup.</summary>
    public int RetainVersions { get; set; } = 10;

    public ChannelPublishConfig? Publish { get; set; }
}

public sealed class ChannelPublishConfig
{
    public required string Profile { get; set; }

    public string? Prefix { get; set; }
}

public sealed class PublishProfile
{
    /// <summary>e.g. "s3".</summary>
    public string Type { get; set; } = "s3";

    public required string Endpoint { get; set; }

    public required string Bucket { get; set; }

    public string? Region { get; set; }

    public string? Prefix { get; set; }

    public string? PublicUrl { get; set; }

    public bool PathStyle { get; set; } = true;

    public CdnConfig? Cdn { get; set; }
}

public sealed class CdnConfig
{
    /// <summary>e.g. "cloudflare".</summary>
    public string? Provider { get; set; }

    public string? ZoneId { get; set; }

    /// <summary>Purges channel.json on publish.</summary>
    public bool AutoPurge { get; set; } = true;
}
