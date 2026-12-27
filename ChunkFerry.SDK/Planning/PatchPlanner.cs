using ChunkFerry.Common.Hashing;
using ChunkFerry.Common.Manifest;
using ChunkFerry.Common.Release;
using ChunkFerry.SDK.Commit;
using ChunkFerry.SDK.Engine;
using ChunkFerry.SDK.Fetch;
using ChunkFerry.SDK.Index;
using ChunkFerry.SDK.Install;
using ChunkFerry.SDK.Release;
using ChunkFerry.SDK.Staging;

namespace ChunkFerry.SDK.Planning;

/// <summary>
/// A target path collides with the install the other way round: the release wants a file where a directory
/// exists, or a directory where a file exists (compared case-insensitively). Thrown before anything is downloaded, or
/// while finishing a pending commit (<see cref="DuringCommit"/>).
/// </summary>
public sealed class InstallPathConflictException : InvalidOperationException
{
    public InstallPathConflictException(string path, string existing, string message) : base(message)
    {
        Path = path;
        Existing = existing;
    }

    /// <summary>The target manifest path that cannot be created.</summary>
    public string Path { get; }

    /// <summary>The existing install path (file or directory) it collides with.</summary>
    public string Existing { get; }

    /// <summary>
    /// Raised while applying a commit journal (the update is half-applied and finishes on the next run once the
    /// path is cleared), rather than by the planner or preflight before anything was changed.
    /// </summary>
    public bool DuringCommit { get; init; }
}

/// <summary>
/// Pure planner (no I/O): release + local chunk index + install state + staging snapshot → <see cref="PatchPlan"/>.
/// </summary>
internal static class PatchPlanner
{
    /// <summary>
    /// Decides every release file, in order:
    /// <list type="number">
    /// <item><c>Delete</c> → only a file this client installed is deleted: one with a recorded hash in
    /// <see cref="InstallState.OriginalHashes"/>. Local hash == recorded → <see cref="FileDecision.Delete"/>; local ≠
    /// recorded (the player edited it) → <see cref="FileDecision.SkipLocallyModified"/> with a
    /// <see cref="PatchWarningCodes.DroppedFileKept"/> warning, whatever the options. An absent file, or one with no recorded hash (the player's),
    /// → <see cref="FileDecision.UpToDate"/>. Delete tombstones match no other rule.</item>
    /// <item>The file exists and its hash equals the manifest SHA-256 → <see cref="FileDecision.UpToDate"/>.</item>
    /// <item><c>CreateOnly</c> and the file exists → <see cref="FileDecision.SkipCreateOnly"/>.</item>
    /// <item><c>UpdateIfNotModified</c> and the file exists (so, by rule 2, it differs from the target): its base is
    /// <see cref="InstallState.OriginalHashes"/>[path] (the hash the engine last committed or found up to date), else
    /// <see cref="ReleaseFile.BaseHash"/>. Local hash == base → <see cref="FileDecision.Stage"/>. Local ≠ base →
    /// <see cref="FileDecision.SkipLocallyModified"/>. No base → <see cref="FileDecision.SkipLocallyModified"/> with a
    /// <see cref="PatchWarningCodes.NoBaseHash"/> warning (the file's provenance is unknown, so the player's copy is
    /// kept). With <see cref="PlannerOptions.RestoreLocallyModified"/> (repair only) both skips become
    /// <see cref="FileDecision.Stage"/>. A missing file is always staged.</item>
    /// <item>Otherwise <see cref="FileDecision.Stage"/>.</item>
    /// </list>
    /// Then every file the previous install managed that the release does not list at all is decided by rule 1, as if it had a
    /// <c>Delete</c> entry (<see cref="DecideUnlisted"/>).
    /// "Exists" means present in <paramref name="local"/>. Staged files are planned from their chunk list,
    /// whatever their <see cref="ReleaseFile.Format"/>.
    /// </summary>
    /// <exception cref="InstallPathConflictException">A target path collides with an existing file or directory the other way round.</exception>
    public static PatchPlan Plan(LoadedRelease release, LocalChunkIndex local, StagingSnapshot staged, InstallState state, PlannerOptions options)
    {
        ArgumentNullException.ThrowIfNull(release);
        ArgumentNullException.ThrowIfNull(local);
        ArgumentNullException.ThrowIfNull(staged);
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(options);

        release = UpdatePatches.Apply(release, local);
        var files = release.Manifest.Files;
        CheckPathConflicts(files, local);

        var decisions = new Dictionary<string, FileDecision>(files.Count, StringComparer.Ordinal);
        var stagedPlans = new List<FilePlan>();
        var deletes = new List<string>();
        var warnings = new List<PatchWarning>();

        for (int i = 0; i < files.Count; i++)
        {
            var file = files[i];
            var decision = Decide(file, local, state, options, warnings);
            decisions[file.Path] = decision;
            if (decision == FileDecision.Delete)
            {
                deletes.Add(file.Path);
            }
            else if (decision == FileDecision.Stage)
            {
                stagedPlans.Add(PlanFile(i, file, release, local, staged));
            }
        }
        DecideUnlisted(release, local, state, decisions, deletes, warnings);

        return Build(release, stagedPlans, deletes, decisions, warnings, options.Fetch);
    }

    /// <summary>
    /// Files that this client installed and the release does not list, not even as <c>Delete</c>: the builder drops the entry
    /// of a path that became a folder (or the other way round), and a player may have skipped the releases that had it.
    /// Only within one channel: a release of another channel, or one loaded by version, says nothing about files it does not
    /// know. In <c>rules</c> mode a path that left the scope is the player's. A path the release spells in another case or
    /// Unicode form is listed; the engine handles its old name.
    /// </summary>
    private static void DecideUnlisted(LoadedRelease release, LocalChunkIndex local, InstallState state,
        Dictionary<string, FileDecision> decisions, List<string> deletes, List<PatchWarning> warnings)
    {
        if (state.ManagedFiles.Count == 0 || release.ChannelId is null || release.ChannelId != state.ChannelId) return;
        var listed = new HashSet<string>(release.Manifest.Files.Select(f => f.Path), ManifestPath.PortableComparer);
        var scope = ManagedScope.Create(release.Manifest);
        foreach (var path in state.ManagedFiles)
        {
            if (listed.Contains(path) || scope.Mode == ManagedMode.Rules && !scope.Contains(path) || decisions.ContainsKey(path)) continue;
            var decision = DecideDropped(path, local, state, warnings);
            if (decision == FileDecision.UpToDate) continue; // gone already, or never ours
            decisions[path] = decision;
            if (decision == FileDecision.Delete) deletes.Add(path);
        }
    }

    /// <summary>
    /// One slot per entry of the file's chunk list, sourced <see cref="SlotSource.Staged"/> (snapshot verified) &gt;
    /// <see cref="SlotSource.Local"/> (in the index) &gt; <see cref="SlotSource.Remote"/>.
    /// </summary>
    private static FilePlan PlanFile(int fileIndex, ReleaseFile file, LoadedRelease release, LocalChunkIndex local, StagingSnapshot staged)
    {
        var records = release.Chunks.Chunks;
        var refs = release.Chunks.GetFileChunks(fileIndex);
        var slots = new Slot[refs.Length];
        long offset = 0;
        for (int i = 0; i < refs.Length; i++)
        {
            var chunkIndex = refs[i];
            var record = records[chunkIndex];
            if (staged.IsSlotVerified(fileIndex, i))
                slots[i] = new Slot(chunkIndex, offset, record.Length, SlotSource.Staged, default);
            else if (local.TryFind(record.Hash, out var found) && found.Length == record.Length)
                slots[i] = new Slot(chunkIndex, offset, record.Length, SlotSource.Local, found);
            else
                slots[i] = new Slot(chunkIndex, offset, record.Length, SlotSource.Remote, default);
            offset += record.Length;
        }
        if (offset != file.Size)
            throw new InvalidReleaseException($"Chunk list of '{file.Path}' covers {offset} bytes, but the file is {file.Size} bytes.");
        return new FilePlan { FileIndex = fileIndex, File = file, Slots = slots };
    }

    /// <summary>
    /// Before fetching only: demotes the given slots (local copies that failed their re-hash) to
    /// <see cref="SlotSource.Remote"/> and re-plans the fetch. Remote slots are left as they are.
    /// </summary>
    public static PatchPlan Replan(PatchPlan plan, IReadOnlyCollection<(int FileIndex, int SlotIndex)> demoteToRemote)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(demoteToRemote);

        var byFile = demoteToRemote.GroupBy(d => d.FileIndex).ToDictionary(g => g.Key, g => g.Select(d => d.SlotIndex).ToArray());
        var known = plan.Staged.Select(f => f.FileIndex).ToHashSet();
        foreach (var fileIndex in byFile.Keys)
        {
            if (!known.Contains(fileIndex))
                throw new ArgumentException($"File {fileIndex} is not staged by this plan.", nameof(demoteToRemote));
        }

        var stagedPlans = plan.Staged.Select(f =>
        {
            if (!byFile.TryGetValue(f.FileIndex, out var slotIndices)) return f;
            var slots = (Slot[])f.Slots.Clone();
            foreach (var s in slotIndices)
            {
                if ((uint)s >= (uint)slots.Length)
                    throw new ArgumentOutOfRangeException(nameof(demoteToRemote), $"Slot {s} is not in file {f.FileIndex}.");
                slots[s] = slots[s] with { Source = SlotSource.Remote, Local = default };
            }
            return new FilePlan { FileIndex = f.FileIndex, File = f.File, Slots = slots };
        }).ToList();

        return Build(plan.Release, stagedPlans, plan.Deletes, plan.Decisions, plan.Warnings, FetchOptions(plan));
    }

    /// <summary>
    /// After a staged file failed its file SHA-256 check: a retry plan that fetches every slot of that file
    /// from the CDN (nothing already written to its <c>.part</c> is trusted) and nothing else. It stages only
    /// that file and deletes nothing; commit still uses the original plan.
    /// </summary>
    public static PatchPlan RefetchFile(PatchPlan plan, int fileIndex)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var original = plan.Staged.FirstOrDefault(f => f.FileIndex == fileIndex)
            ?? throw new ArgumentException($"File {fileIndex} is not staged by this plan.", nameof(fileIndex));
        var slots = original.Slots.Select(s => s with { Source = SlotSource.Remote, Local = default }).ToArray();
        var refetch = new FilePlan { FileIndex = original.FileIndex, File = original.File, Slots = slots };
        return Build(plan.Release.Patched?.Full ?? plan.Release, [refetch], [], plan.Decisions, plan.Warnings, FetchOptions(plan));
    }

    /// <summary>
    /// The plan with <paramref name="blockingParents"/> (existing managed files where a target needs a directory,
    /// found by the engine) added to its deletes. Commit applies deletes before moves, so the directory can then be
    /// created. Paths already deleted by the plan are not repeated.
    /// </summary>
    public static PatchPlan WithBlockingParentDeletes(PatchPlan plan, IReadOnlyCollection<string> blockingParents)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(blockingParents);
        if (blockingParents.Count == 0) return plan;
        var seen = new HashSet<string>(plan.Deletes, StringComparer.OrdinalIgnoreCase);
        var deletes = plan.Deletes.Concat(blockingParents.Where(seen.Add)).ToList();
        return Build(plan.Release, plan.Staged, deletes, plan.Decisions, plan.Warnings, FetchOptions(plan));
    }

    /// <summary>
    /// The plan without the staged files and deletes in <paramref name="kept"/> (path → its new decision): player files
    /// found changed just before the commit. The fetch is left as it was, because it has already run.
    /// </summary>
    public static PatchPlan WithKeptFiles(PatchPlan plan, IReadOnlyDictionary<string, FileDecision> kept)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(kept);
        if (kept.Count == 0) return plan;
        var staged = plan.Staged.Where(f => !kept.ContainsKey(f.File.Path)).ToList();
        var deletes = plan.Deletes.Where(p => !kept.ContainsKey(p)).ToList();
        var decisions = new Dictionary<string, FileDecision>(plan.Decisions, StringComparer.Ordinal);
        foreach (var (path, decision) in kept)
        {
            if (decisions.ContainsKey(path)) decisions[path] = decision;
        }
        return new PatchPlan
        {
            Release = plan.Release,
            Staged = staged,
            Deletes = deletes,
            RemotePlacements = plan.RemotePlacements,
            Fetch = plan.Fetch,
            Decisions = decisions,
            Summary = plan.Summary with
            {
                FilesToUpdate = staged.Count,
                FilesToDelete = deletes.Count,
                FilesSkipped = plan.Summary.FilesSkipped + kept.Count,
            },
            Warnings = plan.Warnings,
        };
    }

    private static FetchPlannerOptions FetchOptions(PatchPlan plan) =>
        plan.Fetch.Options ?? throw new InvalidOperationException("The plan's fetch has no planner options.");

    private static FileDecision Decide(ReleaseFile file, LocalChunkIndex local, InstallState state, PlannerOptions options,
        List<PatchWarning> warnings)
    {
        if (file.Strategy == UpdateStrategy.Delete) return DecideDropped(file.Path, local, state, warnings);
        if (!local.TryGetFile(file.Path, out var fileId))
            return FileDecision.Stage;

        var localHash = local.Files[fileId].FileHash;
        if (localHash == Hash256.FromHexString(file.Sha256))
            return FileDecision.UpToDate;
        if (file.Strategy == UpdateStrategy.CreateOnly)
            return FileDecision.SkipCreateOnly;
        if (file.Strategy == UpdateStrategy.UpdateIfNotModified && !options.RestoreLocallyModified)
        {
            if (!TryGetBaseHash(state, file, out var baseHash))
            {
                warnings.Add(new PatchWarning(file.Path,
                    $"Kept '{file.Path}': it differs from the release and no base hash is known, so it may have been modified locally.",
                    PatchWarningCodes.NoBaseHash));
                return FileDecision.SkipLocallyModified;
            }
            if (baseHash != localHash)
                return FileDecision.SkipLocallyModified;
        }
        return FileDecision.Stage;
    }

    private static FileDecision DecideDropped(string path, LocalChunkIndex local, InstallState state, List<PatchWarning> warnings)
    {
        if (!state.OriginalHashes.TryGetValue(path, out var installed)) return FileDecision.UpToDate;
        // Advancing state would forget our original hash and leave an unchanged file behind even after unlock.
        if (local.ReadErrors.TryGetValue(path, out var error))
        {
            if (error is IOException io && InstallLock.IsContention(io)) throw new InstallFilesInUseException([path]);
            throw new IOException($"Could not check '{path}' for deletion. {error.Message}", error);
        }
        if (!local.TryGetFile(path, out var fileId)) return FileDecision.UpToDate;
        if (TryParse(installed, out var hash) && hash == local.Files[fileId].FileHash) return FileDecision.Delete;
        warnings.Add(new PatchWarning(path, $"Kept '{path}': the release no longer has it, but it was modified locally.",
            PatchWarningCodes.DroppedFileKept));
        return FileDecision.SkipLocallyModified;
    }

    /// <summary>The engine's recorded hash for the path, else the manifest's <see cref="ReleaseFile.BaseHash"/>.</summary>
    internal static bool TryGetBaseHash(InstallState state, ReleaseFile file, out Hash256 hash)
    {
        if (state.OriginalHashes.TryGetValue(file.Path, out var recorded) && TryParse(recorded, out hash))
            return true;
        return TryParse(file.BaseHash, out hash);
    }

    private static bool TryParse(string? hex, out Hash256 hash)
    {
        hash = default;
        if (hex is null) return false;
        try
        {
            hash = Hash256.FromHexString(hex);
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException)
        {
            return false;
        }
    }

    /// <summary>
    /// Every non-Delete target path is checked against the files of the index (the install files the patcher
    /// may know about): a target path that is a parent directory of an existing file the release lists live, or a
    /// target whose parent directory is an existing file the release lists live, cannot be committed. A blocking file
    /// that the release does not list live (a tombstone, or a previously managed file in scope) is not a conflict here:
    /// the engine decides whether it may delete it before the moves (<see cref="WithBlockingParentDeletes"/>) and the
    /// preflight reports any blocker left.
    /// </summary>
    private static void CheckPathConflicts(IReadOnlyList<ReleaseFile> files, LocalChunkIndex local)
    {
        var live = new HashSet<string>(files.Where(f => f.Strategy != UpdateStrategy.Delete).Select(f => f.Path),
            StringComparer.OrdinalIgnoreCase);
        var existingFiles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var existingDirs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in local.Files)
        {
            existingFiles.TryAdd(f.Path, f.Path);
            if (!live.Contains(f.Path)) continue; // not listed live: the engine may delete it (see below)
            foreach (var dir in ParentDirectories(f.Path))
                existingDirs.TryAdd(dir, f.Path);
        }

        foreach (var file in files)
        {
            if (file.Strategy == UpdateStrategy.Delete) continue;
            if (existingDirs.TryGetValue(file.Path, out var below))
                throw new InstallPathConflictException(file.Path, file.Path,
                    $"Cannot install file '{file.Path}': a directory of that name exists in the install (it holds '{below}').");
            foreach (var dir in ParentDirectories(file.Path))
            {
                if (existingFiles.TryGetValue(dir, out var existing) && live.Contains(existing))
                    throw new InstallPathConflictException(file.Path, existing,
                        $"Cannot install file '{file.Path}': '{existing}' is an existing file where a directory is needed.");
            }
        }
    }

    private static IEnumerable<string> ParentDirectories(string path)
    {
        for (int i = path.IndexOf('/'); i >= 0; i = path.IndexOf('/', i + 1))
            yield return path[..i];
    }

    private static PatchPlan Build(
        LoadedRelease release,
        IReadOnlyList<FilePlan> stagedPlans,
        IReadOnlyList<string> deletes,
        IReadOnlyDictionary<string, FileDecision> decisions,
        IReadOnlyList<PatchWarning> warnings,
        FetchPlannerOptions fetchOptions)
    {
        var placements = new Dictionary<int, List<Placement>>();
        long bytesFromLocal = 0, bytesAlreadyStaged = 0, stagingBytes = 0;
        foreach (var plan in stagedPlans)
        {
            stagingBytes += plan.File.Size;
            var slots = plan.Slots;
            for (int s = 0; s < slots.Length; s++)
            {
                var slot = slots[s];
                switch (slot.Source)
                {
                    case SlotSource.Staged:
                        bytesAlreadyStaged += slot.Length;
                        break;
                    case SlotSource.Local:
                        bytesFromLocal += slot.Length;
                        break;
                    default:
                        if (!placements.TryGetValue(slot.ChunkIndex, out var list))
                            placements[slot.ChunkIndex] = list = [];
                        list.Add(new Placement(plan.FileIndex, s, slot.TargetOffset));
                        break;
                }
            }
        }

        var remote = placements.ToDictionary(p => p.Key, p => p.Value.ToArray());
        var fetch = BundleRangePlanner.Plan(release, remote.Keys, fetchOptions);

        int upToDate = 0, skipped = 0;
        foreach (var d in decisions.Values)
        {
            if (d == FileDecision.UpToDate) upToDate++;
            else if (d is FileDecision.SkipCreateOnly or FileDecision.SkipLocallyModified) skipped++;
        }

        var summary = new PlanSummary(
            FilesUpToDate: upToDate,
            FilesToUpdate: stagedPlans.Count,
            FilesToDelete: deletes.Count,
            FilesSkipped: skipped,
            BytesFromLocal: bytesFromLocal,
            BytesAlreadyStaged: bytesAlreadyStaged,
            ChunksToFetch: fetch.ChunkCount,
            CompressedBytesToFetch: fetch.CompressedBytes,
            WireBytes: fetch.WireBytes,
            RequestCount: fetch.RequestCount,
            StagingBytesRequired: stagingBytes);

        return new PatchPlan
        {
            Release = release,
            Staged = stagedPlans,
            Deletes = deletes,
            RemotePlacements = remote,
            Fetch = fetch,
            Decisions = decisions,
            Summary = summary,
            Warnings = warnings,
        };
    }
}
