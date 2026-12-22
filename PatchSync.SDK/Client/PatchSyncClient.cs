using System.Security.Cryptography;
using PatchSync.Common.Manifest;
using PatchSync.Common.Release;
using PatchSync.Common.Signing;
using PatchSync.Common.Storage;
using PatchSync.SDK.Commit;
using PatchSync.SDK.Engine;
using PatchSync.SDK.Fetch;
using PatchSync.SDK.Formats;
using PatchSync.SDK.Index;
using PatchSync.SDK.Install;
using PatchSync.SDK.Internal;
using PatchSync.SDK.Net;
using PatchSync.SDK.Planning;
using PatchSync.SDK.Release;
using PatchSync.SDK.Signing;
using PatchSync.SDK.Staging;

namespace PatchSync.SDK.Client;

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
public sealed class PatchSyncClient : IDisposable
{
    private readonly IStorageProvider _storage;
    private readonly PatchClientOptions _options;
    private readonly PatchEngine _engine;
    private readonly IManifestVerifier _verifier;
    private readonly SignatureManifestVerifier? _signatureVerifier;

    /// <summary>Creates a client over <paramref name="storage"/> (rooted at the channel URL), which it disposes.</summary>
    /// <param name="storage">The channel root.</param>
    /// <param name="options">
    /// Trust, retry, concurrency and format plugins. Signatures are required by default, so <see langword="null"/> or
    /// options without <see cref="PatchClientOptions.TrustedKeys"/> throw unless
    /// <see cref="PatchClientOptions.RequireSignature"/> is set to <see langword="false"/>.
    /// </param>
    /// <exception cref="ArgumentException">
    /// Signatures are required (<see cref="PatchClientOptions.RequireSignature"/>, the default) but no trusted key is
    /// configured, or a trusted key is null.
    /// </exception>
    public PatchSyncClient(IStorageProvider storage, PatchClientOptions? options = null)
        : this(storage, options ?? new PatchClientOptions(), engineOptions: null)
    {
    }

    /// <summary>
    /// Tests: an engine with explicit options (fault hook, free-space probe, clock). The client sets
    /// <see cref="PatchEngineOptions.RequireAuthenticatedRelease"/> on them when signatures are required.
    /// </summary>
    /// <exception cref="ArgumentException">
    /// Signatures are required (<see cref="PatchClientOptions.RequireSignature"/> is true) but no trusted key is
    /// configured, or a trusted key is null.
    /// </exception>
    internal PatchSyncClient(IStorageProvider storage, PatchClientOptions options, PatchEngineOptions? engineOptions)
    {
        _storage = storage ?? throw new ArgumentNullException(nameof(storage));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        if (_options.MaxConcurrentRequests < 1)
            throw new ArgumentOutOfRangeException(nameof(options), _options.MaxConcurrentRequests,
                "MaxConcurrentRequests must be at least 1.");
        if (_options.ExpectedChannelId is { } expected && !ChannelParser.IsValidChannelId(expected))
            throw new ArgumentException($"ExpectedChannelId '{expected}' is not a valid channel id.", nameof(options));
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

    /// <summary>
    /// Loads and verifies the release <paramref name="version"/>. Transient failures (5xx, timeouts, truncated
    /// bodies) are retried with <see cref="PatchClientOptions.Retry"/>; an invalid, stale or rejected release is not.
    /// </summary>
    /// <param name="version">The version to load; the manifest must name exactly this version.</param>
    /// <param name="versionPrefix">Provider-relative directory of the release; default <c>versions/{version}/</c>.</param>
    /// <exception cref="InvalidReleaseException">The release is malformed, inconsistent or not <paramref name="version"/>.</exception>
    /// <exception cref="ManifestVerificationException">
    /// The manifest verifier rejected the release; a <see cref="ManifestSignatureException"/> says why a signature
    /// check failed (<see cref="ManifestSignatureException.Reason"/>).
    /// </exception>
    public Task<LoadedRelease> GetReleaseAsync(string version, string? versionPrefix = null, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(version);
        var prefix = versionPrefix ?? ReleaseLayout.VersionPrefix(version);
        return _options.Retry.ExecuteAsync(
            token => ManifestLoader.LoadAsync(_storage, prefix, version, _verifier, token), ct);
    }

    /// <summary>
    /// Reads a small signed file that has no loader of its own, normally <c>channel.json</c>, and checks it against
    /// <c>{path}.sig</c> with <see cref="PatchClientOptions.TrustedKeys"/>. When signatures are not required the bytes are
    /// returned unverified. Transient failures are retried with <see cref="PatchClientOptions.Retry"/>. This is the only
    /// supported way to read <c>channel.json</c> with trust.
    /// </summary>
    /// <remarks>
    /// The check uses <see cref="PatchClientOptions.TrustedKeys"/> only; a custom
    /// <see cref="PatchClientOptions.ManifestVerifier"/> is not consulted. When
    /// <see cref="PatchClientOptions.RequireSignature"/> is false, the bytes are returned
    /// unverified and no <c>.sig</c> is fetched.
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

    /// <summary>
    /// Reads <c>channel.json</c> at the channel root with <see cref="GetVerifiedChannelBytesAsync"/> (so its signature is
    /// checked before it is parsed when signatures are required) and returns what it says.
    /// </summary>
    /// <remarks>
    /// The channel root is the storage provider's root: give the provider the channel URL (for example
    /// <c>https://cdn.example.com/prod/</c>), not the bucket root.
    /// </remarks>
    /// <exception cref="ManifestSignatureException">channel.json's signature is missing, malformed, untrusted or invalid.</exception>
    /// <exception cref="ChannelMismatchException">
    /// <see cref="PatchClientOptions.ExpectedChannelId"/> is set and channel.json names another channel.
    /// </exception>
    /// <exception cref="InvalidReleaseException">
    /// channel.json is over <see cref="MaxChannelFileBytes"/>, is not valid JSON, or misses or has an invalid
    /// <c>channelId</c>, <c>sequence</c>, <c>current.version</c> or <c>current.manifestSha256</c>.
    /// </exception>
    public async Task<ChannelInfo> GetChannelAsync(CancellationToken ct = default)
    {
        var bytes = await GetVerifiedChannelBytesAsync(ChannelFileName, ct).ConfigureAwait(false);
        var channel = ChannelParser.Parse(bytes.Span, ChannelFileName);
        if (_options.ExpectedChannelId is { } expected && !string.Equals(channel.ChannelId, expected, StringComparison.Ordinal))
            throw new ChannelMismatchException(expected, channel.ChannelId);
        return channel;
    }

    /// <summary>
    /// Loads and verifies the channel's current release: <see cref="GetChannelAsync"/>, then
    /// <see cref="GetReleaseAsync"/> of <see cref="ChannelInfo.CurrentVersion"/> from <c>versions/{version}/</c> under
    /// the channel root (the storage provider's root). The manifest's SHA-256 must equal
    /// <see cref="ChannelInfo.CurrentManifestSha256"/>, and the release carries the channel id and sequence, which
    /// <see cref="PatchAsync"/> and <see cref="RepairAsync"/> check against the install.
    /// </summary>
    /// <exception cref="ManifestSignatureException">channel.json or the manifest failed its signature check.</exception>
    /// <exception cref="ChannelMismatchException">channel.json names a channel other than
    /// <see cref="PatchClientOptions.ExpectedChannelId"/>.</exception>
    /// <exception cref="ManifestVerificationException">The manifest verifier rejected the release, or the manifest is not
    /// the one channel.json names (SHA-256 mismatch).</exception>
    /// <exception cref="InvalidReleaseException">channel.json or the release is malformed.</exception>
    public async Task<LoadedRelease> GetCurrentReleaseAsync(CancellationToken ct = default)
    {
        var channel = await GetChannelAsync(ct).ConfigureAwait(false);
        return await GetChannelReleaseAsync(channel, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Loads and verifies the release <paramref name="channel"/> names, as <see cref="GetCurrentReleaseAsync"/> does
    /// after reading channel.json: for a launcher that shows <see cref="GetChannelAsync"/>'s result before patching.
    /// </summary>
    /// <exception cref="ManifestSignatureException">The manifest failed its signature check.</exception>
    /// <exception cref="ManifestVerificationException">The manifest verifier rejected the release, or the manifest is not
    /// the one channel.json names (SHA-256 mismatch).</exception>
    /// <exception cref="InvalidReleaseException">The release is malformed.</exception>
    public async Task<LoadedRelease> GetChannelReleaseAsync(ChannelInfo channel, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(channel);
        var release = await GetReleaseAsync(channel.CurrentVersion, ct: ct).ConfigureAwait(false);
        if (!string.Equals(release.ManifestSha256, channel.CurrentManifestSha256, StringComparison.OrdinalIgnoreCase))
            throw new ManifestVerificationException(
                $"The manifest of {channel.CurrentVersion} has SHA-256 {release.ManifestSha256}, but channel.json names " +
                $"{channel.CurrentManifestSha256}.");
        return release with { ChannelId = channel.ChannelId, ChannelSequence = channel.Sequence };
    }

    /// <summary>
    /// What <paramref name="installRoot"/> was last patched or repaired to, from its <c>.patchsync/state.json</c>; null
    /// when nothing is installed or the state is unreadable. Read-only: takes no lock and writes nothing, so it may race
    /// a running patch.
    /// </summary>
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
            DateTime.SpecifyKind(state.UpdatedUtc.Value, DateTimeKind.Utc));
    }

    /// <summary>
    /// Brings <paramref name="installRoot"/> to <paramref name="release"/>: finishes an interrupted commit, indexes local
    /// files, downloads only the chunks no local file provides, verifies every staged file, then commits through a
    /// crash-safe journal.
    /// </summary>
    /// <remarks>
    /// A missing <paramref name="installRoot"/> is created (a fresh install). Cancellation and failures before the
    /// commit behave like a crash: nothing is committed, staging is kept, and the next run resumes from its verified
    /// data. Progress callbacks run synchronously on the client's worker threads, possibly several at once.
    /// </remarks>
    /// <exception cref="ManifestSignatureException">Signatures are required and <paramref name="release"/> is not
    /// authenticated; nothing was touched.</exception>
    /// <exception cref="StaleChannelException">The release comes from an older channel.json (lower sequence) of the
    /// channel the install was last updated from; nothing was touched.</exception>
    /// <exception cref="InstallLockedException">Another operation holds the install lock; nothing was touched.</exception>
    /// <exception cref="InsufficientDiskSpaceException">Not enough space to stage; thrown before any download.</exception>
    /// <exception cref="InstallPathConflictException">A target path is blocked by an existing file or directory.</exception>
    /// <exception cref="InstallFilesInUseException">Files to replace or delete are open elsewhere (the game is running);
    /// nothing was changed and staging is kept.</exception>
    /// <exception cref="PendingCommitException">A commit could not be finished because of an I/O error; the journal is
    /// kept and the next run finishes it.</exception>
    /// <exception cref="PatchDownloadException">Some chunks could not be downloaded after all retries; staging is kept.</exception>
    /// <exception cref="PatchVerificationException">A staged file failed its SHA-256 check twice; nothing was committed.</exception>
    /// <exception cref="OperationCanceledException">Cancelled before the commit started; staging is kept.</exception>
    public Task<PatchResult> PatchAsync(string installRoot, LoadedRelease release,
        IProgress<PatchProgress>? progress = null, CancellationToken ct = default)
    {
        EnsureAllowed(release);
        return _engine.PatchAsync(installRoot, release, MapProgress(progress), ct);
    }

    /// <summary>
    /// What <see cref="PatchAsync"/> would do now, computed by the same index → plan. Holds the install lock (so it
    /// fails with <see cref="InstallLockedException"/> while a patch runs) and completes a pending commit first
    /// (<see cref="ScanReport.RecoveredInterruptedCommit"/>). Apart from that it writes nothing: staging, the install
    /// state and the chunk cache are left as they are, so an interrupted run's staging survives a scan of any release.
    /// </summary>
    /// <remarks>
    /// The estimates assume a fault-free run: no retried or refetched requests, no local copy that fails its re-hash
    /// (it would be downloaded instead), and a CDN that honours multi-range requests exactly as the storage provider
    /// declares (<see cref="IStorageProvider.SupportsMultiRange"/>); a multi-range fallback to single ranges costs
    /// more requests. Under those assumptions <see cref="PlanSummary.WireBytes"/> and
    /// <see cref="PlanSummary.RequestCount"/> are exactly what the following patch downloads.
    /// </remarks>
    /// <exception cref="InstallLockedException">Another operation holds the install lock; nothing was touched.</exception>
    /// <exception cref="InstallPathConflictException">A pending commit is blocked by a path in the install.</exception>
    /// <exception cref="PendingCommitException">A pending commit could not be finished (a file is in use).</exception>
    /// <exception cref="DirectoryNotFoundException">The install root does not exist (it is not created).</exception>
    public async Task<ScanReport> ScanAsync(string installRoot, LoadedRelease release,
        IProgress<PatchProgress>? progress = null, CancellationToken ct = default)
    {
        EnsureAllowed(release);
        var outcome = await _engine.ScanAsync(installRoot, release, MapProgress(progress), ct).ConfigureAwait(false);
        return new ScanReport(outcome.Plan.Summary, outcome.Plan.Decisions, outcome.FreeSpaceBytes,
            outcome.RecoveredInterruptedCommit, outcome.Warnings);
    }

    /// <summary>
    /// Restores every managed file to <paramref name="release"/> and leaves unmanaged files untouched: every managed
    /// file is re-hashed in full (the chunk cache is not trusted),
    /// only files that differ are downloaded and replaced, and player-owned files are kept unless
    /// <see cref="RepairOptions.RestoreModified"/>.
    /// </summary>
    /// <exception cref="StaleChannelException">The release comes from an older channel.json (lower sequence) of the
    /// channel the install was last updated from; nothing was touched.</exception>
    public Task<RepairResult> RepairAsync(string installRoot, LoadedRelease release, RepairOptions? options = null,
        IProgress<PatchProgress>? progress = null, CancellationToken ct = default)
    {
        EnsureAllowed(release);
        return _engine.RepairAsync(installRoot, release, options, MapProgress(progress), ct);
    }

    /// <summary>The authenticated-release guard; runs before any lock, replay or disk access.</summary>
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

    /// <summary>
    /// Hashes every non-Delete file of the release in full (the chunk cache is bypassed) and compares it with the
    /// manifest. Files the player may change are not failures when they differ: a present
    /// <see cref="UpdateStrategy.CreateOnly"/> file and an edited <see cref="UpdateStrategy.UpdateIfNotModified"/> file are
    /// reported in <see cref="VerifyResult.Allowed"/> as <see cref="FileStatusType.ModifiedAllowed"/> (a patch would
    /// not overwrite them either). An <see cref="UpdateStrategy.UpdateIfNotModified"/> file that still equals its base
    /// hash (the hash the install state recorded for it, else the manifest's <see cref="ReleaseFile.BaseHash"/>) was not
    /// edited, just not updated: it is <see cref="FileStatusType.Outdated"/> in <see cref="VerifyResult.Outdated"/>, which
    /// fails verification (a patch or repair replaces it). A missing file is always a failure; a file that is a symlink
    /// or junction, or lies under one, is reported missing without being opened.
    /// </summary>
    /// <remarks>
    /// Holds the install lock for the whole run, and is read-only: a pending commit (a journal left by an interrupted
    /// update) is not replayed; the install is mid-update, so verification is refused until a patch or repair finishes it.
    /// </remarks>
    /// <exception cref="InstallLockedException">Another operation holds the install lock; nothing was read.</exception>
    /// <exception cref="PendingCommitException">An update is half-applied (a commit journal is pending); nothing was read.</exception>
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
            // A link (or a path under one) is never opened: what it points at may be outside the install, and a patch
            // replaces it, so it is reported as missing.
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

    /// <summary>
    /// Whether <paramref name="localHash"/> is the file's base: the hash the install state recorded, else the manifest's
    /// <see cref="ReleaseFile.BaseHash"/> (the planner's rule, so a file found here is one a patch would update).
    /// </summary>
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

/// <summary>
/// Result of <see cref="PatchSyncClient.ScanAsync"/>: the numbers of the plan the next patch would execute.
/// </summary>
/// <param name="Summary">
/// The plan's summary. <see cref="PlanSummary.WireBytes"/>/<see cref="PlanSummary.RequestCount"/> are for the storage
/// provider's host mode and assume a fault-free run (see <see cref="PatchSyncClient.ScanAsync"/>).
/// <see cref="PlanSummary.StagingBytesRequired"/> is Σ staged file sizes, an upper bound of what staging allocates.
/// </param>
/// <param name="Files">Manifest path → decision, for every file of the release.</param>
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

    /// <summary>
    /// Free space the patch needs at most: <see cref="PlanSummary.StagingBytesRequired"/> + the 64 MiB preflight
    /// margin, or 0 when nothing is staged. The preflight itself subtracts what
    /// an interrupted run already allocated, so it may ask for less.
    /// </summary>
    public long FreeSpaceRequiredBytes => Summary.FilesToUpdate > 0 ? Summary.StagingBytesRequired + DiskSpace.SafetyMargin : 0;

    /// <summary><see cref="FreeSpaceBytes"/> covers <see cref="FreeSpaceRequiredBytes"/>.</summary>
    public bool HasEnoughFreeSpace => FreeSpaceBytes >= FreeSpaceRequiredBytes;
}

/// <summary>Options for <see cref="PatchSyncClient"/>.</summary>
public sealed class PatchClientOptions
{
    /// <summary>
    /// Public keys trusted to sign releases and <c>channel.json</c> (see <see cref="ParseTrustedKeys"/>). Required while
    /// <see cref="RequireSignature"/> is true.
    /// </summary>
    public IReadOnlyList<TrustedKey> TrustedKeys { get; init; } = [];

    /// <summary>
    /// Whether releases and <c>channel.json</c> must be signed by a <see cref="TrustedKeys"/> key. Defaults to
    /// <see langword="true"/>: with no trusted key the client constructor throws, so a launcher fails closed.
    /// <see langword="false"/> is the explicit opt-out for unsigned (development) channels and skips verification
    /// entirely, even when keys are configured.
    /// </summary>
    public bool RequireSignature { get; init; } = true;

    /// <summary>
    /// Checks <c>manifest.json</c> before it is parsed. <see langword="null"/> (default) resolves from the keys: signature
    /// verification when <see cref="RequireSignature"/>, else <see cref="UnsignedManifestVerifier"/>. An explicit verifier
    /// is used as given; when signatures are required it must implement <see cref="IAuthenticatingManifestVerifier"/>,
    /// or every release it loads is refused when patched, scanned, repaired or verified.
    /// </summary>
    public IManifestVerifier? ManifestVerifier { get; init; }

    /// <summary>Retry policy for the release load and for chunk downloads (the fetcher is its single owner while patching).</summary>
    public RetryPolicy Retry { get; init; } = new();

    /// <summary>Parallelism of indexing and local copies.</summary>
    public int MaxConcurrency { get; init; } = Environment.ProcessorCount;

    /// <summary>Concurrent HTTP range requests while downloading chunks; at least 1, default 6.</summary>
    public int MaxConcurrentRequests { get; init; } = 6;

    /// <summary>
    /// The channel this client is for (for example <c>prod</c>). When set, a <c>channel.json</c> naming another channel
    /// is refused with <see cref="ChannelMismatchException"/>, so a validly signed file from another channel that
    /// shares the key cannot be served here. Recommended.
    /// </summary>
    public string? ExpectedChannelId { get; init; }

    /// <summary>
    /// Format plugins the client cuts local format files with, so their unchanged units are reused. Register the same
    /// plugins the release was built with; a missing one only costs delta efficiency (warning
    /// <see cref="PatchWarningCodes.FormatNotRegistered"/>).
    /// </summary>
    public FormatRegistry Formats { get; init; } = FormatRegistry.Empty;

    /// <summary>
    /// The verifier <see cref="PatchSyncClient.GetReleaseAsync"/> uses: <see cref="ManifestVerifier"/> when set, else
    /// signature verification over <see cref="TrustedKeys"/> when <see cref="RequireSignature"/>, else
    /// <see cref="UnsignedManifestVerifier.Instance"/>.
    /// </summary>
    /// <exception cref="ArgumentException">Signatures are required but no trusted key is configured, or one is null.</exception>
    internal IManifestVerifier ResolveVerifier() =>
        ManifestVerifier ?? (IManifestVerifier?)CreateSignatureVerifier() ?? UnsignedManifestVerifier.Instance;

    /// <summary>A signature verifier over <see cref="TrustedKeys"/> when <see cref="RequireSignature"/>, else null.</summary>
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

    /// <summary>
    /// Parses trusted keys, each a <c>PUBLIC KEY</c> PEM block or the base64 of SubjectPublicKeyInfo DER.
    /// </summary>
    /// <exception cref="ArgumentException">An entry is not a supported public key (wrong curve or type, bad PEM or base64).</exception>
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
/// Patch progress. <see cref="BytesComplete"/> of <see cref="BytesTotal"/> counts staged bytes (resumed, copied from
/// local files, written from downloads); <see cref="BytesDownloaded"/> is the compressed size of the chunks downloaded
/// so far and <see cref="BytesCopied"/> the bytes copied from local files.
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

/// <summary>What <see cref="PatchSyncClient.GetInstalledAsync"/> reads from an install's state.</summary>
public sealed class InstalledRelease
{
    internal InstalledRelease(string version, string? channelId, long? channelSequence, DateTime installedAtUtc)
    {
        Version = version;
        ChannelId = channelId;
        ChannelSequence = channelSequence;
        InstalledAtUtc = installedAtUtc;
    }

    /// <summary>The installed release version.</summary>
    public string Version { get; }

    /// <summary>The channel the install was last updated from through <c>channel.json</c>; null if never.</summary>
    public string? ChannelId { get; }

    /// <summary>The highest <c>channel.json</c> sequence installed from <see cref="ChannelId"/>; null if never.</summary>
    public long? ChannelSequence { get; }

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

    /// <summary>
    /// Differs from the release, but its strategy lets the player change it (<see cref="UpdateStrategy.CreateOnly"/>,
    /// <see cref="UpdateStrategy.UpdateIfNotModified"/>): not a failure, and a repair leaves it alone.
    /// </summary>
    ModifiedAllowed,

    /// <summary>
    /// An <see cref="UpdateStrategy.UpdateIfNotModified"/> file that still has its base content: the player did not edit
    /// it, it was just not updated to this release. A failure (a patch or repair replaces it).
    /// </summary>
    Outdated,
}

public sealed class VerifyResult
{
    /// <summary>Files whose SHA-256 matches the manifest.</summary>
    public IReadOnlyList<FileStatus> Passed { get; init; } = [];

    /// <summary>Files that differ but whose strategy allows local changes (<see cref="FileStatusType.ModifiedAllowed"/>).</summary>
    public IReadOnlyList<FileStatus> Allowed { get; init; } = [];

    /// <summary>
    /// <see cref="UpdateStrategy.UpdateIfNotModified"/> files still at their base hash, not this release's
    /// (<see cref="FileStatusType.Outdated"/>). They fail verification but are not in <see cref="Failed"/>.
    /// </summary>
    public IReadOnlyList<FileStatus> Outdated { get; init; } = [];

    /// <summary>Files that are missing or differ (and are not allowed to).</summary>
    public IReadOnlyList<FileStatus> Failed { get; init; } = [];

    /// <summary>No file is missing, damaged or outdated.</summary>
    public bool Success => Failed.Count == 0 && Outdated.Count == 0;

    public int TotalFiles => Passed.Count + Allowed.Count + Outdated.Count + Failed.Count;
}
