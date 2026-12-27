using System.Security.Cryptography;
using ChunkFerry.Common.Manifest;
using ChunkFerry.Common.Release;
using ChunkFerry.Common.Signing;
using ChunkFerry.Common.Storage;
using ChunkFerry.SDK.Commit;
using ChunkFerry.SDK.Engine;
using ChunkFerry.SDK.Fetch;
using ChunkFerry.SDK.Formats;
using ChunkFerry.SDK.Index;
using ChunkFerry.SDK.Install;
using ChunkFerry.SDK.Internal;
using ChunkFerry.SDK.Net;
using ChunkFerry.SDK.Planning;
using ChunkFerry.SDK.Release;
using ChunkFerry.SDK.Signing;
using ChunkFerry.SDK.Staging;

namespace ChunkFerry.SDK.Client;

/// <summary>
/// Client facade: load a release from the CDN, patch an install to it, and verify an install. Disposing the client
/// disposes the storage provider.
/// </summary>
/// <remarks>
/// When <see cref="PatchClientOptions.RequireSignature"/> is true (the default), releases are verified against
/// <see cref="PatchClientOptions.TrustedKeys"/> when loaded, and every method that takes a <see cref="LoadedRelease"/>
/// refuses one that was not authenticated (built by hand, or loaded with a non-authenticating verifier) with
/// <see cref="ManifestSignatureException"/> (<see cref="SignatureFailure.Missing"/>) before touching the install.
/// </remarks>
public sealed class ChunkFerryClient : IDisposable
{
    private readonly IStorageProvider _storage;
    private readonly PatchClientOptions _options;
    private readonly PatchEngine _engine;
    private readonly IManifestVerifier _verifier;
    private readonly SignatureManifestVerifier? _signatureVerifier;

    /// <summary>Creates a client over <paramref name="storage"/> (rooted at the channel URL), which it disposes.</summary>
    /// <param name="storage">The channel root.</param>
    /// <param name="options">
    /// Signatures are required by default, so options without <see cref="PatchClientOptions.TrustedKeys"/> throw unless
    /// <see cref="PatchClientOptions.RequireSignature"/> is <see langword="false"/>.
    /// </param>
    /// <exception cref="ArgumentException">Signatures are required but no trusted key is configured, or one is null.</exception>
    public ChunkFerryClient(IStorageProvider storage, PatchClientOptions? options = null)
        : this(storage, options ?? new PatchClientOptions(), engineOptions: null)
    {
    }

    /// <summary>For tests: explicit engine options; <see cref="PatchEngineOptions.RequireAuthenticatedRelease"/> is still forced when signatures are required.</summary>
    internal ChunkFerryClient(IStorageProvider storage, PatchClientOptions options, PatchEngineOptions? engineOptions)
    {
        _storage = storage ?? throw new ArgumentNullException(nameof(storage));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        if (_options.MaxConcurrentRequests < 1)
            throw new ArgumentOutOfRangeException(nameof(options), _options.MaxConcurrentRequests,
                "MaxConcurrentRequests must be at least 1.");
        if (_options.ExpectedChannelId is { } expected && !ChannelParser.IsValidChannelId(expected))
            throw new ArgumentException($"ExpectedChannelId '{expected}' is not a valid channel id.", nameof(options));
        if (_options.MinimumChannelSequence is { } minimum)
        {
            if (minimum < 1)
                throw new ArgumentOutOfRangeException(nameof(options), minimum, "MinimumChannelSequence must be at least 1.");
            if (_options.ExpectedChannelId is null)
                throw new ArgumentException("MinimumChannelSequence needs ExpectedChannelId: sequences are counted per channel.",
                    nameof(options));
        }
        _verifier = _options.ResolveVerifier();
        // channel.json is always checked with TrustedKeys, even when a custom ManifestVerifier handles the manifest.
        _signatureVerifier = _options.CreateSignatureVerifier();
        engineOptions ??= new PatchEngineOptions
        {
            MaxConcurrency = _options.MaxConcurrency,
            Fetch = new ChunkFetcherOptions { Retry = _options.Retry, MaxConcurrentRequests = _options.MaxConcurrentRequests },
            Formats = _options.Formats,
        };
        if (_options.RequireSignature) engineOptions.RequireAuthenticatedRelease = true;
        _engine = new PatchEngine(storage, engineOptions);
    }

    /// <summary>Loads and verifies release <paramref name="version"/>; only transient failures are retried.</summary>
    /// <remarks>
    /// Not for updating an install that follows a channel: <see cref="PatchAsync"/> and <see cref="RepairAsync"/> refuse the
    /// release there, unless it is the installed one. Use <see cref="GetUpdateAsync"/>.
    /// </remarks>
    /// <param name="version">The version to load; the manifest must name exactly this version.</param>
    /// <param name="versionPrefix">Provider-relative directory of the release; default <c>versions/{version}/</c>.</param>
    /// <exception cref="InvalidReleaseException">The release is malformed, inconsistent or not <paramref name="version"/>.</exception>
    /// <exception cref="ManifestVerificationException">
    /// The verifier rejected the release (<see cref="ManifestSignatureException.Reason"/> says why a signature failed).
    /// </exception>
    /// <exception cref="ClientTooOldException">The release needs a newer client; nothing but signed metadata was read.</exception>
    public Task<LoadedRelease> GetReleaseAsync(string version, string? versionPrefix = null, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(version);
        var prefix = versionPrefix ?? ReleaseLayout.VersionPrefix(version);
        return _options.Retry.ExecuteAsync(
            token => ManifestLoader.LoadAsync(_storage, prefix, version, _verifier, token), ct);
    }

    /// <summary>Reads a small signed file (normally <c>channel.json</c>) and checks it against <c>{path}.sig</c>.</summary>
    /// <remarks>
    /// Uses <see cref="PatchClientOptions.TrustedKeys"/> only, never a custom
    /// <see cref="PatchClientOptions.ManifestVerifier"/>. When <see cref="PatchClientOptions.RequireSignature"/> is
    /// false the bytes are returned unverified and no <c>.sig</c> is fetched.
    /// </remarks>
    /// <param name="path">Provider-relative path of the file (at most 1 MiB).</param>
    /// <exception cref="ManifestSignatureException">The signature is missing, malformed, untrusted or invalid.</exception>
    /// <exception cref="InvalidReleaseException">The file is over 1 MiB.</exception>
    public Task<ReadOnlyMemory<byte>> GetVerifiedChannelBytesAsync(string path = "channel.json", CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        if (!ManifestPath.IsValid(path, out var reason))
            throw new ArgumentException($"Invalid path '{path}': {reason}.", nameof(path));
        return _options.Retry.ExecuteAsync(
            token => VerifiedBlobReader.ReadAsync(_storage, path, _options.RequireSignature ? _signatureVerifier : null, token), ct);
    }

    /// <summary>Name of the channel file at the channel root (the storage provider's root).</summary>
    public const string ChannelFileName = "channel.json";

    /// <summary>Largest channel file accepted, in bytes; anything larger is rejected before it is parsed.</summary>
    public static readonly int MaxChannelFileBytes = VerifiedBlobReader.MaxBlobBytes;

    /// <summary>Reads, verifies and parses <c>channel.json</c> at the channel root.</summary>
    /// <remarks>
    /// The channel root is the storage provider's root: give it the channel URL (for example
    /// <c>https://cdn.example.com/prod/</c>), not the bucket root.
    /// </remarks>
    /// <exception cref="ManifestSignatureException">channel.json's signature is missing, malformed, untrusted or invalid.</exception>
    /// <exception cref="ChannelMismatchException">
    /// <see cref="PatchClientOptions.ExpectedChannelId"/> is set and channel.json names another channel.
    /// </exception>
    /// <exception cref="ChannelBelowMinimumException">channel.json is older than
    /// <see cref="PatchClientOptions.MinimumChannelSequence"/>.</exception>
    /// <exception cref="InvalidReleaseException">channel.json is too large, not valid JSON, or lacks a valid required field.</exception>
    public async Task<ChannelInfo> GetChannelAsync(CancellationToken ct = default)
    {
        var bytes = await GetVerifiedChannelBytesAsync(ChannelFileName, ct).ConfigureAwait(false);
        var channel = ChannelParser.Parse(bytes.Span, ChannelFileName);
        if (_options.RequireSignature) channel = channel.VerifiedWith(_signatureVerifier!);
        EnsureAllowed(channel);
        return channel;
    }

    // Before anything the channel says is used: it may come from a client with other options.
    private void EnsureAllowed(ChannelInfo channel)
    {
        if (_options.RequireSignature && !(channel.VerifiedBy is { } verifier && _signatureVerifier!.Covers(verifier)))
            throw new ManifestSignatureException(
                channel.VerifiedBy is null ? SignatureFailure.Missing : SignatureFailure.NoTrustedSignature,
                "Signatures are required, but this ChannelInfo was not verified with this client's trusted keys "
                + "(fetch it with this client's GetChannelAsync).") { SignedPath = ChannelFileName };
        if (_options.ExpectedChannelId is { } expected && !string.Equals(channel.ChannelId, expected, StringComparison.Ordinal))
            throw new ChannelMismatchException(expected, channel.ChannelId);
        if (_options.MinimumChannelSequence is { } minimum && channel.Sequence < minimum)
            throw new ChannelBelowMinimumException(channel.ChannelId, channel.Sequence, minimum);
    }

    /// <summary>
    /// Loads and verifies the release <c>channel.json</c> names; the manifest must match
    /// <see cref="ChannelInfo.CurrentManifestSha256"/>.
    /// </summary>
    /// <remarks>
    /// The release carries the channel id and sequence, which <see cref="PatchAsync"/> and <see cref="RepairAsync"/>
    /// check against the install to refuse rollbacks.
    /// </remarks>
    /// <exception cref="ManifestSignatureException">channel.json or the manifest failed its signature check.</exception>
    /// <exception cref="ChannelMismatchException">channel.json names a channel other than
    /// <see cref="PatchClientOptions.ExpectedChannelId"/>.</exception>
    /// <exception cref="ChannelBelowMinimumException">channel.json is older than
    /// <see cref="PatchClientOptions.MinimumChannelSequence"/>.</exception>
    /// <exception cref="ManifestVerificationException">The manifest verifier rejected the release, or the manifest is not
    /// the one channel.json names (SHA-256 mismatch).</exception>
    /// <exception cref="InvalidReleaseException">channel.json or the release is malformed.</exception>
    /// <exception cref="ClientTooOldException">The release needs a newer client; nothing but signed metadata was read.</exception>
    public async Task<LoadedRelease> GetCurrentReleaseAsync(CancellationToken ct = default)
    {
        var channel = await GetChannelAsync(ct).ConfigureAwait(false);
        return await GetChannelReleaseAsync(channel, ct).ConfigureAwait(false);
    }

    /// <summary>Loads and verifies the release a previously read <paramref name="channel"/> names.</summary>
    /// <remarks>
    /// Fetch <paramref name="channel"/> with this client's <see cref="GetChannelAsync"/>. When signatures are required, one
    /// from another client is accepted only if this client trusts every key that client trusts.
    /// </remarks>
    /// <exception cref="ManifestSignatureException">The manifest failed its signature check, or signatures are required and
    /// <paramref name="channel"/> was not verified with this client's trusted keys.</exception>
    /// <exception cref="ChannelMismatchException"><paramref name="channel"/> is not
    /// <see cref="PatchClientOptions.ExpectedChannelId"/>.</exception>
    /// <exception cref="ChannelBelowMinimumException"><paramref name="channel"/> is older than
    /// <see cref="PatchClientOptions.MinimumChannelSequence"/>.</exception>
    /// <exception cref="ManifestVerificationException">The manifest verifier rejected the release, or the manifest is not
    /// the one channel.json names (SHA-256 mismatch).</exception>
    /// <exception cref="InvalidReleaseException">The release is malformed.</exception>
    /// <exception cref="ClientTooOldException">The release needs a newer client; nothing but signed metadata was read.</exception>
    public async Task<LoadedRelease> GetChannelReleaseAsync(ChannelInfo channel, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(channel);
        EnsureAllowed(channel);
        channel.ThrowIfUnsupported();
        var release = await GetReleaseAsync(channel.CurrentVersion, ct: ct).ConfigureAwait(false);
        if (!string.Equals(release.ManifestSha256, channel.CurrentManifestSha256, StringComparison.OrdinalIgnoreCase))
            throw new ManifestVerificationException(
                $"The manifest of {channel.CurrentVersion} has SHA-256 {release.ManifestSha256}, but channel.json names " +
                $"{channel.CurrentManifestSha256}.");
        return release with { ChannelId = channel.ChannelId, ChannelSequence = channel.Sequence };
    }

    /// <summary>
    /// As <see cref="GetCurrentReleaseAsync"/>, for updating <paramref name="installRoot"/>: when the
    /// channel has an update pack from the installed release, only the differences are downloaded, and
    /// <see cref="PatchAsync"/> can fetch changed data as small patches. An install that is already current needs only channel.json.
    /// </summary>
    /// <inheritdoc cref="GetCurrentReleaseAsync" path="/exception"/>
    public async Task<LoadedRelease> GetUpdateAsync(string installRoot, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(installRoot);
        var channel = await GetChannelAsync(ct).ConfigureAwait(false);
        return await GetChannelUpdateAsync(channel, installRoot, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// As <see cref="GetChannelReleaseAsync"/>, for updating <paramref name="installRoot"/>
    /// (see <see cref="GetUpdateAsync(string, CancellationToken)"/>).
    /// </summary>
    /// <remarks>
    /// Reads the install but changes nothing. Whenever the saved release or the update pack is missing or does not fit, the
    /// whole manifest and chunk table are loaded instead. A custom <see cref="PatchClientOptions.ManifestVerifier"/> always
    /// gets the whole manifest.
    /// </remarks>
    /// <inheritdoc cref="GetChannelReleaseAsync" path="/exception"/>
    public async Task<LoadedRelease> GetChannelUpdateAsync(ChannelInfo channel, string installRoot, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(channel);
        ArgumentException.ThrowIfNullOrEmpty(installRoot);
        EnsureAllowed(channel); // the channel's signature stands in for the manifest's below
        channel.ThrowIfUnsupported();
        if (channel.CurrentReleaseSha256 is not null && _options.ManifestVerifier is null)
        {
            try
            {
                if (await UpdatePackLoader.TryLoadAsync(_storage, channel, Path.GetFullPath(installRoot), ct).ConfigureAwait(false) is { } release)
                    return release with { Authenticated = _options.RequireSignature };
            }
            catch (Exception ex) when (!(ex is OperationCanceledException && ct.IsCancellationRequested))
            {
                // An optimisation: whatever is wrong with it, the release itself decides below.
            }
        }
        return await GetChannelReleaseAsync(channel, ct).ConfigureAwait(false);
    }

    /// <summary>What <paramref name="installRoot"/> was last patched or repaired to; null when nothing is installed or the state is unreadable.</summary>
    /// <remarks>Takes no lock, so it may race a running patch.</remarks>
    public async Task<InstalledRelease?> GetInstalledAsync(string installRoot, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(installRoot);
        var root = Path.GetFullPath(installRoot);
        InstallState state;
        try
        {
            (state, _) = await InstallState.LoadAsync(root, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
        if (state.Version is null || state.UpdatedUtc is null) return null;
        return new InstalledRelease(state.Version, state.ChannelId, state.ChannelSequence,
            DateTime.SpecifyKind(state.UpdatedUtc.Value, DateTimeKind.Utc), File.Exists(InstallLayout.JournalPath(root)));
    }

    /// <summary>Brings <paramref name="installRoot"/> to <paramref name="release"/>, downloading only chunks no local file provides.</summary>
    /// <remarks>
    /// A missing <paramref name="installRoot"/> is created. Cancellation and failures before the commit behave like a
    /// crash: nothing is committed, staging is kept, and the next run resumes. Progress callbacks run synchronously on
    /// worker threads, possibly concurrently.
    /// </remarks>
    /// <exception cref="ManifestSignatureException">Signatures are required and <paramref name="release"/> is not
    /// authenticated; nothing was touched.</exception>
    /// <exception cref="StaleChannelException">The release comes from an older channel.json than the install's; nothing was touched.</exception>
    /// <exception cref="InstallFollowsChannelException">The install follows a channel, and the release was loaded by version
    /// and is not the installed one.</exception>
    /// <exception cref="InstallLockedException">Another operation holds the install lock; nothing was touched.</exception>
    /// <exception cref="InsufficientDiskSpaceException">Not enough space to stage; thrown before any download.</exception>
    /// <exception cref="InstallPathConflictException">A target path is blocked by an existing file or directory.</exception>
    /// <exception cref="InstallFilesInUseException">Files to replace or delete are open elsewhere; nothing was changed.</exception>
    /// <exception cref="PendingCommitException">A commit hit an I/O error; the next run finishes it.</exception>
    /// <exception cref="PatchDownloadException">Some chunks could not be downloaded after all retries; staging is kept.</exception>
    /// <exception cref="PatchVerificationException">A staged file failed its SHA-256 check twice; nothing was committed.</exception>
    /// <exception cref="PatchIncompleteException">Some files could not be installed during commit. Retry before launching.</exception>
    /// <exception cref="OperationCanceledException">Cancelled before the commit started; staging is kept.</exception>
    public Task<PatchResult> PatchAsync(string installRoot, LoadedRelease release,
        IProgress<PatchProgress>? progress = null, CancellationToken ct = default)
    {
        EnsureAllowed(release);
        return _engine.PatchAsync(installRoot, release, MapProgress(progress), ct);
    }

    /// <summary>What <see cref="PatchAsync"/> would do now, without staging or downloading anything.</summary>
    /// <remarks>
    /// Holds the install lock and completes a pending commit first; otherwise writes nothing, so an interrupted run's
    /// staging survives. <see cref="PlanSummary.WireBytes"/> and <see cref="PlanSummary.RequestCount"/> are exact for a
    /// fault-free run on a CDN that honours <see cref="IStorageProvider.SupportsMultiRange"/>.
    /// </remarks>
    /// <exception cref="StaleChannelException">The release comes from an older channel.json than the install's; nothing was touched.</exception>
    /// <exception cref="InstallFollowsChannelException">The install follows a channel, and the release was loaded by version
    /// and is not the installed one.</exception>
    /// <exception cref="InstallLockedException">Another operation holds the install lock; nothing was touched.</exception>
    /// <exception cref="InstallPathConflictException">A pending commit is blocked by a path in the install.</exception>
    /// <exception cref="PendingCommitException">A pending commit could not be finished (a file is in use).</exception>
    /// <exception cref="InstallFilesInUseException">A file to check for deletion is open elsewhere.</exception>
    /// <exception cref="DirectoryNotFoundException">The install root does not exist (it is not created).</exception>
    public async Task<ScanReport> ScanAsync(string installRoot, LoadedRelease release,
        IProgress<PatchProgress>? progress = null, CancellationToken ct = default)
    {
        EnsureAllowed(release);
        var outcome = await _engine.ScanAsync(installRoot, release, MapProgress(progress), ct).ConfigureAwait(false);
        return new ScanReport(outcome.Plan.Summary, outcome.Plan.Decisions, outcome.FreeSpaceBytes,
            outcome.RecoveredInterruptedCommit, outcome.Warnings);
    }

    /// <summary>Re-hashes every managed file in full and replaces those that differ from <paramref name="release"/>.</summary>
    /// <remarks>Unmanaged files are untouched; player-owned files are kept unless <see cref="RepairOptions.RestoreModified"/>.</remarks>
    /// <exception cref="StaleChannelException">The release comes from an older channel.json than the install's; nothing was touched.</exception>
    /// <exception cref="InstallFollowsChannelException">The install follows a channel, and the release was loaded by version
    /// and is not the installed one.</exception>
    /// <exception cref="PatchIncompleteException">Some files could not be restored during commit. Retry before launching.</exception>
    public Task<RepairResult> RepairAsync(string installRoot, LoadedRelease release, RepairOptions? options = null,
        IProgress<PatchProgress>? progress = null, CancellationToken ct = default)
    {
        EnsureAllowed(release);
        return _engine.RepairAsync(installRoot, release, options, MapProgress(progress), ct);
    }

    // Runs before any lock, replay or disk access.
    private void EnsureAllowed(LoadedRelease release) => ReleaseGuard.EnsureAllowed(release, _options.RequireSignature);

    private static InlineProgress<PatchEngineProgress>? MapProgress(IProgress<PatchProgress>? progress) =>
        progress is null
            ? null
            : new InlineProgress<PatchEngineProgress>(p => progress.Report(new PatchProgress
            {
                Phase = Map(p.Phase),
                FilesComplete = p.FilesComplete,
                FilesTotal = p.FilesTotal,
                BytesComplete = p.BytesComplete,
                BytesTotal = p.BytesTotal,
                BytesDownloaded = p.BytesDownloaded,
                BytesCopied = p.BytesFromLocal,
                CurrentFile = p.CurrentFile,
                BytesResumed = p.BytesResumed,
                BytesHashed = p.BytesHashed,
            }));

    /// <summary>Hashes every non-Delete file of the release in full, bypassing the chunk cache, and compares it with the manifest.</summary>
    /// <remarks>
    /// Player-changeable files that differ are <see cref="FileStatusType.ModifiedAllowed"/>, not failures; an
    /// <see cref="UpdateStrategy.UpdateIfNotModified"/> file still at its base hash is
    /// <see cref="FileStatusType.Outdated"/> and fails. Links, and paths under them, are reported missing without being
    /// opened. Read-only and holds the install lock; a pending commit is not replayed.
    /// </remarks>
    /// <exception cref="InstallLockedException">Another operation holds the install lock; nothing was read.</exception>
    /// <exception cref="PendingCommitException">A commit journal is pending; nothing was read.</exception>
    /// <exception cref="DirectoryNotFoundException">The install root does not exist.</exception>
    public async Task<VerifyResult> VerifyAsync(string installRoot, LoadedRelease release,
        IProgress<VerifyProgress>? progress = null, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(installRoot);
        EnsureAllowed(release);
        var root = Path.GetFullPath(installRoot);
        using var installLock = InstallLock.Acquire(root);
        if (File.Exists(InstallLayout.JournalPath(root)))
            throw new PendingCommitException(
                "An update is half-applied (an interrupted commit is pending), so the install cannot be verified. " +
                "Run patch or repair to finish it, then verify again.");
        // A corrupt or unreadable state only loses the recorded base hashes; the manifest's BaseHash still applies.
        var (state, _) = await InstallState.LoadAsync(root, ct).ConfigureAwait(false);

        var files = release.Manifest.Files.Where(f => f.Strategy != UpdateStrategy.Delete).ToList();
        var passed = new List<FileStatus>();
        var allowed = new List<FileStatus>();
        var outdated = new List<FileStatus>();
        var failed = new List<FileStatus>();

        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            var done = passed.Count + allowed.Count + outdated.Count + failed.Count;
            progress?.Report(new VerifyProgress(done, files.Count, passed.Count + allowed.Count, outdated.Count + failed.Count, file.Path));
            var full = ManifestPath.Resolve(root, file.Path);
            // Never open a link: its target may be outside the install.
            if (InstallPathGuard.IsLinkOrUnderLink(root, file.Path) || !File.Exists(full))
            {
                failed.Add(new FileStatus(file.Path, file.Size, FileStatusType.Missing, null, file.Sha256, file.Strategy));
                continue;
            }

            var hash = await HashFileAsync(full, ct).ConfigureAwait(false);
            if (string.Equals(hash, file.Sha256, StringComparison.OrdinalIgnoreCase))
                passed.Add(new FileStatus(file.Path, file.Size, FileStatusType.UpToDate, hash, file.Sha256, file.Strategy));
            else if (file.Strategy == UpdateStrategy.UpdateIfNotModified && IsBase(state, file, hash))
                outdated.Add(new FileStatus(file.Path, file.Size, FileStatusType.Outdated, hash, file.Sha256, file.Strategy));
            else if (file.Strategy is UpdateStrategy.CreateOnly or UpdateStrategy.UpdateIfNotModified)
                allowed.Add(new FileStatus(file.Path, file.Size, FileStatusType.ModifiedAllowed, hash, file.Sha256, file.Strategy));
            else
                failed.Add(new FileStatus(file.Path, file.Size, FileStatusType.NeedsUpdate, hash, file.Sha256, file.Strategy));
        }

        progress?.Report(new VerifyProgress(files.Count, files.Count, passed.Count + allowed.Count, outdated.Count + failed.Count, null));
        return new VerifyResult { Passed = passed, Allowed = allowed, Outdated = outdated, Failed = failed };
    }

    // Same rule as the planner: the recorded hash, else the manifest's BaseHash.
    private static bool IsBase(InstallState state, ReleaseFile file, string localHash)
    {
        var baseHash = state.OriginalHashes.TryGetValue(file.Path, out var recorded) ? recorded : file.BaseHash;
        return baseHash is not null && string.Equals(baseHash, localHash, StringComparison.OrdinalIgnoreCase);
    }

    private static PatchPhase Map(PatchEnginePhase phase) => phase switch
    {
        PatchEnginePhase.Recovering => PatchPhase.Recovering,
        PatchEnginePhase.Indexing => PatchPhase.Indexing,
        PatchEnginePhase.Planning => PatchPhase.Planning,
        PatchEnginePhase.Staging => PatchPhase.Staging,
        PatchEnginePhase.Downloading => PatchPhase.Downloading,
        PatchEnginePhase.Verifying => PatchPhase.Verifying,
        PatchEnginePhase.Committing => PatchPhase.Committing,
        PatchEnginePhase.Complete => PatchPhase.Complete,
        _ => throw new ArgumentOutOfRangeException(nameof(phase), phase, null),
    };

    private static async Task<string> HashFileAsync(string path, CancellationToken ct)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false));
    }

    public void Dispose()
    {
        if (_storage is IDisposable disposable) disposable.Dispose();
    }
}

/// <summary>Result of <see cref="ChunkFerryClient.ScanAsync"/>: the plan the next patch would execute.</summary>
/// <param name="Summary">
/// The plan's summary; <see cref="PlanSummary.StagingBytesRequired"/> is an upper bound of what staging allocates.
/// </param>
/// <param name="Files">Manifest path → decision, for every file of the release, and for each file of the installed release that this one no longer lists and that is deleted or kept because the player changed it.</param>
/// <param name="FreeSpaceBytes">Free bytes on the install volume now (<see cref="long.MaxValue"/> if unknown).</param>
/// <param name="RecoveredInterruptedCommit">A pending commit (journal) was completed before planning.</param>
/// <param name="Warnings">Non-fatal problems (ignored cache or state, replay notes, planner notes).</param>
public sealed record ScanReport(
    PlanSummary Summary,
    IReadOnlyDictionary<string, FileDecision> Files,
    long FreeSpaceBytes,
    bool RecoveredInterruptedCommit,
    IReadOnlyList<PatchWarning> Warnings)
{
    /// <summary>True when the install already matches the release (nothing to stage or delete).</summary>
    public bool IsUpToDate => Summary.FilesToUpdate == 0 && Summary.FilesToDelete == 0;

    /// <summary>Most free space the patch needs: staging bytes plus the 64 MiB preflight margin, or 0 when nothing is staged.</summary>
    public long FreeSpaceRequiredBytes => Summary.FilesToUpdate > 0 ? Summary.StagingBytesRequired + DiskSpace.SafetyMargin : 0;

    /// <summary><see cref="FreeSpaceBytes"/> covers <see cref="FreeSpaceRequiredBytes"/>.</summary>
    public bool HasEnoughFreeSpace => FreeSpaceBytes >= FreeSpaceRequiredBytes;
}

/// <summary>Options for <see cref="ChunkFerryClient"/>.</summary>
public sealed class PatchClientOptions
{
    /// <summary>Public keys trusted to sign releases and <c>channel.json</c>; required while <see cref="RequireSignature"/> is true.</summary>
    public IReadOnlyList<TrustedKey> TrustedKeys { get; init; } = [];

    /// <summary>Whether releases and <c>channel.json</c> must be signed by a <see cref="TrustedKeys"/> key (default true).</summary>
    /// <remarks>
    /// With no trusted key the client constructor throws, so a launcher fails closed. <see langword="false"/> skips
    /// verification entirely, even when keys are configured.
    /// </remarks>
    public bool RequireSignature { get; init; } = true;

    /// <summary>Checks <c>manifest.json.zst</c> before it is parsed; null selects one from <see cref="TrustedKeys"/>.</summary>
    /// <remarks>
    /// When signatures are required a custom verifier must implement <see cref="IAuthenticatingManifestVerifier"/>,
    /// or every release it loads is refused.
    /// </remarks>
    public IManifestVerifier? ManifestVerifier { get; init; }

    /// <summary>Retry policy for release loads and chunk downloads.</summary>
    public RetryPolicy Retry { get; init; } = new();

    /// <summary>Parallelism of indexing and local copies.</summary>
    public int MaxConcurrency { get; init; } = Environment.ProcessorCount;

    /// <summary>Concurrent HTTP range requests while downloading chunks; at least 1, default 6.</summary>
    public int MaxConcurrentRequests { get; init; } = 6;

    /// <summary>The channel this client is for (for example <c>prod</c>); recommended.</summary>
    /// <remarks>
    /// A <c>channel.json</c> naming another channel is refused with <see cref="ChannelMismatchException"/>, so a
    /// validly signed file from a channel sharing the key cannot be served here.
    /// </remarks>
    public string? ExpectedChannelId { get; init; }

    /// <summary>The lowest <see cref="ChannelInfo.Sequence"/> accepted from <c>channel.json</c>; null accepts any.</summary>
    /// <remarks>
    /// Protects new installs, which have no recorded sequence yet, from an old signed <c>channel.json</c>: it is refused
    /// with <see cref="ChannelBelowMinimumException"/>. Use a sequence the channel has already published. Sequences are
    /// counted per channel, so <see cref="ExpectedChannelId"/> is required with it. Releases loaded by version
    /// (<see cref="ChunkFerryClient.GetReleaseAsync"/>) are not checked.
    /// </remarks>
    public long? MinimumChannelSequence { get; init; }

    /// <summary>Format plugins used to cut local files so unchanged units are reused.</summary>
    /// <remarks>
    /// Register the plugins the release was built with; a missing one only costs delta efficiency
    /// (<see cref="PatchWarningCodes.FormatNotRegistered"/>).
    /// </remarks>
    public FormatRegistry Formats { get; init; } = FormatRegistry.Empty;

    /// <exception cref="ArgumentException">Signatures are required but no trusted key is configured, or one is null.</exception>
    internal IManifestVerifier ResolveVerifier() =>
        ManifestVerifier ?? (IManifestVerifier?)CreateSignatureVerifier() ?? UnsignedManifestVerifier.Instance;

    /// <exception cref="ArgumentException">Signatures are required but no trusted key is configured, or one is null.</exception>
    internal SignatureManifestVerifier? CreateSignatureVerifier()
    {
        if (!RequireSignature) return null;
        if (TrustedKeys is null || TrustedKeys.Count == 0)
            throw new ArgumentException(
                "RequireSignature is true but no trusted key is configured: every release would be refused.",
                nameof(TrustedKeys));
        return new SignatureManifestVerifier(TrustedKeys);
    }

    /// <summary>Parses trusted keys, each a <c>PUBLIC KEY</c> PEM block or base64 SubjectPublicKeyInfo DER.</summary>
    /// <exception cref="ArgumentException">An entry is not a supported public key.</exception>
    public static TrustedKey[] ParseTrustedKeys(IEnumerable<string> pemOrBase64Spki)
    {
        ArgumentNullException.ThrowIfNull(pemOrBase64Spki);
        var keys = new List<TrustedKey>();
        foreach (var text in pemOrBase64Spki)
        {
            if (string.IsNullOrWhiteSpace(text))
                throw new ArgumentException("A trusted key is empty.", nameof(pemOrBase64Spki));
            if (text.Contains("-----BEGIN", StringComparison.Ordinal))
            {
                keys.Add(TrustedKey.FromPem(text));
                continue;
            }

            if (text.Length > TrustedKey.MaxPemLength)
                throw new ArgumentException($"A trusted key is over {TrustedKey.MaxPemLength} characters.", nameof(pemOrBase64Spki));
            byte[] der;
            try
            {
                der = Convert.FromBase64String(text.Trim());
            }
            catch (FormatException ex)
            {
                throw new ArgumentException("A trusted key is neither a PUBLIC KEY PEM block nor base64 SubjectPublicKeyInfo.",
                    nameof(pemOrBase64Spki), ex);
            }
            keys.Add(TrustedKey.FromSpki(der));
        }
        return [.. keys];
    }
}

/// <summary>
/// Patch progress. <see cref="BytesComplete"/> counts staged bytes from any source; <see cref="BytesDownloaded"/> is
/// compressed wire bytes.
/// </summary>
public sealed class PatchProgress
{
    public PatchPhase Phase { get; init; }
    public int FilesComplete { get; init; }
    public int FilesTotal { get; init; }
    public long BytesComplete { get; init; }
    public long BytesTotal { get; init; }
    public long BytesDownloaded { get; init; }
    public long BytesCopied { get; init; }
    public string? CurrentFile { get; init; }

    /// <summary>Bytes already staged and verified by an interrupted earlier run.</summary>
    public long BytesResumed { get; init; }

    /// <summary>While <see cref="PatchPhase.Indexing"/>: bytes of local files that had to be hashed (cache misses).</summary>
    public long BytesHashed { get; init; }

    /// <summary>Overall completion (0.0 to 1.0).</summary>
    public double OverallPercentage => BytesTotal > 0 ? (double)BytesComplete / BytesTotal : 0;

    /// <summary>Share of completed bytes that came from local copies (0.0 to 1.0).</summary>
    public double LocalReusePercentage => BytesComplete > 0 ? (double)BytesCopied / BytesComplete : 0;
}

/// <summary>Phase of a patch, scan or repair, in the order they run.</summary>
public enum PatchPhase
{
    Recovering,
    Indexing,
    Planning,
    Staging,
    Downloading,
    Verifying,
    Committing,
    Complete,
}

/// <summary>What <see cref="ChunkFerryClient.GetInstalledAsync"/> reads from an install's state.</summary>
public sealed class InstalledRelease
{
    internal InstalledRelease(string version, string? channelId, long? channelSequence, DateTime installedAtUtc,
        bool hasPendingCommit)
    {
        Version = version;
        ChannelId = channelId;
        ChannelSequence = channelSequence;
        InstalledAtUtc = installedAtUtc;
        HasPendingCommit = hasPendingCommit;
    }

    /// <summary>The installed release version.</summary>
    public string Version { get; }

    /// <summary>The channel the install was last updated from through <c>channel.json</c>; null if never.</summary>
    public string? ChannelId { get; }

    /// <summary>The highest <c>channel.json</c> sequence installed from <see cref="ChannelId"/>; null if never.</summary>
    public long? ChannelSequence { get; }

    /// <summary>
    /// A crash left an update half-applied: files may be a mix of two versions until the next patch or repair finishes
    /// it, so do not start the game.
    /// </summary>
    public bool HasPendingCommit { get; }

    /// <summary>When the last successful patch or repair finished (UTC).</summary>
    public DateTime InstalledAtUtc { get; }
}

public readonly record struct VerifyProgress(int FilesVerified, int FilesTotal, int FilesPassed, int FilesFailed, string? CurrentFile)
{
    public double Percentage => FilesTotal > 0 ? (double)FilesVerified / FilesTotal : 0;
}

/// <summary>Verification result of one file.</summary>
public readonly record struct FileStatus(
    string Path,
    long Size,
    FileStatusType Status,
    string? LocalHash,
    string ExpectedHash,
    UpdateStrategy Strategy = UpdateStrategy.Delta);

public enum FileStatusType
{
    UpToDate,
    NeedsUpdate,
    Missing,

    /// <summary>Differs, but its strategy lets the player change it: not a failure, and repair leaves it alone.</summary>
    ModifiedAllowed,

    /// <summary>An unedited <see cref="UpdateStrategy.UpdateIfNotModified"/> file still at its base content: a failure.</summary>
    Outdated,
}

public sealed class VerifyResult
{
    /// <summary>Files whose SHA-256 matches the manifest.</summary>
    public IReadOnlyList<FileStatus> Passed { get; init; } = [];

    /// <summary>Files that differ but whose strategy allows local changes (<see cref="FileStatusType.ModifiedAllowed"/>).</summary>
    public IReadOnlyList<FileStatus> Allowed { get; init; } = [];

    /// <summary><see cref="FileStatusType.Outdated"/> files; they fail verification but are not in <see cref="Failed"/>.</summary>
    public IReadOnlyList<FileStatus> Outdated { get; init; } = [];

    /// <summary>Files that are missing or differ (and are not allowed to).</summary>
    public IReadOnlyList<FileStatus> Failed { get; init; } = [];

    /// <summary>No file is missing, damaged or outdated.</summary>
    public bool Success => Failed.Count == 0 && Outdated.Count == 0;

    public int TotalFiles => Passed.Count + Allowed.Count + Outdated.Count + Failed.Count;
}
