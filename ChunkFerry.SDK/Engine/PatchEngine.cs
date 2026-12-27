using ChunkFerry.Common.Hashing;
using System.Diagnostics;
using ChunkFerry.Common.Chunking;
using ChunkFerry.Common.Manifest;
using ChunkFerry.Common.Release;
using ChunkFerry.Common.Storage;
using ChunkFerry.SDK.Client;
using ChunkFerry.SDK.Commit;
using ChunkFerry.SDK.Fetch;
using ChunkFerry.SDK.Formats;
using ChunkFerry.SDK.Index;
using ChunkFerry.SDK.Install;
using ChunkFerry.SDK.Internal;
using ChunkFerry.SDK.Planning;
using ChunkFerry.SDK.Release;
using ChunkFerry.SDK.Signing;
using ChunkFerry.SDK.Staging;

namespace ChunkFerry.SDK.Engine;

/// <summary>
/// The client engine: lock → journal replay → index → plan → disk preflight → stage local slots → fetch remote
/// chunks → verify every staged file → journal → commit (the replay code path) → install state and chunk cache.
/// </summary>
/// <remarks>
/// <para>Every byte that is committed was SHA-256-verified twice: per chunk (fetched chunks by the fetcher, local and
/// resumed slots by the staging area) and per file (<see cref="StagingArea.VerifyFileAsync"/> before the journal).</para>
/// <para>Cancellation and failures before the journal exists behave like a crash: nothing is committed, staging is
/// kept, and the next run resumes from its verified slots. Once the journal is written the commit runs to
/// completion and the token is ignored.</para>
/// <para>Progress callbacks run synchronously on the engine's threads (possibly several at once while indexing or
/// downloading), never under an SDK lock. An exception thrown by a callback before the commit propagates and aborts
/// the patch like a crash. Nothing is reported between the journal write and the end of the commit, so a callback can
/// never interrupt it. The final <see cref="PatchEnginePhase.Complete"/> report comes after the install is committed
/// (or found up to date): an exception it throws is turned into a <see cref="PatchWarning"/> (an
/// <see cref="OperationCanceledException"/> is ignored) and the patch still succeeds.</para>
/// <para>The engine does not enforce signatures: it installs any <see cref="LoadedRelease"/> it is given, including
/// one built by hand or loaded with <see cref="UnsignedManifestVerifier"/>. To require signed releases, use
/// <see cref="Client.ChunkFerryClient"/> with trusted keys; it refuses unauthenticated releases before calling the
/// engine.</para>
/// </remarks>
internal sealed class PatchEngine
{
    private const string StateWarningPath = ".chunkferry/state.json";
    private const string CacheWarningPath = ".chunkferry/chunkcache.bin";

    private readonly IStorageProvider _storage;
    private readonly PatchEngineOptions _options;

    public PatchEngine(IStorageProvider storage, PatchEngineOptions? options = null)
    {
        _storage = storage ?? throw new ArgumentNullException(nameof(storage));
        _options = options ?? new PatchEngineOptions();
        if (_options.MaxConcurrency < 1)
            throw new ArgumentOutOfRangeException(nameof(options), "MaxConcurrency must be at least 1.");
    }

    /// <summary>Brings <paramref name="installRoot"/> to <paramref name="release"/>.</summary>
    /// <remarks>A missing <paramref name="installRoot"/> is created (a fresh install).</remarks>
    /// <exception cref="ChunkFerry.Common.Signing.ManifestSignatureException">Signatures are required
    /// (<see cref="PatchEngineOptions"/>) and <paramref name="release"/> is not authenticated; nothing was touched.</exception>
    /// <exception cref="InstallLockedException">Another operation holds the install lock; nothing was touched.</exception>
    /// <exception cref="InsufficientDiskSpaceException">Not enough space to stage; thrown before any download.</exception>
    /// <exception cref="InstallPathConflictException">A target path is blocked by an existing file or directory.</exception>
    /// <exception cref="InstallFilesInUseException">Files to replace or delete are open elsewhere (the game is running);
    /// thrown before the commit is decided, so nothing was changed and staging is kept.</exception>
    /// <exception cref="PendingCommitException">A pending (or this run's) commit could not be finished because of an
    /// I/O error; the journal is kept and the next run finishes it.</exception>
    /// <exception cref="PatchDownloadException">Some chunks could not be downloaded after all retries; staging is kept.</exception>
    /// <exception cref="PatchVerificationException">A staged file failed its SHA-256 check twice; nothing was committed.</exception>
    /// <exception cref="PatchIncompleteException">Some replacements were lost during commit. Retry before launching.</exception>
    /// <exception cref="OperationCanceledException">Cancelled before the journal was written; staging is kept.</exception>
    public async Task<PatchResult> PatchAsync(string installRoot, LoadedRelease release,
        IProgress<PatchEngineProgress>? progress, CancellationToken ct) =>
        (await RunAsync(installRoot, release, RunMode.Patch, restoreModified: false, progress, ct).ConfigureAwait(false)).Result;

    /// <summary>
    /// Restores every managed file of <paramref name="installRoot"/> to <paramref name="release"/>:
    /// the same pipeline as <see cref="PatchAsync"/>, but the chunk cache is not trusted, so every managed file is
    /// re-hashed in full (corruption that kept a file's size and modification time is found); the rebuilt cache is
    /// saved afterwards. Missing files are restored, present <c>Delete</c> entries are removed, and files that verify
    /// are never rewritten. Existing <c>CreateOnly</c> files are always kept; <c>UpdateIfNotModified</c> files the
    /// player edited are kept unless <see cref="RepairOptions.RestoreModified"/> (then they are overwritten, also when
    /// no base hash is known). Unmanaged files are never read, written or deleted.
    /// </summary>
    /// <remarks>Unlike <see cref="PatchAsync"/>, a missing <paramref name="installRoot"/> is not created. Every failure
    /// not listed here is as for <see cref="PatchAsync"/>.</remarks>
    /// <exception cref="DirectoryNotFoundException">The install root does not exist; nothing was created.</exception>
    /// <exception cref="ChunkFerry.Common.Signing.ManifestSignatureException">Signatures are required
    /// (<see cref="PatchEngineOptions"/>) and <paramref name="release"/> is not authenticated; nothing was touched.</exception>
    /// <exception cref="InstallLockedException">Another operation holds the install lock; nothing was touched.</exception>
    public async Task<RepairResult> RepairAsync(string installRoot, LoadedRelease release, RepairOptions? options,
        IProgress<PatchEngineProgress>? progress, CancellationToken ct)
    {
        var restore = options?.RestoreModified ?? false;
        var (result, plan) = await RunAsync(installRoot, release, RunMode.Repair, restore, progress, ct).ConfigureAwait(false);
        var repaired = new List<string>();
        var kept = new List<string>();
        int verified = 0;
        foreach (var file in release.Manifest.Files)
        {
            if (file.Strategy == UpdateStrategy.Delete) continue;
            verified++;
            switch (plan.Decisions.GetValueOrDefault(file.Path))
            {
                case FileDecision.Stage: repaired.Add(file.Path); break;
                case FileDecision.SkipCreateOnly or FileDecision.SkipLocallyModified: kept.Add(file.Path); break;
            }
        }
        return new RepairResult(result, verified, repaired, kept, [.. plan.Deletes]);
    }

    /// <summary>
    /// An install that follows a channel only goes forward: refuses an older <c>channel.json</c> of that channel, and a
    /// release loaded by version (no sequence) unless it is the installed one. Another channel is allowed, but not an older
    /// file of it than the install had before.
    /// </summary>
    /// <exception cref="StaleChannelException">A lower sequence than this install had from that channel.</exception>
    /// <exception cref="InstallFollowsChannelException">Loaded by version, and not the installed release.</exception>
    internal static void EnsureGoesForward(InstallState state, LoadedRelease release)
    {
        if (state.ChannelSequence is not { } installed) return;
        if (release.ChannelSequence is not { } sequence)
        {
            if (!string.Equals(release.ManifestSha256, state.ManifestSha256, StringComparison.OrdinalIgnoreCase))
                throw new InstallFollowsChannelException(state.ChannelId!, release.Manifest.Version);
        }
        else
        {
            var highest = string.Equals(release.ChannelId, state.ChannelId, StringComparison.Ordinal) ? installed
                : state.OtherChannels?.GetValueOrDefault(release.ChannelId!) ?? 0;
            if (sequence < highest) throw new StaleChannelException(release.ChannelId!, sequence, highest);
        }
    }

    /// <summary>
    /// <see cref="EnsureGoesForward"/> before the journal replay or anything else writes to the install. The release of a
    /// pending commit passes: the replay is about to install it. Check again after the replay.
    /// </summary>
    private static async Task EnsureGoesForwardBeforeReplayAsync(string root, LoadedRelease release, CancellationToken ct)
    {
        var (state, _) = await InstallState.LoadAsync(root, ct).ConfigureAwait(false);
        if (release.ChannelSequence is null
            && string.Equals(CommitJournalStore.TryRead(root, out _)?.ManifestSha256, release.ManifestSha256, StringComparison.OrdinalIgnoreCase))
            return;
        EnsureGoesForward(state, release);
    }

    private enum RunMode { Patch, Repair }

    private readonly record struct RunOutcome(PatchResult Result, PatchPlan Plan);

    /// <summary>The shared pipeline behind <see cref="PatchAsync"/> and <see cref="RepairAsync"/>.</summary>
    private async Task<RunOutcome> RunAsync(string installRoot, LoadedRelease release, RunMode mode, bool restoreModified,
        IProgress<PatchEngineProgress>? progress, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(installRoot);
        ArgumentNullException.ThrowIfNull(release);
        ReleaseGuard.EnsureAllowed(release, _options.RequireAuthenticatedRelease);
        var stopwatch = Stopwatch.StartNew();
        var root = Path.GetFullPath(installRoot);
        var hook = _options.FaultHook;
        var warnings = new List<PatchWarning>();
        var repair = mode == RunMode.Repair;

        // A patch of a missing root is a fresh install (the lock never creates a missing root); a repair needs one.
        if (!repair) Directory.CreateDirectory(root);
        using var installLock = InstallLock.Acquire(root);
        ct.ThrowIfCancellationRequested();
        await EnsureGoesForwardBeforeReplayAsync(root, release, ct).ConfigureAwait(false);
        progress?.Report(new PatchEngineProgress(PatchEnginePhase.Recovering));

        // Repair starts from an empty cache, inside this locked run, so every managed file is re-hashed and
        // no stale entry can vouch for a file corrupted with its size and mtime preserved.
        ChunkCache cache;
        if (repair)
        {
            cache = ChunkCache.CreateEmpty(release.Manifest.Chunking);
        }
        else
        {
            cache = ChunkCache.Load(InstallLayout.ChunkCachePath(root), release.Manifest.Chunking, out var cacheWarning);
            if (cacheWarning is not null) warnings.Add(new PatchWarning(CacheWarningPath, cacheWarning));
        }

        // A pending commit is finished before anything else reads the install.
        await JournalReplayer.ReplayIfPresentAsync(root, cache, warnings, hook, _options.Time).ConfigureAwait(false);

        var (state, stateWarning) = await InstallState.LoadAsync(root, ct).ConfigureAwait(false);
        if (stateWarning is not null) warnings.Add(new PatchWarning(StateWarningPath, stateWarning));
        // A replayed journal may have recorded a newer sequence or another release than state.json had.
        EnsureGoesForward(state, release);

        var scope = ManagedScope.Create(release.Manifest);
        var index = await BuildIndexAsync(root, release, scope, state, cache, warnings, progress, ct).ConfigureAwait(false);

        await using var staging = await StagingArea.OpenAsync(root, release, hook, ct).ConfigureAwait(false);
        staging.CheckpointBytes = _options.StagingCheckpointBytes;
        staging.CheckpointInterval = _options.StagingCheckpointInterval;
        var snapshot = await staging.VerifyExistingAsync(ct).ConfigureAwait(false);

        progress?.Report(new PatchEngineProgress(PatchEnginePhase.Planning));
        var plan = PatchPlanner.Plan(release, index, snapshot, state, PlannerOptions(restoreModified));
        warnings.AddRange(plan.Warnings);
        AddSkippedDeleteWarnings(root, plan, warnings);
        plan = AddBlockingDeletes(root, plan, state, scope);
        var oldNames = FindOldNames(root, release, state);

        if (plan.Staged.Count == 0 && plan.Deletes.Count == 0 && oldNames.Count == 0)
        {
            // Nothing to commit. Decided by the index and plan, never by the state's version, so an install whose
            // state was cleared (e.g. after a discarded journal) is re-verified rather than trusted.
            await staging.DeleteAllAsync().ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            var upToDate = InstallStateTransition.Next(state, release, plan.Decisions, _options.Time.GetUtcNow().UtcDateTime);
            await upToDate.SaveAsync(root, ct).ConfigureAwait(false);
            SaveCache(root, cache, warnings);
            SaveRelease(root, release, warnings);
            RestoreExecutableBits(root, release, plan, warnings);
            ReportCompleted(progress, new PatchEngineProgress(PatchEnginePhase.Complete), warnings);
            return new RunOutcome(new PatchResult
            {
                Success = true,
                Message = repair
                    ? $"Every managed file matches {release.Manifest.Version}; nothing to repair."
                    : $"Already up to date with {release.Manifest.Version}.",
                Warnings = warnings,
                ElapsedTime = stopwatch.Elapsed,
                Summary = plan.Summary,
                Decisions = plan.Decisions,
                FetchedChunks = [],
            }, plan);
        }

        // Preflight before anything is written or downloaded (RequiredBytes reads the .part files as they are now).
        // No directory on the way to a staged or deleted path may be a link out of the root.
        foreach (var path in plan.Staged.Select(f => f.File.Path).Concat(plan.Deletes))
            InstallPathGuard.EnsureNoLinkInParents(root, path);
        if (plan.Staged.Count > 0)
            DiskSpace.EnsureAvailable(root, DiskSpace.RequiredBytes(plan, staging), _options.FreeSpaceProbe);
        DiskSpace.EnsureTargetPathsUsable(root, plan);

        var counters = new Counters(plan);
        progress?.Report(counters.Snapshot(PatchEnginePhase.Staging));
        await staging.PrepareAsync(plan, ct).ConfigureAwait(false);
        staging.SetModes(plan, root, warnings);
        var demoted = await staging.CopyLocalSlotsAsync(plan, index, _options.MaxConcurrency, ct).ConfigureAwait(false);
        if (demoted.Count > 0) plan = PatchPlanner.Replan(plan, demoted);
        counters.LocalCopied(plan.Summary.BytesFromLocal);
        progress?.Report(counters.Snapshot(PatchEnginePhase.Staging));

        var fetcher = new ChunkFetcher(_storage, _options.Fetch); // one per run: a fresh multi-range probe
        var fetched = new HashSet<int>();
        long wireBytes = 0;
        if (plan.Fetch.RequestCount > 0)
        {
            progress?.Report(counters.Snapshot(PatchEnginePhase.Downloading));
            wireBytes += await FetchAsync(fetcher, staging, index, plan, counters, progress, fetched, warnings, ct).ConfigureAwait(false);
        }
        else
        {
            // As after a fetch: the journal must not reach the disk before the bytes it moves into place.
            await staging.CheckpointAsync(ct).ConfigureAwait(false);
        }

        progress?.Report(counters.Snapshot(PatchEnginePhase.Verifying));
        int verified = 0;
        foreach (var file in plan.Staged)
        {
            ct.ThrowIfCancellationRequested();
            if (!await staging.VerifyFileAsync(file, ct).ConfigureAwait(false))
            {
                // Nothing in this .part is trusted any more: refetch the whole file once, then give up.
                staging.InvalidateFile(file.FileIndex);
                var refetch = PatchPlanner.RefetchFile(plan, file.FileIndex);
                wireBytes += await FetchAsync(fetcher, staging, index, refetch, counters, progress, fetched, warnings, ct).ConfigureAwait(false);
                if (!await staging.VerifyFileAsync(file, ct).ConfigureAwait(false))
                    throw new PatchVerificationException(file.File.Path);
            }
            hook?.At(FaultPoints.FileVerified);
            verified++;
            progress?.Report(counters.Snapshot(PatchEnginePhase.Verifying) with
            {
                FilesComplete = verified,
                CurrentFile = file.File.Path,
            });
        }

        progress?.Report(counters.Snapshot(PatchEnginePhase.Committing));
        // A file held open by the game would stop the commit half-way: refuse now, while nothing has changed.
        FilesInUseProbe.EnsureNotInUse(root, plan.Staged.Select(f => f.File.Path).Concat(plan.Deletes));
        plan = KeepChangedPlayerFiles(root, plan, state, restoreModified, cache, warnings, out var replaced);
        DiskSpace.EnsureTargetPathsUsable(root, plan);
        var journal = new CommitJournal(
            CommitJournal.CurrentSchema,
            release.Manifest.Version,
            release.ManifestSha256,
            plan.Staged.Select(f => new JournalMove(staging.GetStagedRelativePath(f.FileIndex), f.File.Path, f.File.Sha256,
                replaced.GetValueOrDefault(f.File.Path))).ToList(),
            plan.Deletes,
            InstallStateTransition.Next(state, release, plan.Decisions, _options.Time.GetUtcNow().UtcDateTime),
            release.Manifest.Managed,
            oldNames.Count == 0 ? null : oldNames);

        // Replay moves the .part files, so every handle must be closed first.
        await staging.DisposeAsync().ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        await CommitJournalStore.WriteAsync(root, journal, ct).ConfigureAwait(false);
        // The commit is decided: from here on cancellation is ignored and no progress is reported until it is done.
        hook?.At(FaultPoints.JournalWritten);
        var replay = await JournalReplayer.ReplayAsync(root, journal, cache, hook, warnings, _options.Time).ConfigureAwait(false);
        UpdateCacheForCommitted(root, plan, replay.Inconsistent, cache);
        foreach (var path in plan.Deletes) cache.Remove(path);
        SaveCache(root, cache, warnings);
        SaveRelease(root, release, warnings);
        RestoreExecutableBits(root, release, plan, warnings);

        // Replay has cleared the installed version and preserved the old base hashes for retry.
        // Only a new plan can finish these moves. A normal return would tell launchers it is safe to start.
        if (replay.Inconsistent.Count != 0) throw new PatchIncompleteException(replay.Inconsistent);

        plan = plan.WithOldNameDeletes(replay.OldNamesDeleted);
        ReportCompleted(progress, counters.Snapshot(PatchEnginePhase.Complete) with { FilesComplete = plan.Staged.Count }, warnings);
        return new RunOutcome(new PatchResult
        {
            Success = true,
            Message = repair
                ? $"Repaired {release.Manifest.Version}: {plan.Staged.Count} file(s) restored, {replay.Deleted} deleted."
                : $"Patched to {release.Manifest.Version}: {plan.Staged.Count} file(s) updated, {replay.Deleted} deleted.",
            Warnings = warnings,
            ElapsedTime = stopwatch.Elapsed,
            Summary = plan.Summary,
            Decisions = plan.Decisions,
            BytesDownloaded = wireBytes,
            BytesFromLocal = plan.Summary.BytesFromLocal,
            BytesResumed = plan.Summary.BytesAlreadyStaged,
            FilesCommitted = replay.Moved + replay.AlreadyApplied,
            FilesDeleted = replay.Deleted,
            FetchedChunks = fetched,
        }, plan);
    }

    /// <summary>
    /// Unix only: makes flagged files whose content was already right executable again (staged ones got the bits before the
    /// commit). Runs on every patch and repair, so an interrupted run is completed by the next one.
    /// </summary>
    private static void RestoreExecutableBits(string root, LoadedRelease release, PatchPlan plan, List<PatchWarning> warnings)
    {
        if (OperatingSystem.IsWindows()) return;
        foreach (var file in release.Manifest.Files)
        {
            if (!file.Executable || plan.Decisions[file.Path] != FileDecision.UpToDate) continue;
            if (InstallPathGuard.FindLink(root, file.Path, includeLeaf: true) is not null) continue;
            var path = ManifestPath.Resolve(root, file.Path);
            try
            {
                var mode = File.GetUnixFileMode(path);
                if ((mode & UnixFileMode.UserExecute) == 0) File.SetUnixFileMode(path, UnixModes.WithExecute(mode));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                warnings.Add(new PatchWarning(file.Path, $"Could not make the file executable: {ex.Message}"));
            }
        }
    }

    /// <summary>
    /// Tests only: the index → plan of <see cref="PatchAsync"/> with no lock, no journal replay and no writes.
    /// Other callers use <see cref="ScanAsync"/>, which locks and replays first.
    /// </summary>
    internal async Task<PlanSummary> PlanOnlyAsync(string installRoot, LoadedRelease release,
        IProgress<PatchEngineProgress>? progress, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(installRoot);
        ArgumentNullException.ThrowIfNull(release);
        ReleaseGuard.EnsureAllowed(release, _options.RequireAuthenticatedRelease);
        var root = Path.GetFullPath(installRoot);
        var plan = await PlanReadOnlyAsync(root, release, [], progress, ct).ConfigureAwait(false);
        progress?.Report(new PatchEngineProgress(PatchEnginePhase.Complete));
        return plan.Summary;
    }

    /// <summary>
    /// The plan <see cref="PatchAsync"/> would execute now, for <c>scan</c>. Holds the install lock and first replays a
    /// pending journal (the commit was already decided, and the plan must describe the install after it). After
    /// that nothing is written: the staging snapshot is read-only (an interrupted run's staging survives, even for
    /// another release), and neither the chunk cache nor the install state is saved.
    /// </summary>
    /// <exception cref="InstallLockedException">Another operation holds the install lock; nothing was touched.</exception>
    /// <exception cref="InstallPathConflictException">A pending journal's move target is blocked; the journal is kept.</exception>
    /// <exception cref="PendingCommitException">A pending journal could not be finished; the journal is kept.</exception>
    /// <exception cref="DirectoryNotFoundException">The install root does not exist.</exception>
    internal async Task<ScanOutcome> ScanAsync(string installRoot, LoadedRelease release,
        IProgress<PatchEngineProgress>? progress, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(installRoot);
        ArgumentNullException.ThrowIfNull(release);
        ReleaseGuard.EnsureAllowed(release, _options.RequireAuthenticatedRelease);
        var root = Path.GetFullPath(installRoot);
        var warnings = new List<PatchWarning>();

        using var installLock = InstallLock.Acquire(root);
        ct.ThrowIfCancellationRequested();
        await EnsureGoesForwardBeforeReplayAsync(root, release, ct).ConfigureAwait(false);
        progress?.Report(new PatchEngineProgress(PatchEnginePhase.Recovering));
        // No cache: the replay would save it. Entries of replaced files are stale only by (size, mtime), so they miss.
        var replay = await JournalReplayer.ReplayIfPresentAsync(root, cache: null, warnings, _options.FaultHook, _options.Time)
            .ConfigureAwait(false);
        if (replay is not null)
            EnsureGoesForward((await InstallState.LoadAsync(root, ct).ConfigureAwait(false)).State, release);

        var plan = await PlanReadOnlyAsync(root, release, warnings, progress, ct).ConfigureAwait(false);
        var free = DiskSpace.FreeBytes(root, _options.FreeSpaceProbe);
        progress?.Report(new PatchEngineProgress(PatchEnginePhase.Complete));
        return new ScanOutcome(plan, free, replay is not null, warnings);
    }

    /// <summary>State → cache → index → read-only staging snapshot → plan. Writes nothing.</summary>
    private async Task<PatchPlan> PlanReadOnlyAsync(string root, LoadedRelease release, List<PatchWarning> warnings,
        IProgress<PatchEngineProgress>? progress, CancellationToken ct)
    {
        var (state, stateWarning) = await InstallState.LoadAsync(root, ct).ConfigureAwait(false);
        if (stateWarning is not null) warnings.Add(new PatchWarning(StateWarningPath, stateWarning));
        var cache = ChunkCache.Load(InstallLayout.ChunkCachePath(root), release.Manifest.Chunking, out var cacheWarning);
        if (cacheWarning is not null) warnings.Add(new PatchWarning(CacheWarningPath, cacheWarning));
        var scope = ManagedScope.Create(release.Manifest);
        var index = await BuildIndexAsync(root, release, scope, state, cache, warnings, progress, ct).ConfigureAwait(false);
        var snapshot = await StagingArea.ReadSnapshotAsync(root, release, ct).ConfigureAwait(false);
        progress?.Report(new PatchEngineProgress(PatchEnginePhase.Planning));
        var plan = PatchPlanner.Plan(release, index, snapshot, state, PlannerOptions(restoreModified: false));
        warnings.AddRange(plan.Warnings);
        AddSkippedDeleteWarnings(root, plan, warnings);
        plan = AddBlockingDeletes(root, plan, state, scope);
        var oldNames = FindOldNames(root, release, state);
        oldNames.RemoveAll(path => !FileHash.Matches(ManifestPath.Resolve(root, path), state.OriginalHashes[path]));
        return plan.WithOldNameDeletes(oldNames);
    }

    /// <summary>The install is already committed: a failing callback must not turn the patch into a failure.</summary>
    private static void ReportCompleted(IProgress<PatchEngineProgress>? progress, PatchEngineProgress value, List<PatchWarning> warnings)
    {
        try
        {
            progress?.Report(value);
        }
        catch (OperationCanceledException)
        {
            // The commit is done; cancellation no longer applies.
        }
        catch (Exception ex)
        {
            warnings.Add(new PatchWarning("", $"The progress callback failed after the patch was committed: {ex.Message}"));
        }
    }

    /// <summary>
    /// Indexes the install: listed files are cut by their manifest format's plugin, tombstones and
    /// previously managed files by the plugin their head matches. A listed format this client has not registered is
    /// indexed plain, with one <see cref="PatchWarningCodes.FormatNotRegistered"/> warning per format id.
    /// </summary>
    private async Task<LocalChunkIndex> BuildIndexAsync(string root, LoadedRelease release, ManagedScope managedScope,
        InstallState state, ChunkCache cache, List<PatchWarning> warnings, IProgress<PatchEngineProgress>? progress,
        CancellationToken ct)
    {
        var chunking = release.Manifest.Chunking;
        if (!_options.Chunkers.TryGetChunker(chunking.Algorithm, out var chunker) || chunker is null)
            throw new NotSupportedException($"Chunking algorithm '{chunking.Algorithm}' is not supported.");

        var scope = IndexScope.ComputeSources(release.Manifest, managedScope, state);
        var formats = _options.Formats;
        var pieces = KnownPieces(root, release, state, scope);
        foreach (var id in scope.Select(s => s.FormatId).OfType<string>().Where(id => id != ContentBoundaries.FormatId).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            if (!formats.TryGet(id, out _))
                warnings.Add(new PatchWarning("",
                    $"Format '{id}' is not registered in this client: its files are indexed as plain files, so fewer local bytes are reused.",
                    PatchWarningCodes.FormatNotRegistered));
        }
        progress?.Report(new PatchEngineProgress(PatchEnginePhase.Indexing) { FilesTotal = scope.Count });
        IProgress<IndexProgress>? indexProgress = progress is null
            ? null
            : new InlineProgress<IndexProgress>(p => progress.Report(new PatchEngineProgress(PatchEnginePhase.Indexing)
            {
                FilesComplete = p.FilesDone,
                FilesTotal = p.FilesTotal,
                BytesHashed = p.BytesHashed,
            }));
        var index = await LocalChunkIndex.BuildAsync(root, scope, chunking, chunker, formats, cache, _options.MaxConcurrency,
            indexProgress, ct, _options.Time, pieces).ConfigureAwait(false);
        warnings.AddRange(index.Warnings);
        return index;
    }

    /// <summary>
    /// How to cut installed files with supplied boundaries: as the installed release cut them, else (same size) as the
    /// target release does, else null, and the file is cut as plain. Null when no file needs it.
    /// </summary>
    private static Func<IndexSource, long, int[]?>? KnownPieces(string root, LoadedRelease release, InstallState state,
        IReadOnlyList<IndexSource> scope)
    {
        static Dictionary<string, int> ByPath(ReleaseManifest manifest)
        {
            var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < manifest.Files.Count; i++)
                if (manifest.Files[i].Strategy != UpdateStrategy.Delete) map.TryAdd(manifest.Files[i].Path, i);
            return map;
        }

        static int[]? Lengths(ReleaseManifest manifest, ChunkTable table, int file, long size)
        {
            if (manifest.Files[file].Size != size) return null;
            var refs = table.GetFileChunks(file);
            var lengths = new int[refs.Length];
            for (var i = 0; i < lengths.Length; i++) lengths[i] = table.Chunks[refs[i]].Length;
            return lengths;
        }

        (ReleaseManifest Manifest, ChunkTable Table)? installed = null;
        // Most games have no such file, and then the saved release need not be read at all.
        if (scope.Any(s => s.FormatId == ContentBoundaries.FormatId || s.DetectFormat)
            && InstalledSnapshot.TryLoad(root, state.ManifestSha256) is { } snapshot)
        {
            try
            {
                var (manifest, table) = ReleaseSnapshot.Decode(snapshot);
                ReleaseValidator.Validate(manifest, table);
                installed = (manifest, table);
            }
            catch (InvalidReleaseException)
            {
                // Untrusted local state: the target release's boundaries remain.
            }
        }
        if (installed is null && scope.All(s => s.FormatId != ContentBoundaries.FormatId)) return null;
        var before = installed is { } i ? ByPath(i.Manifest) : null;
        var target = ByPath(release.Manifest);
        return (source, size) =>
        {
            var listed = source.FormatId == ContentBoundaries.FormatId;
            if (!listed && !source.DetectFormat) return null;
            if (before is not null && before.TryGetValue(source.Path, out var old)
                && (listed || installed!.Value.Manifest.Files[old].Format == ContentBoundaries.FormatId)
                && Lengths(installed!.Value.Manifest, installed.Value.Table, old, size) is { } known)
                return known;
            return listed && target.TryGetValue(source.Path, out var index) ? Lengths(release.Manifest, release.Chunks, index, size) : null;
        };
    }

    /// <summary>
    /// Only regular files are deleted, never recursively. A listed <c>Delete</c> entry the index did
    /// not find (so the planner did not delete it) that is a directory gets <see cref="PatchWarningCodes.DeleteTargetIsDirectory"/>.
    /// Only a stat: nothing is opened, and a path through a link is not looked at.
    /// </summary>
    private static void AddSkippedDeleteWarnings(string root, PatchPlan plan, List<PatchWarning> warnings)
    {
        foreach (var file in plan.Release.Manifest.Files)
        {
            if (file.Strategy != UpdateStrategy.Delete || plan.Decisions.GetValueOrDefault(file.Path) == FileDecision.Delete)
                continue;
            if (InstallPathGuard.IsLinkOrUnderLink(root, file.Path)) continue;
            if (Directory.Exists(ManifestPath.Resolve(root, file.Path)))
                warnings.Add(new PatchWarning(file.Path,
                    $"Not deleted: '{file.Path}' is a directory, and only files are deleted.", PatchWarningCodes.DeleteTargetIsDirectory));
        }
    }

    /// <summary>
    /// Handles a path that switches between file and directory: managed files in the way of a staged path are added to
    /// the deletes (commit deletes before moving and prunes emptied directories). A blocking parent file, or a directory
    /// whose files all qualify (no link or empty directory inside), is deleted. A file qualifies when the release does
    /// not list it live, the previous install managed it, in <c>rules</c> mode it is still in scope, and its content is
    /// what this client installed. Anything else is the player's and surfaces as <see cref="InstallPathConflictException"/>. Only the files that would be deleted are read.
    /// </summary>
    private static PatchPlan AddBlockingDeletes(string root, PatchPlan plan, InstallState state, ManagedScope scope)
    {
        if (plan.Staged.Count == 0 || state.ManagedFiles.Count == 0) return plan;
        var live = new HashSet<string>(plan.Release.Manifest.Files.Where(f => f.Strategy != UpdateStrategy.Delete)
            .Select(f => f.Path), StringComparer.OrdinalIgnoreCase);
        // Names found on disk must match the recorded path exactly (ordinal): on a case-sensitive file system `a/X`
        // beside a managed `a/x` is the player's. The new target can spell a blocking directory differently.
        var managed = new HashSet<string>(state.ManagedFiles, StringComparer.Ordinal);
        long? entryLimit = null;

        bool Qualifies(string path) =>
            !live.Contains(path) && managed.Contains(path) && (scope.Mode != ManagedMode.Rules || scope.Contains(path));

        bool AsInstalled(string path)
        {
            if (!state.OriginalHashes.TryGetValue(path, out var installed)) return false;
            return FileHash.Matches(ManifestPath.Resolve(root, path), installed);
        }

        // A planned delete relies on the cached hash until the commit. One that makes room for a staged path is read now, so that
        // a file the player changed is a conflict before the download, not after it.
        var targets = new HashSet<string>(plan.Staged.Select(f => f.File.Path), StringComparer.OrdinalIgnoreCase);
        var folders = new HashSet<string>(targets.SelectMany(ParentDirectories), StringComparer.OrdinalIgnoreCase);
        var changed = plan.Deletes.Where(p => (folders.Contains(p) || ParentDirectories(p).Any(targets.Contains))
            && File.Exists(ManifestPath.Resolve(root, p)) && !AsInstalled(p)).ToDictionary(p => p, _ => FileDecision.SkipLocallyModified);
        plan = PatchPlanner.WithKeptFiles(plan, changed);

        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var blocking = new List<string>();
        foreach (var file in plan.Staged)
        {
            var path = file.File.Path;
            for (int i = path.IndexOf('/'); i >= 0; i = path.IndexOf('/', i + 1))
            {
                var parent = path[..i];
                if (!visited.Add(parent) || !Qualifies(parent)) continue;
                if (InstallPathGuard.FindLink(root, parent, includeLeaf: true) is not null) continue;
                if (File.Exists(ManifestPath.Resolve(root, parent)) && InstallPathGuard.ExistsWithExactName(root, parent)
                    && AsInstalled(parent))
                    blocking.Add(parent);
            }

            var full = ManifestPath.Resolve(root, path);
            if (!Directory.Exists(full) || InstallPathGuard.IsEmptyRealDirectory(full)) continue;
            entryLimit ??= InstallPathGuard.EntryLimit(managed);
            if (!InstallPathGuard.TryListFiles(root, path, managed, entryLimit.Value, out var below)) continue;
            if (below.All(Qualifies) && below.All(AsInstalled)) blocking.AddRange(below);
        }
        return PatchPlanner.WithBlockingParentDeletes(plan, blocking);
    }

    private static IEnumerable<string> ParentDirectories(string path)
    {
        for (var i = path.IndexOf('/'); i >= 0; i = path.IndexOf('/', i + 1)) yield return path[..i];
    }

    /// <summary>
    /// Files this client installed whose path the release now spells in another letter case or Unicode form, where that is
    /// another file on this disk (Linux). On a disk where both names are one file there are none.
    /// </summary>
    private static List<string> FindOldNames(string root, LoadedRelease release, InstallState state)
    {
        var old = new List<string>();
        if (state.ManagedFiles.Count == 0) return old;
        var listed = new Dictionary<string, string>(ManifestPath.PortableComparer);
        foreach (var file in release.Manifest.Files) listed.TryAdd(file.Path, file.Path);
        foreach (var path in state.ManagedFiles)
        {
            if (!listed.TryGetValue(path, out var now) || now == path || !state.OriginalHashes.ContainsKey(path)) continue;
            if (InstallPathGuard.IsLinkOrUnderLink(root, path) || !File.Exists(ManifestPath.Resolve(root, path))
                || !InstallPathGuard.ExistsWithExactName(root, path)) continue;
            if (!File.Exists(ManifestPath.Resolve(root, now)) || InstallPathGuard.ExistsWithExactName(root, now)) old.Add(path);
        }
        return old;
    }

    /// <summary>
    /// Re-reads the player-protected files just before the commit: the plan was made before the download, from hashes that
    /// may come from the cache. A <c>CreateOnly</c> file that now exists, an <c>UpdateIfNotModified</c> file that no longer
    /// matches its base hash and a file to delete that no longer matches what was installed are taken out of the plan.
    /// </summary>
    /// <param name="replaced"><see cref="JournalMove.Replaces"/> of the player files still in the plan, by path.</param>
    private static PatchPlan KeepChangedPlayerFiles(string root, PatchPlan plan, InstallState state, bool restoreModified,
        ChunkCache cache, List<PatchWarning> warnings, out Dictionary<string, string> replaced)
    {
        var kept = new Dictionary<string, FileDecision>(StringComparer.Ordinal);
        replaced = new Dictionary<string, string>(StringComparer.Ordinal);

        bool Exists(string path, out string full)
        {
            full = ManifestPath.Resolve(root, path);
            return !InstallPathGuard.IsLinkOrUnderLink(root, path) && File.Exists(full);
        }

        string? Hash(string full)
        {
            try { return FileHash.Compute(full); }
            catch (UnauthorizedAccessException) { return null; } // unreadable: it cannot be shown to be ours
        }

        void Keep(string path, FileDecision decision, string message, string code)
        {
            kept[path] = decision;
            cache.Remove(path);
            warnings.Add(new PatchWarning(path, message, code));
        }

        foreach (var file in plan.Staged.Select(f => f.File))
        {
            if (file.Strategy is not (UpdateStrategy.CreateOnly or UpdateStrategy.UpdateIfNotModified)) continue;
            if (!Exists(file.Path, out var full))
            {
                // A link is replaced as before; recovery could not tell it from one the player made.
                if (!InstallPathGuard.IsLinkOrUnderLink(root, file.Path)) replaced[file.Path] = JournalMove.Absent;
            }
            else if (file.Strategy == UpdateStrategy.CreateOnly)
            {
                Keep(file.Path, FileDecision.SkipCreateOnly, $"Kept '{file.Path}': it was created during the update.",
                        PatchWarningCodes.ChangedDuringUpdate);
            }
            else
            {
                var hash = Hash(full);
                var ours = restoreModified || hash is not null && (FileHash.Same(hash, file.Sha256)
                    || PatchPlanner.TryGetBaseHash(state, file, out var baseHash) && FileHash.Same(hash, baseHash.ToString()));
                if (!ours)
                    Keep(file.Path, FileDecision.SkipLocallyModified, $"Kept '{file.Path}': it was modified during the update.",
                        PatchWarningCodes.ChangedDuringUpdate);
                else if (hash is not null)
                    replaced[file.Path] = hash;
            }
        }
        foreach (var path in plan.Deletes)
        {
            if (!Exists(path, out var full)) continue;
            if (state.OriginalHashes.TryGetValue(path, out var installed) && Hash(full) is { } hash && FileHash.Same(hash, installed)) continue;
            Keep(path, FileDecision.SkipLocallyModified, $"Kept '{path}': the release no longer has it, but it was modified locally.",
                PatchWarningCodes.DroppedFileKept);
        }
        return PatchPlanner.WithKeptFiles(plan, kept);
    }

    /// <summary>
    /// The planner options with <see cref="FetchPlannerOptions.MultiRange"/> taken from the storage provider.
    /// <see cref="PlannerOptions.RestoreLocallyModified"/> is never taken from the configured options: only a repair
    /// whose caller asked to restore modified files (<see cref="RepairOptions.RestoreModified"/>) sets it.
    /// </summary>
    private PlannerOptions PlannerOptions(bool restoreModified)
    {
        var fetch = _options.Planner.Fetch;
        return new PlannerOptions
        {
            RestoreLocallyModified = restoreModified,
            Fetch = new FetchPlannerOptions
            {
                MaxGap = fetch.MaxGap,
                MaxSpanBytes = fetch.MaxSpanBytes,
                MaxRangesPerRequest = fetch.MaxRangesPerRequest,
                MaxRequestSpanBytes = fetch.MaxRequestSpanBytes,
                MultiRange = _storage.SupportsMultiRange,
            },
        };
    }

    /// <summary>
    /// Fetches <paramref name="plan"/>'s remote chunks into staging, then checkpoints. Retries live only inside the
    /// fetcher; a sink failure (disk full) propagates unchanged. Returns the wire bytes received.
    /// </summary>
    private static async Task<long> FetchAsync(ChunkFetcher fetcher, StagingArea staging, LocalChunkIndex index, PatchPlan plan, Counters counters,
        IProgress<PatchEngineProgress>? progress, HashSet<int> fetched, List<PatchWarning> warnings, CancellationToken ct)
    {
        var sink = new ReportingSink(new StagingSink(staging, plan), plan, counters, progress);
        FetchResult result;
        try
        {
            if (plan.Release.Patched is not { } patched)
            {
                result = await fetcher.FetchAsync(plan.Release, plan.Fetch, sink, ct).ConfigureAwait(false);
            }
            else
            {
                result = await fetcher.FetchAsync(plan.Release, plan.Fetch, sink, ct, new PatchBaseReader(index, patched)).ConfigureAwait(false);
                // A patch may fail for reasons of its own (an installed file changed meanwhile, the data file is gone): the
                // chunk itself is still there to fetch.
                if (result.Undelivered.Keys.Any(patched.Bases.ContainsKey))
                {
                    var whole = BundleRangePlanner.Plan(patched.Full, result.Undelivered.Keys.ToList(), plan.Fetch.Options!);
                    var second = await fetcher.FetchAsync(patched.Full, whole, sink, ct).ConfigureAwait(false);
                    result = new FetchResult(result.BytesReceived + second.BytesReceived, [.. result.Delivered, .. second.Delivered],
                        second.Undelivered, [.. result.Warnings, .. second.Warnings]);
                }
            }
            await staging.CheckpointAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Keep what was downloaded: a slot is claimed only after its write completed, and the fetcher has stopped
            // every request by now, so the pending claims are safe to make durable for the next run to resume.
            try
            {
                await staging.CheckpointAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Best effort, and never instead of the caller's cancellation: the claims stay pending and the next run
                // downloads those chunks again.
            }
            throw;
        }
        fetched.UnionWith(result.Delivered);
        warnings.AddRange(result.Warnings.Select(w => new PatchWarning("", $"{w.Code}: {w.Message}", w.Code)));
        if (result.Undelivered.Count > 0)
            throw new PatchDownloadException(result.Undelivered.Count, result.Undelivered.Values.First());
        return result.BytesReceived;
    }

    /// <summary>
    /// Records each committed file's chunk list (the manifest's, cut by FastCDC with these parameters or by the file's
    /// format plugin) under its new size, mtime and manifest format id, so the next run hashes nothing.
    /// </summary>
    private void UpdateCacheForCommitted(string root, PatchPlan plan, IReadOnlyList<string> notCommitted, ChunkCache cache)
    {
        var skip = notCommitted.ToHashSet(StringComparer.Ordinal);
        var records = plan.Release.Chunks.Chunks;
        var observed = _options.Time.GetUtcNow().UtcDateTime.Ticks;
        foreach (var file in plan.Staged)
        {
            var path = file.File.Path;
            var info = new FileInfo(ManifestPath.Resolve(root, path));
            if (!info.Exists || info.Length != file.File.Size || skip.Contains(path))
            {
                cache.Remove(path);
                continue;
            }

            var refs = plan.Release.Chunks.GetFileChunks(file.FileIndex);
            var chunks = new CachedChunk[refs.Length];
            for (int i = 0; i < refs.Length; i++)
            {
                var record = records[refs[i]];
                chunks[i] = new CachedChunk(record.Hash, record.Length);
            }
            // Keyed by the tiling the list came from (the manifest's format), never a fallback: a client without the
            // plugin misses next run and re-indexes plain.
            cache.Set(new CachedFile(path, info.Length, info.LastWriteTimeUtc.Ticks,
                Hash256.FromHexString(file.File.Sha256), chunks, observed, file.File.Format ?? ""));
        }
    }

    /// <summary>Keeps the release as the base for the next update pack; failing to never fails a patch.</summary>
    private static void SaveRelease(string root, LoadedRelease release, List<PatchWarning> warnings)
    {
        try
        {
            InstalledSnapshot.Save(root, release);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            warnings.Add(new PatchWarning(".chunkferry/release.bin", $"Could not save the installed release's chunk list: {ex.Message}"));
        }
    }

    /// <summary>The cache is an optimisation: failing to save it never fails a patch.</summary>
    private void SaveCache(string root, ChunkCache cache, List<PatchWarning> warnings)
    {
        try
        {
            cache.Save(InstallLayout.ChunkCachePath(root), _options.Time.GetUtcNow().UtcDateTime);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            warnings.Add(new PatchWarning(CacheWarningPath, $"Could not save the chunk cache: {ex.Message}"));
        }
    }

    /// <summary>Byte counters for progress; updated from fetch workers, read without locks.</summary>
    private sealed class Counters(PatchPlan plan)
    {
        private readonly int _files = plan.Staged.Count;
        private readonly long _total = plan.Summary.StagingBytesRequired;
        private readonly long _resumed = plan.Summary.BytesAlreadyStaged;
        private long _fromLocal;
        private long _downloadedRaw;
        private long _downloadedCompressed;

        public void LocalCopied(long bytes) => Volatile.Write(ref _fromLocal, bytes);

        public void Delivered(long rawBytes, long compressedBytes)
        {
            Interlocked.Add(ref _downloadedRaw, rawBytes);
            Interlocked.Add(ref _downloadedCompressed, compressedBytes);
        }

        public PatchEngineProgress Snapshot(PatchEnginePhase phase)
        {
            var local = Volatile.Read(ref _fromLocal);
            var raw = Interlocked.Read(ref _downloadedRaw);
            return new PatchEngineProgress(phase)
            {
                FilesTotal = _files,
                BytesTotal = _total,
                BytesComplete = Math.Min(_total, _resumed + local + raw),
                BytesDownloaded = Interlocked.Read(ref _downloadedCompressed),
                BytesFromLocal = local,
                BytesResumed = _resumed,
            };
        }
    }

    /// <summary>Counts each staged chunk and reports download progress, after the chunk is written.</summary>
    private sealed class ReportingSink(IChunkSink inner, PatchPlan plan, Counters counters, IProgress<PatchEngineProgress>? progress)
        : IChunkSink
    {
        public async ValueTask OnChunkAsync(int chunkIndex, ReadOnlyMemory<byte> data, CancellationToken ct)
        {
            await inner.OnChunkAsync(chunkIndex, data, ct).ConfigureAwait(false);
            var record = plan.Release.Chunks.Chunks[chunkIndex];
            var placements = plan.RemotePlacements.TryGetValue(chunkIndex, out var p) ? p.Length : 1;
            counters.Delivered((long)record.Length * placements, record.CompressedLength);
            progress?.Report(counters.Snapshot(PatchEnginePhase.Downloading));
        }
    }
}

/// <summary>Configuration of <see cref="PatchEngine"/>.</summary>
internal sealed class PatchEngineOptions
{
    /// <summary>Parallelism of indexing and local copies.</summary>
    public int MaxConcurrency { get; init; } = Environment.ProcessorCount;

    /// <summary>
    /// Planner configuration. <see cref="FetchPlannerOptions.MultiRange"/> is ignored: the engine always takes it from
    /// <see cref="IStorageProvider.SupportsMultiRange"/>, so the plan matches the requests the fetcher will issue.
    /// </summary>
    public PlannerOptions Planner { get; init; } = new();

    /// <summary>Fetcher configuration, including <see cref="ChunkFetcherOptions.Retry"/>, the single retry owner.</summary>
    public ChunkFetcherOptions Fetch { get; init; } = new();

    /// <summary>Chunkers; the one for <c>release.Manifest.Chunking.Algorithm</c> indexes local files.</summary>
    public IChunkerRegistry Chunkers { get; init; } = ChunkerRegistry.Default;

    /// <summary>
    /// Format plugins used to cut local format files the way the release builder cut them, so their unchanged units
    /// are copied instead of downloaded. A release format missing here only costs delta efficiency (warning
    /// <see cref="PatchWarningCodes.FormatNotRegistered"/>).
    /// </summary>
    public FormatRegistry Formats { get; init; } = FormatRegistry.Empty;

    /// <summary>Free bytes for a full path (disk preflight). <see langword="null"/> asks the OS.</summary>
    public Func<string, long>? FreeSpaceProbe { get; init; }

    internal IPatchFaultHook? FaultHook { get; init; }

    /// <summary>
    /// Refuse a release that was not authenticated (<see cref="LoadedRelease.Authenticated"/>) before touching the
    /// install. <see cref="Client.ChunkFerryClient"/> sets it when signatures are required; direct engine users keep the
    /// default (off).
    /// </summary>
    internal bool RequireAuthenticatedRelease { get; set; }

    /// <summary>Clock for the chunk cache's racy-entry rule and the state's timestamp (tests advance it).</summary>
    internal TimeProvider Time { get; init; } = TimeProvider.System;

    internal long StagingCheckpointBytes { get; init; } = 16L * 1024 * 1024;

    internal TimeSpan StagingCheckpointInterval { get; init; } = TimeSpan.FromSeconds(2);
}

internal enum PatchEnginePhase
{
    /// <summary>Finishing a commit interrupted by a crash (journal replay).</summary>
    Recovering,
    /// <summary>Hashing local files (or reading their cached chunk lists).</summary>
    Indexing,
    Planning,
    /// <summary>Copying chunks that already exist locally into staging.</summary>
    Staging,
    Downloading,
    /// <summary>Hashing every staged file.</summary>
    Verifying,
    Committing,
    Complete,
}

/// <summary>
/// Engine progress. While <see cref="PatchEnginePhase.Indexing"/>, the file counts are files indexed and
/// <see cref="BytesHashed"/> is what had to be read (cache misses). From <see cref="PatchEnginePhase.Staging"/> on,
/// the file counts are staged files (verified ones while verifying) and the byte counts are staged bytes:
/// <see cref="BytesComplete"/> of <see cref="BytesTotal"/> = resumed + copied from local files + written from
/// downloaded chunks. <see cref="BytesDownloaded"/> is the compressed size of the chunks downloaded so far.
/// </summary>
internal readonly record struct PatchEngineProgress(PatchEnginePhase Phase)
{
    public int FilesComplete { get; init; }
    public int FilesTotal { get; init; }
    public long BytesComplete { get; init; }
    public long BytesTotal { get; init; }
    public long BytesDownloaded { get; init; }
    public long BytesFromLocal { get; init; }
    public long BytesResumed { get; init; }
    public long BytesHashed { get; init; }
    public string? CurrentFile { get; init; }
}

/// <summary>Outcome of a successful <see cref="Client.ChunkFerryClient.PatchAsync"/> (failures throw).</summary>
public sealed class PatchResult
{
    public bool Success { get; init; }
    public string Message { get; init; } = "";
    public IReadOnlyList<PatchWarning> Warnings { get; init; } = [];
    public TimeSpan ElapsedTime { get; init; }

    /// <summary>The plan that was executed (after local copies that failed their re-hash were moved to the fetch).</summary>
    public required PlanSummary Summary { get; init; }

    /// <summary>
    /// Manifest path → decision for every file of the release (e.g. <see cref="FileDecision.SkipLocallyModified"/> for an
    /// <c>UpdateIfNotModified</c> file the player edited, which was kept), and for each file of the installed release that this
    /// one no longer lists and that was deleted or kept because the player changed it.
    /// </summary>
    public IReadOnlyDictionary<string, FileDecision> Decisions { get; init; } = new Dictionary<string, FileDecision>();

    /// <summary>Bytes received from the CDN (range bodies, including coalesced gap bytes and any refetch).</summary>
    public long BytesDownloaded { get; init; }

    /// <summary>Bytes copied from local files instead of downloaded.</summary>
    public long BytesFromLocal { get; init; }

    /// <summary>Bytes already staged and verified by an interrupted earlier run.</summary>
    public long BytesResumed { get; init; }

    public int FilesCommitted { get; init; }
    public int FilesDeleted { get; init; }

    /// <summary>Chunk indices delivered by the fetcher in this run (tests).</summary>
    internal IReadOnlyCollection<int> FetchedChunks { get; init; } = [];
}

/// <summary>What <see cref="PatchEngine.ScanAsync"/> found: the plan, the free bytes on the install volume, whether a
/// pending commit was completed first, and the non-fatal warnings.</summary>
internal sealed record ScanOutcome(PatchPlan Plan, long FreeSpaceBytes, bool RecoveredInterruptedCommit, IReadOnlyList<PatchWarning> Warnings);

/// <summary>Chunks could not be downloaded after every retry. Nothing was committed; staging is kept for the next run.</summary>
public sealed class PatchDownloadException(int undeliveredChunks, Exception first)
    : IOException($"{undeliveredChunks} chunk(s) could not be downloaded: {first.Message}", first)
{
    public int UndeliveredChunks { get; } = undeliveredChunks;
}

/// <summary>Some files could not be installed during commit. Other files may already be updated. Retry before launching.</summary>
public sealed class PatchIncompleteException(IReadOnlyList<string> paths)
    : IOException($"The update is incomplete. Retry before launching to install {string.Join(", ", paths)}.")
{
    /// <summary>Manifest paths whose replacements could not be committed.</summary>
    public IReadOnlyList<string> Paths { get; } = paths;
}

/// <summary>
/// A staged file failed its SHA-256 check, even after it was downloaded again. Nothing was committed. (Derives from
/// <see cref="Exception"/>: <see cref="InvalidDataException"/> is sealed.)
/// </summary>
public sealed class PatchVerificationException(string path)
    : Exception($"Staged file '{path}' does not match its SHA-256 after a full refetch.")
{
    public string Path { get; } = path;
}
