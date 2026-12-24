using ChunkFerry.Common.Release;

namespace ChunkFerry.CLI.Services;

/// <summary><c>build</c>, <c>publish</c>, <c>promote</c> and <c>rollback</c>.</summary>
public interface IReleaseService
{
    Task<ServiceResult<BuildResult>> BuildAsync(BuildRequest r, IProgress<OwnerEvent>? p, CancellationToken ct);

    Task<ServiceResult<PublishResult>> PublishAsync(PublishRequest r, IProgress<OwnerEvent>? p, CancellationToken ct);

    Task<ServiceResult<PromoteResult>> PromoteAsync(PromoteRequest r, CancellationToken ct);

    Task<ServiceResult<RollbackResult>> RollbackAsync(RollbackRequest r, CancellationToken ct);
}

/// <summary>
/// Builds <paramref name="Version"/> of <paramref name="Channel"/> from <paramref name="SourceFolder"/> (chunk, then bundle)
/// into the workspace found at <paramref name="WorkspacePath"/> or a parent folder.
/// </summary>
/// <param name="SourceFolder">The game files. Null or empty: the workspace's <c>defaults.inputPath</c>.</param>
/// <param name="SigningKeyPath">
/// Signs with this private key file instead of <c>signing.keyPath</c> (the workspace's trusted keys still apply). Null: the
/// workspace signing config, else <c>CHUNKFERRY_SIGNING_KEY</c>, else the build is unsigned (warning
/// <c>signing.unsigned</c>).
/// </param>
/// <param name="Base">Base version for the comparison report: <c>version</c> or <c>channel:version</c>.</param>
/// <param name="Force">Rebuild a version that already exists.</param>
/// <param name="DryRun">Validate the request and report what would be built; nothing is written.</param>
/// <param name="Algorithm">Chunking algorithm overriding the workspace config.</param>
/// <param name="MinChunk">Chunk sizes overriding the workspace config (0: the config's).</param>
/// <param name="Managed">The release's managed set. Null: the workspace's <c>defaults.managed</c>, else exact.</param>
/// <param name="CompressionLevel">zstd level; null: the builder default (tests use a fast level).</param>
public sealed record BuildRequest(
    string WorkspacePath,
    string? SourceFolder,
    string Version,
    string Channel,
    string? SigningKeyPath = null,
    string? Base = null,
    string? Notes = null,
    string? Tags = null,
    bool Force = false,
    bool DryRun = false,
    string? Algorithm = null,
    int MinChunk = 0,
    int AvgChunk = 0,
    int MaxChunk = 0,
    ManagedSet? Managed = null,
    int? CompressionLevel = null);

/// <param name="Signed">manifest.json.zst was signed; <paramref name="KeyId"/> is the first signer, <paramref name="KeyIds"/> all of them.</param>
/// <param name="PreviousRelease"><c>channel/version</c> the delete entries were computed against; null when there was none.</param>
/// <param name="Comparison">Against <see cref="BuildRequest.Base"/>, when one was given.</param>
/// <param name="DryRun">Nothing was built: the sizes are zero.</param>
public sealed record BuildResult(
    string Version,
    int Files,
    long RawBytes,
    long UniqueRawBytes,
    long StoredBytes,
    int Bundles,
    bool Signed,
    string? KeyId,
    string Channel,
    string VersionPath,
    string InputPath,
    string Algorithm,
    int UniqueChunks,
    int DeleteEntries,
    ManagedMode ManagedMode,
    int ManagedRules,
    string? PreviousRelease,
    BuildComparison? Comparison,
    double DurationSeconds,
    IReadOnlyList<string> KeyIds,
    bool DryRun = false);

/// <summary>How the built input differs from the base version.</summary>
public sealed record BuildComparison(string BaseChannel, string BaseVersion, int New, int Modified, int Deleted, int Unchanged);

/// <summary>
/// Where <c>publish</c> uploads: <paramref name="Profile"/> names a workspace publish profile (S3), <paramref name="Directory"/>
/// a local folder (<c>dir:&lt;path&gt;</c>, for tests, quickstart and offline mirrors). Both null: the channel's profile.
/// </summary>
public sealed record PublishTarget(string? Profile = null, string? Directory = null)
{
    public const string DirectoryScheme = "dir:";

    /// <summary>The channel's configured publish profile.</summary>
    public static PublishTarget ChannelProfile { get; } = new();

    /// <summary><c>dir:&lt;path&gt;</c> is a folder; anything else names a profile; null or empty is the channel's profile.</summary>
    public static PublishTarget Parse(string? spec)
    {
        if (string.IsNullOrWhiteSpace(spec)) return ChannelProfile;
        return spec.StartsWith(DirectoryScheme, StringComparison.OrdinalIgnoreCase)
            ? new PublishTarget(Directory: spec[DirectoryScheme.Length..])
            : new PublishTarget(Profile: spec);
    }
}

/// <summary>
/// Uploads <paramref name="Version"/> of <paramref name="Channel"/>, then (unless <paramref name="SkipChannelJson"/>) makes it
/// current by writing <c>channel.json</c> last.
/// </summary>
/// <param name="Channel">Null or empty: the workspace's default channel.</param>
/// <param name="Version">Null or empty: the channel's newest version (by build time) that is Staged, Failed or Publishing and newer than the live version.</param>
/// <param name="Force">Re-upload everything, even over a different build already published under this version.</param>
/// <param name="SigningKeyPath">As <see cref="BuildRequest.SigningKeyPath"/>.</param>
/// <param name="SkipChannelJson">Upload the version but leave <c>channel.json</c> alone (stage now, flip later).</param>
public sealed record PublishRequest(
    string WorkspacePath,
    string? Channel,
    string? Version,
    PublishTarget Target,
    bool Force = false,
    string? SigningKeyPath = null,
    bool SkipChannelJson = false);

/// <param name="UploadedObjects">Objects written (manifest.json.zst and every <c>.sig</c> are always written).</param>
/// <param name="SkippedObjects">Objects already on the target with the same size (same build, resumed).</param>
/// <param name="ChannelJsonUrl">Public URL (or, for a folder target, path) of channel.json.</param>
/// <param name="ChannelJsonUpdated">False with <see cref="PublishRequest.SkipChannelJson"/>.</param>
/// <param name="UpdatePacks">Size in bytes of each update pack, from the most recently published earlier version back.</param>
public sealed record PublishResult(
    int UploadedObjects,
    int SkippedObjects,
    long UploadedBytes,
    string ChannelJsonUrl,
    string Channel,
    string Version,
    string RemotePath,
    string? ManifestUrl,
    bool ChannelJsonUpdated,
    bool Signed,
    IReadOnlyList<string> KeyIds,
    IReadOnlyList<long> UpdatePacks);

/// <summary>
/// Copies a built <paramref name="Version"/> of <paramref name="FromChannel"/> into <paramref name="ToChannel"/> as a staged
/// version (local only; <c>publish</c> uploads and signs it).
/// </summary>
/// <param name="As">The target version name. Null: the same name. A rename rewrites manifest.json.zst and drops its stale <c>.sig</c>.</param>
/// <param name="Force">Replace a target version that already exists.</param>
public sealed record PromoteRequest(
    string WorkspacePath,
    string Version,
    string FromChannel,
    string ToChannel,
    string? As = null,
    bool Force = false);

public sealed record PromoteResult(string NewVersion, string Channel, string SourceChannel, string SourceVersion, bool Replaced);

/// <summary>
/// Points <paramref name="Channel"/> back at a version that was already published to it: <c>channel.json</c> (and its
/// <c>.sig</c>) is rebuilt, re-signed and uploaded; no other object is uploaded and nothing remote is deleted.
/// </summary>
/// <param name="Channel">Null or empty: the workspace's default channel.</param>
/// <param name="ToVersion">
/// Null or empty: the previous published version (the newest one in the channel's history below the live one that has not
/// itself been rolled back from).
/// </param>
/// <param name="Target">As <see cref="PublishRequest.Target"/>.</param>
/// <param name="SigningKeyPath">As <see cref="BuildRequest.SigningKeyPath"/>.</param>
/// <param name="DryRun">
/// Run every check (target resolution, remote presence and signature, lock, credentials) and return the rollback that would
/// happen; nothing is uploaded or recorded. Used to confirm before rolling back.
/// </param>
public sealed record RollbackRequest(
    string WorkspacePath,
    string Channel,
    string? ToVersion,
    PublishTarget Target,
    string? SigningKeyPath = null,
    bool DryRun = false);

/// <param name="From">The version that was live before the rollback (now RolledBack).</param>
/// <param name="To">The version channel.json now points at (now Live).</param>
public sealed record RollbackResult(string Channel, string From, string To);
