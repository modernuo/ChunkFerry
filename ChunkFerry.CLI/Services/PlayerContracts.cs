using ChunkFerry.Common.Manifest;
using ChunkFerry.SDK.Client;
using ChunkFerry.SDK.Planning;

namespace ChunkFerry.CLI.Services;

/// <summary><c>patch</c>, <c>repair</c>, <c>scan</c> and <c>verify</c>: the player tools, over the SDK client.</summary>
public interface IPlayerToolsService
{
    Task<ServiceResult<PatchOutcome>> PatchAsync(PlayerRequest r, IProgress<OwnerEvent>? p, CancellationToken ct);

    Task<ServiceResult<RepairOutcome>> RepairAsync(PlayerRequest r, IProgress<OwnerEvent>? p, CancellationToken ct);

    Task<ServiceResult<ScanOutcome>> ScanAsync(PlayerRequest r, bool failIfOutdated, CancellationToken ct);

    Task<ServiceResult<VerifyOutcome>> VerifyAsync(PlayerRequest r, CancellationToken ct);
}

/// <summary>An install and the release to bring it to (or check it against).</summary>
/// <param name="Url">
/// The channel root (holds <c>channel.json</c> and <c>versions/</c>): an http(s) URL, a <c>file://</c> URI, or an
/// existing folder.
/// </param>
/// <param name="InstallPath">The install folder. Only <c>patch</c> creates it.</param>
/// <param name="Version">The release to use; null: <c>channel.json</c>'s current version.</param>
/// <param name="TrustedKeyFiles">
/// Public key files (PEM or DER) trusted to sign releases. Required unless <paramref name="AllowUnsigned"/>.
/// </param>
/// <param name="AllowUnsigned">Use releases without checking signatures (development only; warning <c>trust.unverified</c>).</param>
/// <param name="ExpectedChannelId">Refuse a <c>channel.json</c> that names another channel (<c>channel.mismatch</c>).</param>
/// <param name="MultiRange">The CDN answers multi-range requests (fewer requests). Ignored for a local channel.</param>
/// <param name="RestoreModified"><c>repair</c> only: also overwrite UpdateIfNotModified files the player edited.</param>
public sealed record PlayerRequest(
    string Url,
    string InstallPath,
    string? Version,
    IReadOnlyList<string> TrustedKeyFiles,
    bool AllowUnsigned = false,
    bool MultiRange = false,
    bool RestoreModified = false,
    string? ExpectedChannelId = null);

/// <param name="Version">The release the install now matches.</param>
/// <param name="TrustedKeyIds">
/// Ids of the trusted keys the release signature was required from and checked against (one of them signed it; the SDK
/// does not say which). Empty when the release was not verified.
/// </param>
/// <param name="RequestCount">Range requests the plan made (fault-free estimate; retries are not counted).</param>
public sealed record PatchOutcome(
    string Version,
    IReadOnlyList<string> TrustedKeyIds,
    string Message,
    int FilesCommitted,
    int FilesDeleted,
    long BytesDownloaded,
    long BytesFromLocal,
    long BytesResumed,
    int RequestCount,
    double ElapsedSeconds);

/// <summary>A file a repair kept as the player's, and why (<see cref="FileDecision.SkipCreateOnly"/> or <see cref="FileDecision.SkipLocallyModified"/>).</summary>
public sealed record KeptFile(string Path, FileDecision Decision);

/// <summary>Mirrors the SDK's <c>RepairResult</c>.</summary>
/// <param name="Patch">The executed run.</param>
/// <param name="FilesVerified">Managed files checked (present ones by a full re-hash).</param>
/// <param name="Repaired">Paths the repair planned to restore (missing or damaged); <see cref="Patch"/> counts what ran.</param>
/// <param name="Kept">Files that differ but were kept as the player's.</param>
/// <param name="Deleted">Paths planned for deletion.</param>
/// <param name="RestoreModified">The repair also restored player-edited UpdateIfNotModified files.</param>
public sealed record RepairOutcome(
    PatchOutcome Patch,
    int FilesVerified,
    IReadOnlyList<string> Repaired,
    IReadOnlyList<KeptFile> Kept,
    IReadOnlyList<string> Deleted,
    bool RestoreModified);

/// <summary>A file a patch would change, for <c>scan --details</c>.</summary>
public sealed record ScanChange(string Path, long Size, FileDecision Decision);

/// <summary>
/// What the next patch would do, from the same plan it executes. <paramref name="WireBytes"/> and
/// <paramref name="RequestCount"/> assume a fault-free run.
/// </summary>
/// <param name="StagingBytesRequired">Σ staged file sizes (an upper bound of what staging allocates).</param>
/// <param name="FreeSpaceBytes">Free bytes on the install volume (<see cref="long.MaxValue"/> if unknown).</param>
/// <param name="FreeSpaceRequiredBytes">Staging bytes plus the preflight margin; 0 when nothing is staged.</param>
/// <param name="RecoveredInterruptedCommit">An interrupted update was finished before planning.</param>
/// <param name="Changes">Every file that is not up to date, largest first.</param>
public sealed record ScanOutcome(
    string Version,
    IReadOnlyList<string> TrustedKeyIds,
    bool UpToDate,
    int FilesUpToDate,
    int FilesToUpdate,
    int FilesToDelete,
    int FilesSkipped,
    long WireBytes,
    int RequestCount,
    long BytesFromLocal,
    long BytesAlreadyStaged,
    long StagingBytesRequired,
    long FreeSpaceBytes,
    long FreeSpaceRequiredBytes,
    bool RecoveredInterruptedCommit,
    IReadOnlyList<ScanChange> Changes);

/// <summary>One file that did not simply match.</summary>
/// <param name="LocalHash">The file's SHA-256; null when it is missing.</param>
public sealed record VerifyFile(string Path, FileStatusType Status, UpdateStrategy Strategy, string ExpectedHash, string? LocalHash);

/// <summary>
/// A full re-hash of every managed file. <paramref name="Allowed"/> differ but may (CreateOnly, player-edited
/// UpdateIfNotModified); <paramref name="Outdated"/> are UpdateIfNotModified files still at their base content;
/// <paramref name="Mismatched"/> are missing or damaged. Verification fails (exit 6) when either of the last two is non-empty.
/// </summary>
/// <param name="Checked">Managed files checked.</param>
/// <param name="Passed">Files that match the release.</param>
public sealed record VerifyOutcome(
    string Version,
    IReadOnlyList<string> TrustedKeyIds,
    int Checked,
    int Passed,
    IReadOnlyList<VerifyFile> Allowed,
    IReadOnlyList<VerifyFile> Outdated,
    IReadOnlyList<VerifyFile> Mismatched);
