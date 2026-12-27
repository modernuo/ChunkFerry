using ChunkFerry.Common.Manifest;
using ChunkFerry.SDK.Install;
using ChunkFerry.SDK.Planning;

namespace ChunkFerry.SDK.Staging;

/// <summary>Not enough free space to stage the patch. Thrown before anything is downloaded.</summary>
/// <param name="required">Bytes needed, including the safety margin.</param>
/// <param name="available">Free bytes reported for the install volume.</param>
public sealed class InsufficientDiskSpaceException(long required, long available)
    : IOException($"Not enough disk space to stage the patch: {required:N0} bytes needed (including a {DiskSpace.SafetyMargin / (1024 * 1024)} MiB margin), {available:N0} available.")
{
    public long Required { get; } = required;
    public long Available { get; } = available;
}

/// <summary>Disk preflight, run after planning and before any download.</summary>
internal static class DiskSpace
{
    /// <summary>Free space kept on top of the staged bytes.</summary>
    public const long SafetyMargin = 64L * 1024 * 1024;

    /// <summary>
    /// Σ over staged files of (size − bytes its <c>.part</c> already takes on the disk); excludes the margin. Verified
    /// slots always count as taken: on a compressing file system they may take less than their size.
    /// </summary>
    public static long RequiredBytes(PatchPlan plan, StagingArea area)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(area);
        long required = 0;
        foreach (var file in plan.Staged)
        {
            var verified = file.Slots.Where(s => s.Source == SlotSource.Staged).Sum(s => (long)s.Length);
            required += file.File.Size - Math.Max(verified, area.GetAllocatedBytes(file.FileIndex, file.File.Size));
        }
        return required;
    }

    /// <summary>
    /// Throws <see cref="InsufficientDiskSpaceException"/> unless the volume of <paramref name="installRoot"/> has
    /// <paramref name="required"/> + <see cref="SafetyMargin"/> bytes free. <paramref name="freeSpaceProbe"/> gets
    /// the full install root path; by default it asks the OS (a volume it cannot identify is not checked).
    /// </summary>
    public static void EnsureAvailable(string installRoot, long required, Func<string, long>? freeSpaceProbe = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(installRoot);
        ArgumentOutOfRangeException.ThrowIfNegative(required);
        var needed = checked(required + SafetyMargin);
        var available = FreeBytes(installRoot, freeSpaceProbe);
        if (available < needed)
            throw new InsufficientDiskSpaceException(needed, available);
    }

    /// <summary>
    /// Free bytes on the volume of <paramref name="installRoot"/>, as the preflight sees them (<see cref="long.MaxValue"/>
    /// when the OS cannot identify the volume).
    /// </summary>
    public static long FreeBytes(string installRoot, Func<string, long>? freeSpaceProbe = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(installRoot);
        return (freeSpaceProbe ?? DefaultFreeSpace)(Path.GetFullPath(installRoot));
    }

    /// <summary>
    /// Checks the install for blockers the planner cannot see (it only knows managed files): for every staged target
    /// path, no non-empty directory (or directory link) may exist at the path, no file at any parent component unless
    /// the plan deletes it (commit applies deletes first), and no parent component may be a symlink or junction
    /// (<see cref="InstallPathGuard"/>). An empty real directory at the target is allowed, and so is one holding only
    /// files the plan deletes: the commit removes it before the move. Uses the file system's own name comparison, so it is case-insensitive where the file system is.
    /// </summary>
    /// <exception cref="InstallPathConflictException">The first blocked target path.</exception>
    /// <exception cref="UnsafeInstallPathException">A directory on the way to a target is a symlink or junction.</exception>
    public static void EnsureTargetPathsUsable(string installRoot, PatchPlan plan)
    {
        ArgumentException.ThrowIfNullOrEmpty(installRoot);
        ArgumentNullException.ThrowIfNull(plan);
        // Ordinal: a delete covers only the entry spelled exactly like it (see ClearedByDeletes).
        var deleted = new HashSet<string>(plan.Deletes, StringComparer.Ordinal);
        var deletedAnyCase = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in plan.Deletes) deletedAnyCase.TryAdd(path, path);
        var checkedParents = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in plan.Staged)
        {
            var path = file.File.Path;
            InstallPathGuard.EnsureNoLinkInParents(installRoot, path);
            var full = ManifestPath.Resolve(installRoot, path);
            if (Directory.Exists(full) && !InstallPathGuard.IsEmptyRealDirectory(full) && !ClearedByDeletes(installRoot, path, deleted))
                throw new InstallPathConflictException(path, path,
                    $"Cannot install file '{path}': a directory of that name exists in the install.");

            for (int i = path.IndexOf('/'); i >= 0; i = path.IndexOf('/', i + 1))
            {
                var parent = path[..i];
                if (!checkedParents.Add(parent)) continue;
                if (deleted.Contains(parent) && InstallPathGuard.ExistsWithExactName(installRoot, parent)) continue;
                // The delete may spell it in another case (file `a`, now folder `A`): fine while no other file has the parent's own name.
                if (deletedAnyCase.TryGetValue(parent, out var old) && InstallPathGuard.ExistsWithExactName(installRoot, old)
                    && !InstallPathGuard.ExistsWithExactName(installRoot, parent)) continue;
                if (File.Exists(ManifestPath.Resolve(installRoot, parent)))
                    throw new InstallPathConflictException(path, parent,
                        $"Cannot install file '{path}': '{parent}' is an existing file where a directory is needed.");
            }
        }
    }

    /// <summary>
    /// Whether the directory at <paramref name="path"/> holds only files the plan deletes (and no link or empty
    /// directory): the commit's deletes and empty-directory pruning then remove it before the move. Names are compared
    /// as found on disk, ordinally: on a case-sensitive file system <c>a/X</c> is not covered by a delete of <c>a/x</c>.
    /// </summary>
    private static bool ClearedByDeletes(string installRoot, string path, HashSet<string> deleted) =>
        deleted.Count > 0
        && InstallPathGuard.FindLink(installRoot, path, includeLeaf: true) is null
        && InstallPathGuard.ExistsWithExactName(installRoot, path)
        && InstallPathGuard.TryListFiles(installRoot, path, deleted.Count, out var files)
        && files.All(deleted.Contains);

    private static long DefaultFreeSpace(string fullPath)
    {
        try
        {
            // The drive whose root is the longest prefix of the path (mount points on Unix, drive letters on Windows).
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            DriveInfo? best = null;
            foreach (var drive in DriveInfo.GetDrives())
            {
                string root;
                try { root = drive.RootDirectory.FullName; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
                if (!IsUnder(fullPath, root, comparison)) continue;
                if (best is null || root.Length > best.RootDirectory.FullName.Length) best = drive;
            }
            return best?.AvailableFreeSpace ?? long.MaxValue;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return long.MaxValue;
        }
    }

    private static bool IsUnder(string path, string root, StringComparison comparison)
    {
        if (!path.StartsWith(root, comparison)) return false;
        return path.Length == root.Length
            || root.EndsWith(Path.DirectorySeparatorChar)
            || path[root.Length] == Path.DirectorySeparatorChar;
    }
}
