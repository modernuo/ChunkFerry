using System.Net;
using ChunkFerry.CLI.Cdn;
using ChunkFerry.CLI.Signing;
using ChunkFerry.Common.Manifest;
using ChunkFerry.Common.Release;
using ChunkFerry.Common.Signing;
using ChunkFerry.Common.Storage;
using ChunkFerry.SDK.Client;
using ChunkFerry.SDK.Commit;
using ChunkFerry.SDK.Engine;
using ChunkFerry.SDK.Install;
using ChunkFerry.SDK.Net;
using ChunkFerry.SDK.Planning;
using ChunkFerry.SDK.Release;
using ChunkFerry.SDK.Staging;
using ChunkFerry.SDK.Storage;

namespace ChunkFerry.CLI.Services;

/// <summary>
/// The player tools over <see cref="ChunkFerryClient"/>: load the release (verified against the request's trusted keys),
/// then patch, repair, scan or verify the install. Never prints; every failure is a <see cref="ServiceError"/> with a
/// stable code (see <see cref="MapFailure"/>).
/// </summary>
/// <param name="retry">Retry policy for channel.json, the release load and chunk downloads; default 5 attempts.</param>
public sealed class PlayerToolsService(RetryPolicy? retry = null) : IPlayerToolsService
{
    private readonly RetryPolicy _retry = retry ?? new RetryPolicy();

    public Task<ServiceResult<PatchOutcome>> PatchAsync(PlayerRequest r, IProgress<OwnerEvent>? p, CancellationToken ct) =>
        RunAsync<PatchOutcome>("patch", r, p, installMustExist: false, async (s, release) =>
        {
            // Only once a release loaded: a bad URL or version must not leave an empty install directory behind.
            if (!Directory.Exists(s.InstallRoot))
            {
                p?.Report(new OwnerNotice("patch", $"Creating directory: {s.InstallRoot}", Warning: false));
                Directory.CreateDirectory(s.InstallRoot);
            }

            var result = await s.Client.PatchAsync(s.InstallRoot, release, Forward("patch", p), ct).ConfigureAwait(false);
            s.AddWarnings(result.Warnings);
            return s.Success(ToOutcome(release, s.TrustedKeyIds, result));
        }, ct);

    public Task<ServiceResult<RepairOutcome>> RepairAsync(PlayerRequest r, IProgress<OwnerEvent>? p, CancellationToken ct) =>
        RunAsync<RepairOutcome>("repair", r, p, installMustExist: true, async (s, release) =>
        {
            var result = await s.Client.RepairAsync(s.InstallRoot, release,
                new RepairOptions { RestoreModified = r.RestoreModified }, Forward("repair", p), ct).ConfigureAwait(false);
            s.AddWarnings(result.Patch.Warnings);
            var kept = result.Kept.Select(path => new KeptFile(path, result.Patch.Decisions.GetValueOrDefault(path))).ToList();
            return s.Success(new RepairOutcome(ToOutcome(release, s.TrustedKeyIds, result.Patch), result.FilesVerified,
                result.Repaired, kept, result.Deleted, r.RestoreModified));
        }, ct);

    public Task<ServiceResult<ScanOutcome>> ScanAsync(PlayerRequest r, bool failIfOutdated, CancellationToken ct) =>
        RunAsync<ScanOutcome>("scan", r, null, installMustExist: true, async (s, release) =>
        {
            var report = await s.Client.ScanAsync(s.InstallRoot, release, progress: null, ct).ConfigureAwait(false);
            s.AddWarnings(report.Warnings);
            var sizes = release.Manifest.Files.ToDictionary(f => f.Path, f => f.Size, StringComparer.Ordinal);
            var changes = report.Files
                .Where(kv => kv.Value != FileDecision.UpToDate)
                .Select(kv => new ScanChange(kv.Key, sizes.GetValueOrDefault(kv.Key), kv.Value))
                .OrderByDescending(c => c.Size)
                .ThenBy(c => c.Path, StringComparer.Ordinal)
                .ToList();
            var sum = report.Summary;
            var outcome = new ScanOutcome(release.Manifest.Version, s.TrustedKeyIds, report.IsUpToDate, sum.FilesUpToDate,
                sum.FilesToUpdate, sum.FilesToDelete, sum.FilesSkipped, sum.WireBytes, sum.RequestCount, sum.BytesFromLocal,
                sum.BytesAlreadyStaged, sum.StagingBytesRequired, report.FreeSpaceBytes, report.FreeSpaceRequiredBytes,
                report.RecoveredInterruptedCommit, changes);
            if (!failIfOutdated || report.IsUpToDate) return s.Success(outcome);
            return s.FailWithData(outcome, ExitCodes.UpdatesPending, "scan.updatesPending",
                $"The install is not up to date with {outcome.Version}: {sum.FilesToUpdate} file(s) to update, {sum.FilesToDelete} to delete.",
                "Run patch to apply the update.");
        }, ct);

    public Task<ServiceResult<VerifyOutcome>> VerifyAsync(PlayerRequest r, CancellationToken ct) =>
        RunAsync<VerifyOutcome>("verify", r, null, installMustExist: true, async (s, release) =>
        {
            var result = await s.Client.VerifyAsync(s.InstallRoot, release, progress: null, ct).ConfigureAwait(false);
            var outcome = new VerifyOutcome(release.Manifest.Version, s.TrustedKeyIds, result.TotalFiles, result.Passed.Count,
                result.Allowed.Select(ToVerifyFile).ToList(), result.Outdated.Select(ToVerifyFile).ToList(),
                result.Failed.Select(ToVerifyFile).ToList());
            if (result.Success) return s.Success(outcome);
            var missing = result.Failed.Count(f => f.Status == FileStatusType.Missing);
            return s.FailWithData(outcome, ExitCodes.IntegrityMismatch, "verify.mismatch",
                $"{result.Failed.Count + result.Outdated.Count} file(s) do not match {outcome.Version}: {missing} missing, " +
                $"{result.Failed.Count - missing} damaged, {result.Outdated.Count} outdated.",
                "Run repair to restore them.");
        }, ct);

    #region session

    /// <summary>
    /// Validates the request, builds the client (the trust flags through <see cref="CliTrust.Build"/>, the single place
    /// client options are made), loads the release and runs <paramref name="action"/>; any exception becomes a coded result.
    /// </summary>
    private async Task<ServiceResult<T>> RunAsync<T>(string operation, PlayerRequest r, IProgress<OwnerEvent>? p,
        bool installMustExist, Func<Session<T>, LoadedRelease, Task<ServiceResult<T>>> action, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(r);
        if (string.IsNullOrWhiteSpace(r.Url))
            return ServiceResult<T>.Fail(ExitCodes.Usage, "url.missing", "No channel URL given.", "Pass --url <channel root>.");
        if (string.IsNullOrWhiteSpace(r.InstallPath))
            return ServiceResult<T>.Fail(ExitCodes.Usage, "install.missing", "No install folder given.", "Pass --install <folder>.");

        string installRoot;
        try
        {
            installRoot = Path.GetFullPath(r.InstallPath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return ServiceResult<T>.Fail(ExitCodes.Usage, "install.invalid", $"Invalid install folder '{r.InstallPath}': {ex.Message}");
        }

        var keyFiles = r.TrustedKeyFiles ?? [];
        if (keyFiles.Count == 0 && !r.AllowUnsigned)
            return ServiceResult<T>.Fail(ExitCodes.NotConfigured, "trust.keyRequired",
                "No --trusted-key given: the release cannot be verified as coming from its publisher.",
                "Pass --trusted-key <file>.pub.pem (keygen and init --quickstart write it), or --allow-unsigned for an unsigned development channel.");
        if (r.ExpectedChannelId is { } expectedChannel && !IsValidChannelId(expectedChannel))
            return ServiceResult<T>.Fail(ExitCodes.Usage, "channel.idInvalid",
                $"Invalid --channel-id '{expectedChannel}': use the channel's id, such as prod.");

        // Repair, scan and verify never create an install: a mistyped path must not download a whole client.
        if (installMustExist && !Directory.Exists(installRoot))
        {
            return ServiceResult<T>.Fail(ExitCodes.Usage, "install.notFound", $"Installation not found: {installRoot}",
                operation == "repair" ? "Repair fixes an existing install; use patch to install." : "Check --install.");
        }

        PatchClientOptions options;
        try
        {
            options = CliTrust.Build(keyFiles, r.AllowUnsigned, _retry, r.ExpectedChannelId);
        }
        catch (ArgumentException ex)
        {
            return ServiceResult<T>.Fail(ExitCodes.NotConfigured, "trust.keyInvalid", ex.Message,
                "--trusted-key takes an ECDSA P-256 public key file (PEM or DER), such as the .pub.pem keygen writes.");
        }

        var (storage, urlError) = OpenStorage(r.Url, r.MultiRange);
        if (storage is null) return ServiceResult<T>.Fail(ExitCodes.Usage, "url.invalid", urlError!,
            "--url takes an http(s) channel root, a file:// URI or an existing folder.");

        var session = new Session<T>(installRoot);
        if (!options.RequireSignature)
            session.Warnings.Add(new ServiceWarning("trust.unverified",
                "--allow-unsigned: release signatures are NOT checked. Use for development only."));

        try
        {
            using var client = CreateClient(storage, options);
            session.Client = client;
            var release = await LoadReleaseAsync(operation, client, options, r.Version, installRoot, p, ct).ConfigureAwait(false);
            if (options.RequireSignature) session.TrustedKeyIds = options.TrustedKeys.Select(k => k.KeyId).ToList();
            return await action(session, release).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            var (exitCode, error) = MapFailure(ex, operation, ct);
            return new ServiceResult<T>(false, exitCode, default, error, session.Warnings);
        }
    }

    /// <summary>The SDK's channel id rule: 1 to 128 printable ASCII characters, no space or path separator.</summary>
    private static bool IsValidChannelId(string id) =>
        id.Length is > 0 and <= 128 && id.All(c => c is > ' ' and <= '~' and not ('/' or '\\'));

    private static ChunkFerryClient CreateClient(IStorageProvider storage, PatchClientOptions options)
    {
        try
        {
            return new ChunkFerryClient(storage, options);
        }
        catch
        {
            (storage as IDisposable)?.Dispose();
            throw;
        }
    }

    /// <summary>
    /// The channel root as storage: an http(s) URL, a <c>file://</c> URI or an existing folder. Returns the error
    /// message instead when it is none of these.
    /// </summary>
    internal static (IStorageProvider? Storage, string? Error) OpenStorage(string url, bool multiRange)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            if (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
                return (new HttpStorageProvider(uri, multiRange), null);
            if (uri.IsFile)
            {
                return Directory.Exists(uri.LocalPath)
                    ? (new LocalStorageProvider(uri.LocalPath), null)
                    : (null, $"Channel folder not found: {uri.LocalPath}");
            }
        }
        else if (Directory.Exists(url))
        {
            return (new LocalStorageProvider(url), null);
        }

        return (null, $"Invalid URL: {url}");
    }

    /// <summary>
    /// Resolves the version (explicit or channel.json) and loads the release. When signatures are required, channel.json
    /// and manifest.json.zst are both verified; on a signature failure both are fetched once more (a publish uploads each
    /// file and its .sig separately) before the failure is reported.
    /// </summary>
    private async Task<LoadedRelease> LoadReleaseAsync(string operation, ChunkFerryClient client,
        PatchClientOptions options, string? version, string installRoot, IProgress<OwnerEvent>? p, CancellationToken ct)
    {
        try
        {
            return await LoadOnceAsync(client, version, installRoot, ct).ConfigureAwait(false);
        }
        catch (ManifestSignatureException ex)
        {
            var file = ex.SignedPath is { } signed ? Path.GetFileName(signed) : "the release";
            p?.Report(new OwnerNotice(operation,
                $"Signature check of {file} failed ({ex.Reason}); fetching again in case a publish is in progress...", Warning: true));
            await options.Retry.Delay(options.Retry.GetDelay(1, null), ct).ConfigureAwait(false);
            return await LoadOnceAsync(client, version, installRoot, ct).ConfigureAwait(false);
        }
    }

    private static async Task<LoadedRelease> LoadOnceAsync(ChunkFerryClient client, string? version, string installRoot, CancellationToken ct)
    {
        if (version is not null)
            return await client.GetReleaseAsync(ReleaseVersionResolver.Validate(version), ct: ct).ConfigureAwait(false);
        // Through channel.json, so the release carries the channel id and sequence the replay guard checks.
        var channel = await ReleaseVersionResolver.ReadChannelAsync(client, ct).ConfigureAwait(false);
        return await client.GetChannelUpdateAsync(channel, installRoot, ct).ConfigureAwait(false);
    }

    private sealed class Session<T>(string installRoot)
    {
        public string InstallRoot { get; } = installRoot;
        public ChunkFerryClient Client { get; set; } = null!;
        public IReadOnlyList<string> TrustedKeyIds { get; set; } = [];
        public List<ServiceWarning> Warnings { get; } = [];

        /// <summary>SDK warnings; one without a code gets <c>patch.warning</c>.</summary>
        public void AddWarnings(IEnumerable<PatchWarning> warnings) =>
            Warnings.AddRange(warnings.Select(w =>
                new ServiceWarning(w.Code ?? "patch.warning", w.Message, string.IsNullOrEmpty(w.Path) ? null : w.Path)));

        public ServiceResult<T> Success(T data) => ServiceResult<T>.Success(data, [.. Warnings]);

        /// <summary>A failure that still carries the data (verify's mismatches, scan's pending updates).</summary>
        public ServiceResult<T> FailWithData(T data, int exitCode, string code, string message, string? hint) =>
            new(false, exitCode, data, new ServiceError(code, message, hint), Warnings);
    }

    #endregion

    #region outcomes

    private static PatchOutcome ToOutcome(LoadedRelease release, IReadOnlyList<string> trustedKeyIds, PatchResult result) =>
        new(release.Manifest.Version, trustedKeyIds, result.Message, result.FilesCommitted, result.FilesDeleted,
            result.BytesDownloaded, result.BytesFromLocal, result.BytesResumed, result.Summary.RequestCount,
            Math.Round(result.ElapsedTime.TotalSeconds, 3));

    private static VerifyFile ToVerifyFile(FileStatus f) => new(f.Path, f.Status, f.Strategy, f.ExpectedHash, f.LocalHash);

    /// <summary>
    /// Engine progress as <see cref="OwnerProgress"/>: files while indexing and verifying, bytes otherwise. Reported on
    /// every phase change and then at most once per percent (the engine reports from worker threads, per chunk).
    /// </summary>
    private static IProgress<PatchProgress>? Forward(string operation, IProgress<OwnerEvent>? target) =>
        target is null ? null : new PatchProgressAdapter(operation, target);

    private sealed class PatchProgressAdapter(string operation, IProgress<OwnerEvent> target) : IProgress<PatchProgress>
    {
        private readonly Lock _lock = new();
        private PatchPhase? _phase;
        private long _bucket = -1;

        public void Report(PatchProgress v)
        {
            var files = v.Phase is PatchPhase.Indexing or PatchPhase.Verifying;
            long done = files ? v.FilesComplete : v.BytesComplete;
            long total = files ? v.FilesTotal : v.BytesTotal;
            var bucket = total > 0 ? done * 100 / total : 0;
            lock (_lock)
            {
                if (_phase == v.Phase && bucket == _bucket) return;
                _phase = v.Phase;
                _bucket = bucket;
                target.Report(new OwnerProgress(operation, v.Phase.ToString().ToLowerInvariant(), done, total, v.CurrentFile));
            }
        }
    }

    #endregion

    #region failures

    /// <summary>
    /// The exit code and coded error for a failed player operation. Every exception the SDK client and the version
    /// resolver throw has a code; anything else is <c>{operation}.failed</c>, exit 1.
    /// </summary>
    internal static (int ExitCode, ServiceError Error) MapFailure(Exception ex, string operation, CancellationToken ct)
    {
        const string nothingChanged = "Nothing was changed.";
        const string resume = "Nothing was committed; run again to resume.";
        return ex switch
        {
            OperationCanceledException when ct.IsCancellationRequested =>
                (ExitCodes.Cancelled, new ServiceError("cancelled", "Cancelled.", resume)),
            InstallLockedException =>
                (ExitCodes.Failure, new ServiceError("install.locked",
                    "Another ChunkFerry operation (a launcher or the CLI) is using this install.", "Close it and try again.")),
            InstallFilesInUseException u =>
                (ExitCodes.Failure, new ServiceError("install.filesInUse",
                    $"These files are open in another program (is the game running?): {string.Join(", ", u.Paths)}.",
                    "Close it and run again; nothing was changed, and the downloaded data is kept.")),
            PatchIncompleteException i =>
                (ExitCodes.Failure, new ServiceError("install.incomplete", i.Message,
                    "Run patch or repair again before starting the game.")),
            PendingCommitException { InnerException: null } p =>
                (ExitCodes.Failure, new ServiceError("install.pendingCommit", p.Message,
                    "Run patch or repair to finish the interrupted update.")),
            PendingCommitException p =>
                (ExitCodes.Failure, new ServiceError("install.pendingCommit",
                    $"An update is half-applied and could not be finished: {p.InnerException!.Message}",
                    "Close the game (or anything else using the install) and run again to finish it.")),
            InstallPathConflictException { DuringCommit: true } c =>
                (ExitCodes.Failure, new ServiceError("install.pathConflict", $"{c.Message} An update is half-applied.",
                    $"Remove or rename '{c.Existing}' and run again to finish it.")),
            InstallPathConflictException c =>
                (ExitCodes.Failure, new ServiceError("install.pathConflict", c.Message,
                    $"Remove or rename '{c.Existing}' and run again; nothing else was changed.")),
            InsufficientDiskSpaceException d =>
                (ExitCodes.Failure, new ServiceError("install.diskFull",
                    $"Not enough disk space: {FormatBytes(d.Required)} needed, {FormatBytes(d.Available)} available. Nothing was downloaded.",
                    "Free some space and run again.")),
            UnsafeCommitJournalException j =>
                (ExitCodes.Failure, new ServiceError("install.unsafeJournal", j.Message)),
            UnsafeInstallPathException i =>
                (ExitCodes.Failure, new ServiceError("install.unsafePath", i.Message)),
            PatchVerificationException v =>
                (ExitCodes.VerificationFailed, new ServiceError("patch.verificationFailed",
                    $"'{v.Path}' did not match its SHA-256 even after downloading it again. Nothing was committed.",
                    "The release on the CDN may be damaged.")),
            ChunkIntegrityException c =>
                (ExitCodes.VerificationFailed, new ServiceError("release.chunkCorrupt", $"{c.Message} Nothing was committed.",
                    "The release on the CDN may be damaged.")),
            PatchDownloadException d =>
                (ExitCodes.Network, new ServiceError("network.downloadFailed", $"{d.Message} {resume}")),
            ManifestSignatureException s =>
                (ExitCodes.VerificationFailed, DescribeSignatureFailure(s, nothingChanged)),
            ChannelMismatchException c =>
                (ExitCodes.VerificationFailed, new ServiceError("channel.mismatch", $"{c.Message} {nothingChanged}",
                    "Check --url and --channel-id: the URL serves another channel's channel.json.")),
            StaleChannelException s =>
                (ExitCodes.VerificationFailed, new ServiceError("channel.replayed", $"{s.Message} {nothingChanged}",
                    "The CDN is serving an older channel.json than this install already used. Purge channel.json from the CDN cache.")),
            InstallFollowsChannelException f =>
                (ExitCodes.VerificationFailed, new ServiceError("channel.versionRefused", $"{f.Message} {nothingChanged}",
                    "Run again without --version to update from the channel, or use an empty folder to install this version.")),
            ClientTooOldException t =>
                (ExitCodes.Failure, new ServiceError("client.tooOld", $"{t.Message} {nothingChanged}",
                    "Update chunkferry (or the launcher built on it) and run again.")),
            ManifestVerificationException m =>
                (ExitCodes.VerificationFailed, new ServiceError("release.rejected",
                    $"The release manifest failed verification: {m.Message}", nothingChanged)),
            InvalidReleaseException i =>
                (ExitCodes.VerificationFailed, new ServiceError("release.invalid", i.Message, nothingChanged)),
            UnsafeManifestPathException u =>
                (ExitCodes.VerificationFailed, new ServiceError("release.unsafePath", u.Message, nothingChanged)),
            ReleaseVersionException { Failure: ReleaseVersionFailure.InvalidVersion } v =>
                (ExitCodes.Usage, new ServiceError("release.versionInvalid", v.Message)),
            ReleaseVersionException { Failure: ReleaseVersionFailure.ChannelNotFound } v =>
                (ExitCodes.Failure, new ServiceError("release.notFound", v.Message)),
            ReleaseVersionException v =>
                (ExitCodes.VerificationFailed, new ServiceError("release.channelInvalid", v.Message)),
            HttpRequestException { StatusCode: HttpStatusCode.NotFound } h =>
                (ExitCodes.Failure, new ServiceError("release.notFound", $"{h.Message} The CDN has no such release or file.",
                    "Check --url (the channel root) and --version.")),
            FileNotFoundException f =>
                (ExitCodes.Failure, new ServiceError("release.notFound", $"{f.Message} The channel has no such release or file.",
                    "Check --url (the channel root) and --version.")),
            HttpRequestException h =>
                (ExitCodes.Network, new ServiceError("network.failed", $"{h.Message} (after retries)", "Check the connection and run again.")),
            RangeNotSatisfiedException r =>
                (ExitCodes.Network, new ServiceError("network.cdnError", $"{r.Message} (after retries)")),
            OperationCanceledException =>
                (ExitCodes.Network, new ServiceError("network.timeout", "The CDN did not answer in time (after retries).",
                    "Check the connection and run again.")),
            _ => (ExitCodes.Failure, new ServiceError($"{operation}.failed", ex.Message)),
        };
    }

    private static ServiceError DescribeSignatureFailure(ManifestSignatureException s, string hint)
    {
        if (s.SignedPath is not { } file) return new ServiceError("release.rejected", s.Message, hint); // never verified
        return s.Reason switch
        {
            SignatureFailure.Missing => new ServiceError("release.unsigned",
                $"The release is not signed ({file}.sig missing). This client only accepts releases signed by a trusted key.", hint),
            SignatureFailure.Invalid => new ServiceError("release.signatureInvalid",
                $"The signature on {file} is invalid: the release may have been tampered with, or was changed without being re-signed.", hint),
            SignatureFailure.NoTrustedSignature => new ServiceError("release.untrustedSigner",
                $"{file} is signed by an untrusted key: {s.InnerException?.Message ?? s.Message}", $"Check --trusted-key. {hint}"),
            SignatureFailure.Malformed => new ServiceError("release.signatureMalformed",
                $"The signature file {file}.sig is not valid: {s.InnerException?.Message ?? s.Message}", hint),
            _ => new ServiceError("release.rejected", s.Message, hint),
        };
    }

    /// <summary>A byte count for messages (KB/MB/GB with one or two decimals).</summary>
    internal static string FormatBytes(long bytes) => bytes switch
    {
        long.MaxValue => "unknown",
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:F1} KB",
        < 1024 * 1024 * 1024 => $"{bytes / (1024.0 * 1024):F1} MB",
        _ => $"{bytes / (1024.0 * 1024 * 1024):F2} GB",
    };

    #endregion
}
