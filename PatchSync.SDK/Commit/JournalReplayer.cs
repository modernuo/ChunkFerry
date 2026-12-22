using PatchSync.Common.Manifest;
using PatchSync.Common.Release;
using PatchSync.SDK.Engine;
using PatchSync.SDK.Index;
using PatchSync.SDK.Install;
using PatchSync.SDK.Internal;
using PatchSync.SDK.Planning;

namespace PatchSync.SDK.Commit;

/// <param name="Moved">Moves performed by this replay.</param>
/// <param name="AlreadyApplied">Moves found already done (source gone, target present) by an earlier, interrupted replay.</param>
/// <param name="Deleted">Files actually deleted by this replay (a missing delete target is not counted).</param>
/// <param name="Inconsistent">Move targets whose source and target were both missing, or that were not committed
/// because a directory on the way is a symlink or junction.</param>
internal sealed record ReplayResult(int Moved, int AlreadyApplied, int Deleted, IReadOnlyList<string> Inconsistent);

/// <summary>
/// A decided commit (the journal exists) could not be finished because of an I/O error, typically a file held open by
/// the running game. The update is half-applied: the journal, staging and state are kept, and the next run finishes
/// the commit once the blocker is gone. <see cref="Exception.InnerException"/> is the original error; it is null when a
/// read-only operation (<see cref="Client.PatchSyncClient.VerifyAsync"/>) found the journal and did not try to finish it.
/// </summary>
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

/// <summary>
/// The pending commit journal deletes a path outside the release's managed set and outside the previous install's
/// managed files (D7). This is a consistency check on the engine's own output, not a security boundary: such a journal
/// was not written by this engine for this install, so it is neither applied nor silently discarded. Nothing was
/// changed and the journal is kept.
/// </summary>
public sealed class UnsafeCommitJournalException(string path)
    : IOException($"The pending commit journal deletes '{path}', which is outside the managed files; nothing was changed. " +
        "Inspect or remove .patchsync/journal.json.")
{
    /// <summary>The offending delete path.</summary>
    public string Path { get; } = path;
}

/// <summary>
/// Applies a commit journal idempotently: deletes (pruning directories they leave empty), then moves, then the
/// install state, then staging removal, and
/// the journal deletion last. Every step can be repeated after a crash at any point, so replaying until the journal
/// is gone always converges to the committed state. There is no cancellation: once the journal exists, the commit
/// runs to completion.
/// </summary>
/// <remarks>
/// The caller holds the <see cref="InstallLock"/> and has closed every <c>.part</c> handle (disposed its
/// <c>StagingArea</c>) before replaying; an open handle would make the moves or the staging removal fail.
/// An empty real directory at a move target is removed (non-recursively) first. A non-empty directory (or a link) at
/// a move target, or a file where a parent directory of the target must be created, throws
/// <see cref="InstallPathConflictException"/> (with <see cref="InstallPathConflictException.DuringCommit"/> set); any
/// I/O error while applying the journal is wrapped in <see cref="PendingCommitException"/>. Both leave the journal,
/// staging and state in place, so the next start retries (and converges once the blocker is removed).
/// </remarks>
internal static class JournalReplayer
{
    private const string JournalWarningPath = ".patchsync/journal.json";
    private const string CacheWarningPath = ".patchsync/chunkcache.bin";

    /// <summary>
    /// Replays <c>.patchsync/journal.json</c> if one exists (D10: before anything else on start). Returns
    /// <see langword="null"/> when there is no journal or it was discarded. A corrupt or invalid journal is discarded
    /// with a warning; by construction each file is then wholly old or wholly new, so the install state's
    /// <see cref="InstallState.Version"/> is cleared (forcing a re-check), staging is wiped and the journal deleted.
    /// Inconsistent moves (neither side present) are reported as warnings. A leftover <c>journal.json.tmp</c> (a write
    /// that never completed, so the commit was never decided) is deleted first.
    /// </summary>
    /// <exception cref="InstallPathConflictException">A move target is blocked; the journal is kept for the next start.</exception>
    /// <exception cref="PendingCommitException">An I/O error stopped the replay; the journal is kept for the next start.</exception>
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

        var result = await ReplayAsync(installRoot, journal, cache, hook, warnings, time).ConfigureAwait(false);
        foreach (var path in result.Inconsistent)
        {
            warnings.Add(new PatchWarning(path,
                "Interrupted commit: neither the staged file nor the target exists; the install version was cleared."));
        }
        return result;
    }

    /// <summary>
    /// Applies <paramref name="journal"/>. It is validated first (as <see cref="CommitJournalStore.TryRead"/> does);
    /// an invalid journal throws before anything is touched. The engine calls this right after
    /// <see cref="CommitJournalStore.WriteAsync"/>: the same code path as crash recovery.
    /// </summary>
    /// <param name="warnings">Receives a warning when the chunk cache cannot be saved (the commit still completes).</param>
    /// <param name="time">Clock for the chunk cache's racy-entry rule; <see cref="TimeProvider.System"/> by default.</param>
    /// <exception cref="InvalidDataException">The journal is invalid; nothing was changed.</exception>
    /// <exception cref="UnsafeCommitJournalException">A delete is outside the managed files; nothing was changed and the
    /// journal is kept.</exception>
    /// <exception cref="InstallPathConflictException">A move target is blocked; the journal is kept.</exception>
    /// <exception cref="PendingCommitException">An I/O error stopped the replay; the journal is kept.</exception>
    public static async Task<ReplayResult> ReplayAsync(string installRoot, CommitJournal journal, ChunkCache? cache,
        IPatchFaultHook? hook, IList<PatchWarning>? warnings = null, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(journal);
        if (!CommitJournalStore.TryValidate(installRoot, journal, out var valid, out var problem))
            throw new InvalidDataException($"Invalid commit journal: {problem}.");
        await EnsureDeletesManagedAsync(installRoot, valid).ConfigureAwait(false);

        try
        {
            return await ApplyAsync(installRoot, valid, cache, hook, warnings, time ?? TimeProvider.System).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && ex is not PendingCommitException)
        {
            // A move or delete onto a file held open (the game is running) fails with a sharing violation or, for
            // a replace, access denied. The journal is still there, so the next run finishes the commit.
            throw new PendingCommitException(ex);
        }
    }

    /// <summary>
    /// Engine-consistency check, not a security boundary (whoever can write the journal can write the install): every
    /// delete the engine plans is inside the release's managed set or the previous install's managed files (the state
    /// on disk before this commit saves its own), so a journal that says otherwise did not come from this engine for
    /// this install and is not applied. Only <c>rules</c> journals are checked: in <c>exact</c> mode the scope is the
    /// listed paths, and the engine's planned deletes there are the listed tombstones plus files that block a new
    /// path (previously managed by this install), which are not all listed paths.
    /// </summary>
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
        IPatchFaultHook? hook, IList<PatchWarning>? warnings, TimeProvider time)
    {
        int moved = 0, alreadyApplied = 0, deleted = 0;
        var inconsistent = new List<string>();

        // Deletes first: a file being replaced by a directory of the same name must be gone before the move (its
        // bytes, if reused, were copied into staging before the journal was written).
        foreach (var delete in journal.Deletes)
        {
            var path = ManifestPath.Resolve(installRoot, delete);
            if (InstallPathGuard.FindLink(installRoot, delete, includeLeaf: true) is { } link)
            {
                // Never delete through (or a) link: what it points at is not the managed file.
                warnings?.Add(new PatchWarning(delete, $"Not deleted: '{link}' is a symbolic link or junction.",
                    PatchWarningCodes.LinkInPath));
            }
            // File.Exists is false for a directory: only regular files are ever deleted.
            else if (File.Exists(path))
            {
                ClearReadOnly(path);
                File.Delete(path);
                deleted++;
            }
            cache?.Remove(delete);
            hook?.At(FaultPoints.Delete);
        }
        // Directories emptied by the deletes go too (also on a re-run after a crash, when the file is already gone).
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
                // A link appeared on the way since the preflight: moving would write outside the root. No I/O at all;
                // the state's version is cleared so the next run re-checks (and its preflight refuses the link).
                warnings?.Add(new PatchWarning(move.To, $"Not committed: '{link}' is a symbolic link or junction.",
                    PatchWarningCodes.LinkInPath));
                inconsistent.Add(move.To);
            }
            else if (File.Exists(from))
            {
                EnsureTargetUsable(installRoot, move.To, to);
                Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                ClearReadOnly(to);
                File.Move(from, to, overwrite: true);
                moved++;
            }
            else if (File.Exists(to))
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

        // The moves and deletes must be durable before the state records the new version and the journal goes.
        if (!OperatingSystem.IsWindows())
            DirectorySync.FlushAll(journal.Deletes.Concat(journal.Moves.Select(m => m.To))
                .Select(p => Path.GetDirectoryName(ManifestPath.Resolve(installRoot, p))!));

        // A move that was not committed must not leave its target's base hash behind: the bytes it describes are not
        // on disk. Without a base the file is staged if missing and kept (no-base-hash) if present.
        var state = inconsistent.Count == 0 ? journal.State : journal.State with
        {
            Version = null,
            OriginalHashes = WithoutKeys(journal.State.OriginalHashes, inconsistent),
        };
        await state.SaveAsync(installRoot, CancellationToken.None).ConfigureAwait(false);
        DirectorySync.Flush(InstallLayout.StateDir(installRoot));
        hook?.At(FaultPoints.StateSaved);

        Finish(installRoot, cache, hook, warnings, time);
        return new ReplayResult(moved, alreadyApplied, deleted, inconsistent);
    }

    private static Dictionary<string, string> WithoutKeys(IReadOnlyDictionary<string, string> hashes, IReadOnlyCollection<string> paths)
    {
        var kept = new Dictionary<string, string>(hashes, StringComparer.OrdinalIgnoreCase);
        foreach (var path in paths) kept.Remove(path);
        return kept;
    }

    /// <summary>
    /// Discards a corrupt journal: clears the state version, wipes staging, deletes the journal last. Every step is
    /// idempotent, so a crash here repeats the discard on the next start.
    /// </summary>
    private static async Task DiscardCorruptAsync(string installRoot, IPatchFaultHook? hook)
    {
        var (state, _) = await InstallState.LoadAsync(installRoot, CancellationToken.None).ConfigureAwait(false);
        // A corrupt or missing state file already loads as Version = null; it is left for the engine to report.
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

    /// <summary>
    /// The cache is an optimisation: failing to save it never stops a commit. The file on disk may still list the
    /// replaced files under their old size and mtime, so it is deleted if possible (the next run re-indexes).
    /// </summary>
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

    /// <summary>
    /// Removes an empty real directory at the target (non-recursive), and throws
    /// <see cref="InstallPathConflictException"/> when another directory exists at the target or a file exists at any
    /// parent component of it. Only components under the install root are checked (the manifest path's own prefixes),
    /// and the file system's name comparison is used, so it is case-insensitive where the file system is.
    /// </summary>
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

    /// <summary>
    /// Removes the now-empty parent directories of a deleted file, deepest first, up to (not including) the install
    /// root. Non-recursive: it stops at the first directory that is not empty, is a link, or cannot be removed. Delete
    /// paths never lie under <c>.patchsync/</c> (<see cref="ManifestPath"/>), so the state directory is never touched.
    /// </summary>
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

    /// <summary>A read-only target would make the overwrite or delete fail (on Windows) on every start.</summary>
    private static void ClearReadOnly(string path)
    {
        // Setting attributes on a link would change the file it points at, possibly outside the install.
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
