using ChunkFerry.Common.Manifest;
using ChunkFerry.Common.Release;
using ChunkFerry.SDK.Engine;
using ChunkFerry.SDK.Index;
using ChunkFerry.SDK.Install;
using ChunkFerry.SDK.Internal;
using ChunkFerry.SDK.Planning;

namespace ChunkFerry.SDK.Commit;

/// <param name="Moved">Moves performed by this replay.</param>
/// <param name="AlreadyApplied">Moves an interrupted replay already did (source gone, target present).</param>
/// <param name="Deleted">Files deleted by this replay; missing targets are not counted.</param>
/// <param name="Inconsistent">Move targets that do not hold the new file: staged file missing or damaged, or a link on the way.</param>
/// <param name="OldNamesDeleted">The subset of deletes performed after installing a file under its new spelling.</param>
internal sealed record ReplayResult(int Moved, int AlreadyApplied, int Deleted, IReadOnlyList<string> Inconsistent,
    IReadOnlyList<string> OldNamesDeleted);

/// <summary>
/// A commit journal exists but could not be finished (typically a file held open by the game); the next run finishes it.
/// </summary>
/// <remarks>
/// <see cref="Exception.InnerException"/> is the original error, or null when a read-only operation found the journal.
/// </remarks>
public sealed class PendingCommitException : IOException
{
    public PendingCommitException(Exception inner)
        : base($"An update is half-applied and could not be finished: {inner.Message} Close the game and run again.", inner)
    {
    }

    /// <summary>A read-only operation found a pending commit and left it alone.</summary>
    public PendingCommitException(string message) : base(message)
    {
    }
}

/// <summary>The pending commit journal deletes a path outside the managed files; nothing was changed and the journal is kept.</summary>
/// <remarks>A consistency check on the engine's own output, not a security boundary.</remarks>
public sealed class UnsafeCommitJournalException(string path)
    : IOException($"The pending commit journal deletes '{path}', which is outside the managed files; nothing was changed. " +
        "Inspect or remove .chunkferry/journal.json.")
{
    /// <summary>The offending delete path.</summary>
    public string Path { get; } = path;
}

/// <summary>
/// Applies a commit journal idempotently in this order: deletes, moves, old names, install state, staging removal, journal
/// deletion. Replaying after a crash at any point converges; once the journal exists there is no cancellation.
/// </summary>
/// <remarks>
/// The caller holds the <see cref="InstallLock"/> and has closed every <c>.part</c> handle. Conflicts throw
/// <see cref="InstallPathConflictException"/> and I/O errors <see cref="PendingCommitException"/>; both keep the
/// journal, staging and state so the next start retries.
/// </remarks>
internal static class JournalReplayer
{
    private const string JournalWarningPath = ".chunkferry/journal.json";
    private const string CacheWarningPath = ".chunkferry/chunkcache.bin";

    /// <summary>
    /// Replays <c>.chunkferry/journal.json</c> if present; must run before anything else on start. Returns null when
    /// there is no journal or it was discarded.
    /// </summary>
    /// <remarks>
    /// A corrupt journal is discarded with a warning: each file is then wholly old or wholly new, so the state version
    /// is cleared to force a re-check. A leftover <c>journal.json.tmp</c> means the commit was never decided and is deleted.
    /// </remarks>
    /// <exception cref="InstallPathConflictException">A move target is blocked; the journal is kept.</exception>
    /// <exception cref="PendingCommitException">An I/O error stopped the replay; the journal is kept.</exception>
    public static Task<ReplayResult?> ReplayIfPresentAsync(string installRoot, ChunkCache? cache, IList<PatchWarning> warnings) =>
        ReplayIfPresentAsync(installRoot, cache, warnings, hook: null);

    public static async Task<ReplayResult?> ReplayIfPresentAsync(string installRoot, ChunkCache? cache,
        IList<PatchWarning> warnings, IPatchFaultHook? hook, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(warnings);
        var tmp = InstallLayout.JournalPath(installRoot) + ".tmp";
        if (File.Exists(tmp)) File.Delete(tmp);
        var journal = CommitJournalStore.TryRead(installRoot, out var warning);
        if (journal is null)
        {
            if (warning is null) return null;
            warnings.Add(new PatchWarning(JournalWarningPath, warning));
            await DiscardCorruptAsync(installRoot, hook).ConfigureAwait(false);
            return null;
        }

        var result = await ReplayAsync(installRoot, journal, cache, hook, warnings, time, recovering: true).ConfigureAwait(false);
        foreach (var path in result.Inconsistent)
        {
            warnings.Add(new PatchWarning(path,
                "Interrupted commit: the new file is missing or damaged; the install version was cleared, so the next update downloads it again."));
        }
        return result;
    }

    /// <summary>
    /// Validates and applies <paramref name="journal"/>; the engine calls this right after writing it, so a normal
    /// commit takes the crash-recovery path.
    /// </summary>
    /// <param name="time">Clock for the chunk cache's racy-entry rule.</param>
    /// <param name="recovering">The journal is from an earlier run: files may have changed since they were verified, so
    /// moves are hashed again, and a file the player changed since (<see cref="JournalMove.Replaces"/>, or a delete whose
    /// file no longer matches its recorded hash) is kept.</param>
    /// <exception cref="InvalidDataException">The journal is invalid; nothing was changed.</exception>
    /// <exception cref="UnsafeCommitJournalException">A delete is outside the managed files; nothing was changed.</exception>
    /// <exception cref="InstallPathConflictException">A move target is blocked; the journal is kept.</exception>
    /// <exception cref="PendingCommitException">An I/O error stopped the replay; the journal is kept.</exception>
    public static async Task<ReplayResult> ReplayAsync(string installRoot, CommitJournal journal, ChunkCache? cache,
        IPatchFaultHook? hook, IList<PatchWarning>? warnings = null, TimeProvider? time = null, bool recovering = false)
    {
        ArgumentNullException.ThrowIfNull(journal);
        if (!CommitJournalStore.TryValidate(installRoot, journal, out var valid, out var problem))
            throw new InvalidDataException($"Invalid commit journal: {problem}.");
        await EnsureDeletesManagedAsync(installRoot, valid).ConfigureAwait(false);

        try
        {
            return await ApplyAsync(installRoot, valid, cache, hook, warnings, time ?? TimeProvider.System, recovering).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && ex is not PendingCommitException)
        {
            // A file held open by the game fails with a sharing violation or access denied; the journal stays.
            throw new PendingCommitException(ex);
        }
    }

    // Consistency check, not a security boundary (whoever can write the journal can write the install): every planned
    // delete is in the release's managed set or the previous state's managed files. Only rules mode is checked; exact
    // mode also deletes files blocking a new path, which need not be listed.
    private static async Task EnsureDeletesManagedAsync(string installRoot, CommitJournal journal)
    {
        if (journal.Deletes.Count == 0 || journal.Managed is not { Mode: ManagedMode.Rules } managed) return;
        var scope = ManagedScope.Create(managed, []);
        HashSet<string>? previous = null;
        foreach (var delete in journal.Deletes)
        {
            if (scope.Contains(delete)) continue;
            if (previous is null)
            {
                var (state, _) = await InstallState.LoadAsync(installRoot, CancellationToken.None).ConfigureAwait(false);
                previous = new HashSet<string>(state.ManagedFiles, StringComparer.OrdinalIgnoreCase);
            }
            if (!previous.Contains(delete)) throw new UnsafeCommitJournalException(delete);
        }
    }

    private static async Task<ReplayResult> ApplyAsync(string installRoot, CommitJournal journal, ChunkCache? cache,
        IPatchFaultHook? hook, IList<PatchWarning>? warnings, TimeProvider time, bool recovering)
    {
        var (previous, _) = await InstallState.LoadAsync(installRoot, CancellationToken.None).ConfigureAwait(false);
        int moved = 0, alreadyApplied = 0, deleted = 0;
        var inconsistent = new List<string>();
        var kept = new List<string>();
        // Once the state is saved every delete was done: a file there now is the player's.
        var stateSaved = recovering && previous.UpdatedUtc is { } savedAt && savedAt == journal.State.UpdatedUtc
            && previous.ManifestSha256 == journal.State.ManifestSha256;
        var deletes = stateSaved ? [] : journal.Deletes;

        // Deletes first: a file replaced by a same-named directory must be gone before the move.
        foreach (var delete in deletes)
        {
            var path = ManifestPath.Resolve(installRoot, delete);
            if (InstallPathGuard.FindLink(installRoot, delete, includeLeaf: true) is { } link)
            {
                // Never delete a link or through one.
                warnings?.Add(new PatchWarning(delete, $"Not deleted: '{link}' is a symbolic link or junction.",
                    PatchWarningCodes.LinkInPath));
            }
            // File.Exists is false for a directory: only regular files are ever deleted.
            else if (File.Exists(path) && recovering && previous.OriginalHashes.TryGetValue(delete, out var installed)
                && !FileHash.Matches(path, installed))
            {
                warnings?.Add(new PatchWarning(delete, $"Kept '{delete}': the release no longer has it, but it was modified locally.",
                    PatchWarningCodes.DroppedFileKept));
            }
            else if (File.Exists(path))
            {
                ClearReadOnly(path);
                File.Delete(path);
                deleted++;
            }
            cache?.Remove(delete);
            hook?.At(FaultPoints.Delete);
        }
        // Prune emptied directories, also on a re-run when the file is already gone.
        foreach (var delete in journal.Deletes)
        {
            if (InstallPathGuard.FindLink(installRoot, delete, includeLeaf: true) is null
                && !File.Exists(ManifestPath.Resolve(installRoot, delete)))
                PruneEmptyParents(installRoot, delete);
        }

        foreach (var move in journal.Moves)
        {
            var from = CommitJournalStore.ResolveStaged(installRoot, move.From);
            var to = ManifestPath.Resolve(installRoot, move.To);
            if (InstallPathGuard.FindLink(installRoot, move.To, includeLeaf: false) is { } link)
            {
                // A link appeared since the preflight: skip it and clear the version so the next run re-checks.
                warnings?.Add(new PatchWarning(move.To, $"Not committed: '{link}' is a symbolic link or junction.",
                    PatchWarningCodes.LinkInPath));
                inconsistent.Add(move.To);
            }
            else if (recovering && ChangedByPlayer(to, move))
            {
                warnings?.Add(new PatchWarning(move.To, $"Kept '{move.To}': it was changed after the update was interrupted.",
                    PatchWarningCodes.ChangedDuringUpdate));
                // The staged file is still there: it was never installed, so its hash is not the base of the player's file.
                if (File.Exists(from)) kept.Add(move.To);
            }
            else if (File.Exists(from) && (!recovering || FileHash.Matches(from, move.Sha256)))
            {
                EnsureTargetUsable(installRoot, move.To, to);
                Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                ClearReadOnly(to);
                File.Move(from, to, overwrite: true);
                moved++;
            }
            // A staged file is gone: an interrupted replay moved it, or another program (a virus scanner) removed it. Only
            // the target's content tells which.
            else if (!File.Exists(from) && File.Exists(to) && FileHash.Matches(to, move.Sha256))
            {
                alreadyApplied++;
            }
            else
            {
                inconsistent.Add(move.To);
            }
            cache?.Remove(move.To);
            hook?.At(FaultPoints.Move);
        }

        List<string>? oldNamesDeleted = null;
        if (!stateSaved && journal.OldNames is { Count: > 0 } oldNames)
        {
            var current = new Dictionary<string, string>(ManifestPath.PortableComparer);
            foreach (var path in journal.State.ManagedFiles) current.TryAdd(path, path);
            foreach (var old in oldNames)
            {
                // The new file must be there under its own name, or the two names could be one file.
                if (current.TryGetValue(old, out var now) && !InstallPathGuard.ExistsWithExactName(installRoot, now)) continue;
                var path = ManifestPath.Resolve(installRoot, old);
                if (!File.Exists(path) || !InstallPathGuard.ExistsWithExactName(installRoot, old)
                    || InstallPathGuard.IsLinkOrUnderLink(installRoot, old)
                    || !previous.OriginalHashes.TryGetValue(old, out var installed)) continue;
                if (!FileHash.Matches(path, installed))
                {
                    warnings?.Add(new PatchWarning(old, $"Kept '{old}': the release no longer has it, but it was modified locally.",
                        PatchWarningCodes.DroppedFileKept));
                    continue;
                }
                ClearReadOnly(path);
                File.Delete(path);
                deleted++;
                (oldNamesDeleted ??= []).Add(old);
                PruneEmptyParents(installRoot, old);
            }
        }

        // The moves and deletes must be durable before the state records the new version and the journal goes.
        if (!OperatingSystem.IsWindows())
            DirectorySync.FlushAll(DirectorySync.ParentsOf(installRoot,
                journal.Deletes.Concat(journal.Moves.Select(m => m.To)).Concat(journal.OldNames ?? [])));

        // Uncommitted moves keep their previous base hash, if any: the new one describes bytes that are not on disk.
        var state = inconsistent.Count + kept.Count == 0 ? journal.State : journal.State with
        {
            Version = inconsistent.Count == 0 ? journal.State.Version : null,
            ManagedFiles = [.. journal.State.ManagedFiles, .. OldNamesStillNeeded(installRoot, journal, inconsistent)],
            OriginalHashes = WithPreviousHashes(journal.State.OriginalHashes, [.. inconsistent, .. kept], previous),
        };
        await state.SaveAsync(installRoot, CancellationToken.None).ConfigureAwait(false);
        DirectorySync.Flush(InstallLayout.StateDir(installRoot));
        hook?.At(FaultPoints.StateSaved);

        Finish(installRoot, cache, hook, warnings, time);
        return new ReplayResult(moved, alreadyApplied, deleted, inconsistent, oldNamesDeleted ?? []);
    }

    /// <summary>Whether a file the player may edit is neither what the journal found on disk nor the new file. A missing
    /// one is not: it is installed as in any update.</summary>
    private static bool ChangedByPlayer(string to, JournalMove move)
    {
        if (move.Replaces is null) return false;
        if (InstallPathGuard.IsLink(to)) return true;
        if (!File.Exists(to)) return false;
        try
        {
            var hash = FileHash.Compute(to);
            return !FileHash.Same(hash, move.Replaces) && !FileHash.Same(hash, move.Sha256);
        }
        catch (UnauthorizedAccessException)
        {
            return true; // unreadable: it cannot be shown to be ours
        }
    }

    /// <summary>Old names whose new file was not installed: they stay managed, so that the next update deletes them.</summary>
    private static IEnumerable<string> OldNamesStillNeeded(string installRoot, CommitJournal journal, IReadOnlyCollection<string> inconsistent)
    {
        var missing = new HashSet<string>(inconsistent, ManifestPath.PortableComparer);
        return (journal.OldNames ?? []).Where(old => missing.Contains(old) && InstallPathGuard.ExistsWithExactName(installRoot, old));
    }

    private static Dictionary<string, string> WithPreviousHashes(IReadOnlyDictionary<string, string> hashes,
        IReadOnlyCollection<string> paths, InstallState previous)
    {
        var kept = new Dictionary<string, string>(hashes, StringComparer.OrdinalIgnoreCase);
        foreach (var path in paths)
        {
            if (previous.OriginalHashes.TryGetValue(path, out var hash)) kept[path] = hash;
            else kept.Remove(path);
        }
        return kept;
    }

    // Idempotent: a crash here repeats the discard on the next start. The journal is deleted last.
    private static async Task DiscardCorruptAsync(string installRoot, IPatchFaultHook? hook)
    {
        var (state, _) = await InstallState.LoadAsync(installRoot, CancellationToken.None).ConfigureAwait(false);
        // A corrupt or missing state already loads as Version = null.
        if (state.Version is not null)
            await (state with { Version = null }).SaveAsync(installRoot, CancellationToken.None).ConfigureAwait(false);
        hook?.At(FaultPoints.StateSaved);
        Finish(installRoot, cache: null, hook, warnings: null, TimeProvider.System);
    }

    private static void Finish(string installRoot, ChunkCache? cache, IPatchFaultHook? hook, IList<PatchWarning>? warnings,
        TimeProvider time)
    {
        if (cache is not null) SaveCache(installRoot, cache, warnings, time);
        var staging = InstallLayout.StagingDir(installRoot);
        if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
        hook?.At(FaultPoints.Cleanup);
        File.Delete(InstallLayout.JournalPath(installRoot));
    }

    // Failing to save never stops a commit; the stale file on disk is deleted so the next run re-indexes.
    private static void SaveCache(string installRoot, ChunkCache cache, IList<PatchWarning>? warnings, TimeProvider time)
    {
        var path = InstallLayout.ChunkCachePath(installRoot);
        try
        {
            cache.Save(path, time.GetUtcNow().UtcDateTime);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            try
            {
                ClearReadOnly(path);
                File.Delete(path);
            }
            catch (Exception deleteEx) when (deleteEx is IOException or UnauthorizedAccessException) { }
            warnings?.Add(new PatchWarning(CacheWarningPath, $"Could not save the chunk cache: {ex.Message}"));
        }
    }

    // Removes an empty directory at the target; throws when a directory remains there or a file blocks a parent.
    private static void EnsureTargetUsable(string installRoot, string relative, string full)
    {
        if (InstallPathGuard.IsEmptyRealDirectory(full))
            Directory.Delete(full, recursive: false);
        if (Directory.Exists(full))
            throw new InstallPathConflictException(relative, relative,
                $"Cannot commit file '{relative}': a directory of that name exists in the install.") { DuringCommit = true };

        for (int i = relative.IndexOf('/'); i >= 0; i = relative.IndexOf('/', i + 1))
        {
            var parent = relative[..i];
            if (File.Exists(ManifestPath.Resolve(installRoot, parent)))
                throw new InstallPathConflictException(relative, parent,
                    $"Cannot commit file '{relative}': '{parent}' is an existing file where a directory is needed.") { DuringCommit = true };
        }
    }

    // Stops at the first directory that is not empty, is a link, or cannot be removed. Delete paths never lie under
    // .chunkferry/, so the state directory is never touched.
    private static void PruneEmptyParents(string installRoot, string relative)
    {
        for (int i = relative.LastIndexOf('/'); i > 0; i = relative.LastIndexOf('/', i - 1))
        {
            var full = ManifestPath.Resolve(installRoot, relative[..i]);
            if (!InstallPathGuard.IsEmptyRealDirectory(full)) return;
            try { Directory.Delete(full, recursive: false); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return; }
        }
    }

    // On Windows a read-only target would fail the overwrite or delete on every start.
    private static void ClearReadOnly(string path)
    {
        // Attributes set on a link change its target, possibly outside the install.
        if (InstallPathGuard.IsLink(path)) return;
        try
        {
            var attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.ReadOnly) != 0 && (attributes & FileAttributes.Directory) == 0)
                File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { }
    }
}
