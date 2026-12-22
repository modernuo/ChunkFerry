using PatchSync.CLI.Workspace;
using PatchSync.Common.Manifest;
using PatchSync.Common.Release;

namespace PatchSync.CLI.Services;

/// <summary><c>init</c> and <c>status</c> (which absorbs the removed <c>info</c>, <c>versions</c> and <c>files</c>).</summary>
public interface IWorkspaceService
{
    Task<ServiceResult<InitResult>> InitAsync(InitRequest r, IProgress<OwnerEvent>? p, CancellationToken ct);

    Task<ServiceResult<StatusResult>> StatusAsync(StatusRequest r, CancellationToken ct);

    /// <summary><c>files set-strategy</c>: overrides the update strategy of matching files in one built version.</summary>
    Task<ServiceResult<FileStrategyResult>> SetFileStrategyAsync(FileStrategyRequest r, CancellationToken ct);

    /// <summary><c>files add</c> / <c>files remove</c>: edits the workspace's managed rules (<c>defaults.managed</c>).</summary>
    Task<ServiceResult<ManagedRulesResult>> EditManagedRulesAsync(ManagedRuleEditRequest r, CancellationToken ct);

    /// <summary><c>versions cleanup</c>: deletes old local version folders; never touches remote objects.</summary>
    Task<ServiceResult<VersionsCleanupResult>> CleanupVersionsAsync(VersionsCleanupRequest r, CancellationToken ct);
}

/// <summary>
/// Sets <paramref name="Strategy"/> on every file of a built version matching <paramref name="Pattern"/> (a
/// <see cref="PatchSync.Common.Release.GlobPattern"/>). The manifest is rewritten and its stale <c>.sig</c> dropped;
/// <c>publish</c> signs and uploads it. Rebuilding the version resets the overrides.
/// </summary>
/// <param name="Channel">Null or empty: the workspace's default channel.</param>
/// <param name="Version">Null or empty: the channel's most recently built version.</param>
public sealed record FileStrategyRequest(
    string WorkspacePath,
    string Pattern,
    UpdateStrategy Strategy,
    string? Channel = null,
    string? Version = null,
    string? Reason = null);

public sealed record FileStrategyChange(string Path, UpdateStrategy Previous, UpdateStrategy Strategy);

public sealed record FileStrategyResult(string Channel, string Version, string Pattern, IReadOnlyList<FileStrategyChange> Changed);

/// <summary>
/// <paramref name="Include"/>: adds an include rule for <paramref name="Pattern"/> (with an optional
/// <paramref name="Strategy"/>) and drops the same pattern from <c>exclude</c>. Otherwise: removes include rules with
/// exactly this pattern and adds it to <c>exclude</c>. Applies from the next build. Exact mode (a release is exactly
/// the source folder) has no rules: the first edit switches it to rules mode seeded with an include rule for <c>**</c>,
/// so every file that shipped before still ships (warning <c>files.rulesMode</c>). The result must pass the same
/// validation as the loaded config (for example rules mode needs an include rule).
/// </summary>
public sealed record ManagedRuleEditRequest(string WorkspacePath, string Pattern, bool Include, UpdateStrategy? Strategy = null);

/// <param name="Changed">The config was written (false: it already said this).</param>
/// <param name="Mode">The managed mode the next build uses.</param>
/// <param name="Rules">The workspace's own include/exclude rules (the preset's are not listed).</param>
public sealed record ManagedRulesResult(
    string Pattern,
    bool Include,
    bool Changed,
    ManagedMode Mode,
    string? Preset,
    IReadOnlyList<ManagedRuleEntry> Rules,
    IReadOnlyList<string> Exclude);

public sealed record ManagedRuleEntry(string Kind, string Pattern, UpdateStrategy? Strategy);

/// <summary>
/// Keeps the <paramref name="Keep"/> most recent local versions of a channel (by publish, else build time) and deletes
/// the other version folders, except Building, Staged, Publishing and Live versions and locked folders. The channel
/// history keeps the deleted versions (rollback still works while they are on the remote). Remote objects are never
/// deleted.
/// </summary>
/// <param name="Channel">Null or empty: the workspace's default channel.</param>
/// <param name="DryRun">Report what would be deleted; delete nothing.</param>
public sealed record VersionsCleanupRequest(string WorkspacePath, string? Channel = null, int Keep = VersionsCleanupRequest.DefaultKeep,
    bool DryRun = false)
{
    public const int DefaultKeep = 10;
}

public sealed record CleanedVersion(string Version, VersionStatus? Status, long Bytes);

/// <param name="Deleted">Deleted (or, with DryRun, to be deleted) versions, oldest first.</param>
/// <param name="Protected">Versions beyond <c>Keep</c> left alone: live (current or history), in progress, staged, locked, or of unknown status.</param>
public sealed record VersionsCleanupResult(
    string Channel,
    int Keep,
    bool DryRun,
    IReadOnlyList<CleanedVersion> Deleted,
    IReadOnlyList<CleanedVersion> Protected,
    long BytesFreed);

/// <summary>
/// Creates a workspace in <paramref name="Folder"/>, or updates one that is already there without overwriting it.
/// </summary>
/// <param name="Channel">The default channel. Null: the first of <paramref name="Channels"/>. Added when not listed.</param>
/// <param name="Storage">
/// Writes every channel's publish profile. On an existing workspace a profile that is already configured differently is
/// only replaced with <paramref name="Reconfigure"/>. Never carries secrets: credentials go through the credential store.
/// </param>
/// <param name="Channels">Channels a new workspace gets. Null or empty: <c>prod</c>, <c>beta</c>, <c>dev</c>.</param>
/// <param name="SigningKeyPath">
/// Private signing key file: written to <c>signing.keyPath</c>, and its <c>.pub.pem</c> added to
/// <c>signing.trustedKeyPaths</c>. Relative paths are relative to the workspace folder. An existing different key path is
/// only replaced with <paramref name="Reconfigure"/>.
/// </param>
/// <param name="ProjectId">Machine-readable id of a new workspace. Null: derived from the name.</param>
/// <param name="InputPath">Default build input folder of a new workspace.</param>
public sealed record InitRequest(
    string Folder,
    string? Name = null,
    string? Channel = null,
    StorageSettings? Storage = null,
    bool Reconfigure = false,
    IReadOnlyList<string>? Channels = null,
    string? SigningKeyPath = null,
    string? ProjectId = null,
    string? InputPath = null);

/// <summary>Where releases are uploaded and served from. Holds no credentials.</summary>
public sealed record StorageSettings(string Endpoint, string Bucket, string Region, string? Prefix, string PublicUrl);

/// <param name="Channel">The workspace's default channel.</param>
/// <param name="AlreadyExisted">A workspace was already there; it was not overwritten.</param>
/// <param name="Updated">The workspace config was written (a new workspace, or storage or signing applied).</param>
/// <param name="StorageConfigured">The default channel's publish profile names real storage (not the placeholder).</param>
public sealed record InitResult(
    string WorkspacePath,
    string Channel,
    bool AlreadyExisted,
    IReadOnlyList<string> Channels,
    bool Updated,
    bool StorageConfigured);

/// <param name="WorkspacePath">Where to look for a workspace: this folder, then each parent.</param>
/// <param name="Channel">Report only this channel. Null: every channel (files: the default channel).</param>
/// <param name="IncludeVersions">List the built versions of the reported channels.</param>
/// <param name="FilesOfVersion">List the files of this built version.</param>
/// <param name="ManifestPath">
/// Summarize a release manifest: a <c>manifest.json</c> path, a version folder, or an http(s)/file URL of either. Needs
/// no workspace.
/// </param>
public sealed record StatusRequest(
    string WorkspacePath,
    string? Channel = null,
    bool IncludeVersions = false,
    string? FilesOfVersion = null,
    string? ManifestPath = null);

/// <summary>
/// <paramref name="Workspace"/> is null only for a manifest-only request outside a workspace; the optional parts are null
/// unless requested.
/// </summary>
public sealed record StatusResult(
    WorkspaceSummary? Workspace,
    IReadOnlyList<ChannelStatus> Channels,
    IReadOnlyList<VersionSummary>? Versions,
    FilesListing? Files,
    ManifestInfo? ManifestInfo);

public sealed record WorkspaceSummary(string Path, string ProjectName, string ProjectId, string? DefaultChannel);

/// <param name="CurrentVersion">The live (published) version, if any.</param>
/// <param name="Pending">Builds in progress and builds waiting to be published.</param>
public sealed record ChannelStatus(
    string Id,
    string DisplayName,
    bool IsDefault,
    string? CurrentVersion,
    DateTime? PublishedAt,
    string? ManifestUrl,
    IReadOnlyList<PendingOperation> Pending);

/// <param name="Kind"><c>build</c> (in progress) or <c>publish</c> (built, not yet published).</param>
public sealed record PendingOperation(string Kind, string Version, DateTime Since);

/// <summary>
/// A built version, newest first: the channel history (<see cref="ChannelState.History"/>) joined with the version's
/// own metadata. <paramref name="UniqueChunks"/> and <paramref name="StoredBytes"/> are null when the version folder is
/// gone (cleaned up).
/// </summary>
public sealed record VersionSummary(
    string Channel,
    string Version,
    VersionStatus Status,
    DateTime BuiltAt,
    DateTime? PublishedAt,
    int FileCount,
    long TotalSize,
    long? UniqueChunks,
    long? StoredBytes);

public sealed record FilesListing(string Channel, string Version, IReadOnlyList<FileEntry> Entries);

/// <param name="IsOverride">The strategy was set by hand rather than by the build's rules.</param>
public sealed record FileEntry(string Path, UpdateStrategy Strategy, long Size, bool IsOverride);

/// <summary>
/// Summary of a hosting-format-v2 manifest. <paramref name="Signed"/> means a well-formed <c>.sig</c> envelope sits beside
/// it; the signatures are not verified (no trusted key is involved), <paramref name="KeyIds"/> name the signers.
/// </summary>
public sealed record ManifestInfo(
    string Source,
    string Version,
    DateTime BuildDate,
    string ChunkingAlgorithm,
    int Files,
    long TotalSize,
    int UniqueChunks,
    int Bundles,
    long StoredBytes,
    bool Signed,
    IReadOnlyList<string> KeyIds);

/// <summary><c>init --clear-credentials</c>: the stored publish credentials were removed (or there were none).</summary>
/// <param name="Store">Where they were stored.</param>
/// <param name="EnvironmentConfigured">PATCHSYNC_S3_* variables are set; they still supply credentials.</param>
public sealed record CredentialsClearResult(bool Deleted, string Store, bool EnvironmentConfigured);
