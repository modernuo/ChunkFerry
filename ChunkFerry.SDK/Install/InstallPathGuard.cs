namespace ChunkFerry.SDK.Install;

/// <summary>
/// A managed path runs through a symbolic link or junction inside the install root: writing there could
/// land outside the root, so the operation is refused before anything is staged.
/// </summary>
public sealed class UnsafeInstallPathException(string relativePath, string linkPath)
    : IOException($"Refusing to write '{relativePath}': '{linkPath}' in the install is a symbolic link or junction, " +
        "so the file could end up outside the install folder. Delete the link, or replace it with a real folder, and run again.")
{
    /// <summary>The manifest path that cannot be written.</summary>
    public string RelativePath { get; } = relativePath;

    /// <summary>The install-relative component (a directory between the root and the path) that is a link.</summary>
    public string LinkPath { get; } = linkPath;
}

/// <summary>
/// The single link check for everything that reads-to-trust or writes install files: the
/// local index, the disk preflight, the in-use probe, journal replay and verify. <see cref="Path.GetFullPath(string)"/>
/// does not resolve links, so a lexically contained path can still lead out of the root through a symlink or junction.
/// The install root itself may be a link; only components below it are checked.
/// </summary>
/// <remarks>
/// Only reparse points with a link target count (<see cref="FileSystemInfo.LinkTarget"/>): symlinks and junctions.
/// Other reparse points (cloud-file placeholders, deduplicated files) are ordinary files. The check-then-use race is
/// accepted: swapping in a link needs a local writer already inside the install.
/// </remarks>
internal static class InstallPathGuard
{
    /// <summary>
    /// Throws when any existing directory between <paramref name="installRoot"/> and <paramref name="relativePath"/>
    /// (a ManifestPath-valid path) is a link. The path itself may be a link: commit replaces the link entry, never
    /// writing through it.
    /// </summary>
    /// <exception cref="UnsafeInstallPathException">A parent component is a symlink or junction.</exception>
    public static void EnsureNoLinkInParents(string installRoot, string relativePath)
    {
        if (FindLink(installRoot, relativePath, includeLeaf: false) is { } link)
            throw new UnsafeInstallPathException(relativePath, link);
    }

    /// <summary>
    /// Throws when anything directly in <c>.chunkferry/</c> or <c>.chunkferry/staging/</c> is a link: the client opens
    /// and writes fixed names there. Call it with the install lock held.
    /// </summary>
    /// <exception cref="UnsafeInstallPathException">A state file or directory is a symlink or junction.</exception>
    internal static void EnsureNoLinkInState(string installRoot)
    {
        Check(InstallLayout.StateDir(installRoot), InstallLayout.StateDirectory);
        var staging = InstallLayout.StagingDir(installRoot);
        if (Directory.Exists(staging)) Check(staging, InstallLayout.StateDirectory + "/staging");

        static void Check(string directory, string relative)
        {
            foreach (var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos())
            {
                if (IsLink(entry.FullName, entry.Attributes))
                    throw new UnsafeInstallPathException($"{relative}/{entry.Name}", $"{relative}/{entry.Name}");
            }
        }
    }

    /// <summary>Whether <paramref name="fullPath"/> itself is a symlink or junction (false when it does not exist).</summary>
    public static bool IsLink(string fullPath)
    {
        ArgumentException.ThrowIfNullOrEmpty(fullPath);
        FileAttributes attributes;
        try { attributes = File.GetAttributes(fullPath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        return IsLink(fullPath, attributes);
    }

    /// <summary>Whether the path is a link or lies under one (no file is opened).</summary>
    internal static bool IsLinkOrUnderLink(string installRoot, string relativePath) =>
        FindLink(installRoot, relativePath, includeLeaf: true) is not null;

    /// <summary>
    /// The install-relative prefix of <paramref name="relativePath"/> that is a link, or null. Walks the components
    /// from the root and stops at the first that does not exist (nothing below it can be a link). A component whose
    /// attributes cannot be read for another reason (access denied, I/O error) is returned as if it were a link.
    /// </summary>
    internal static string? FindLink(string installRoot, string relativePath, bool includeLeaf)
    {
        ArgumentException.ThrowIfNullOrEmpty(installRoot);
        ArgumentException.ThrowIfNullOrEmpty(relativePath);
        var current = Path.GetFullPath(installRoot);
        var segments = relativePath.Split('/');
        var count = includeLeaf ? segments.Length : segments.Length - 1;
        for (var i = 0; i < count; i++)
        {
            current = Path.Combine(current, segments[i]);
            FileAttributes attributes;
            try { attributes = File.GetAttributes(current); }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return null; }
            // Fail closed: a component whose kind cannot be determined is treated as a link.
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return string.Join('/', segments, 0, i + 1); }
            if (IsLink(current, attributes)) return string.Join('/', segments, 0, i + 1);
            if ((attributes & FileAttributes.Directory) == 0) return null; // nothing exists below a regular file
        }
        return null;
    }

    /// <summary>
    /// Whether <paramref name="fullPath"/> is an existing directory that is not a link and has no entries: the only kind
    /// of directory the commit may remove (non-recursively) to put a file in its place.
    /// </summary>
    internal static bool IsEmptyRealDirectory(string fullPath)
    {
        try
        {
            var attributes = File.GetAttributes(fullPath);
            if ((attributes & FileAttributes.Directory) == 0 || IsLink(fullPath, attributes)) return false;
            return !Directory.EnumerateFileSystemEntries(fullPath).Any();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    // Every entry below a non-root directory accounts for at least one slash in a recorded file path.
    // Shared directories overestimate the limit, but even a separate deep tree per file fits.
    internal static long EntryLimit(IEnumerable<string> paths) => paths.Sum(p => (long)p.AsSpan().Count('/'));

    /// <summary>
    /// Lists only expected files under an existing directory using the spelling of every component on disk.
    /// Rejects links, empty directories, unreadable entries and walks larger than the recorded paths permit.
    /// </summary>
    internal static bool TryListFiles(string installRoot, string relativeDirectory, IReadOnlySet<string> expected,
        long maxEntries, out List<string> files)
    {
        files = [];
        if (FindLink(installRoot, relativeDirectory, includeLeaf: true) is not null
            || NameOnDisk(installRoot, relativeDirectory) is not { } actual) return false;
        long entries = 0;
        var root = Path.GetFullPath(installRoot);
        var pending = new Stack<string>();
        pending.Push(actual);
        while (pending.Count > 0)
        {
            var relative = pending.Pop();
            var any = false;
            try
            {
                foreach (var entry in new DirectoryInfo(Path.Combine(root, relative)).EnumerateFileSystemInfos())
                {
                    any = true;
                    if (++entries > maxEntries) return false;
                    var child = relative + "/" + entry.Name;
                    if (IsLink(entry.FullName, entry.Attributes)) return false;
                    if ((entry.Attributes & FileAttributes.Directory) != 0)
                    {
                        pending.Push(child);
                    }
                    else
                    {
                        if (!expected.Contains(child)) return false;
                        files.Add(child);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return false;
            }
            if (!any) return false;
        }
        return true;
    }

    /// <summary>
    /// Whether every component of <paramref name="relativePath"/> exists on disk under exactly that name (ordinal).
    /// On a case-insensitive file system <c>File.Exists</c> also answers for <c>A</c> when asked about <c>a</c>; this
    /// looks at the names the directory actually holds, so a recorded path only covers the entry spelled the same.
    /// </summary>
    internal static bool ExistsWithExactName(string installRoot, string relativePath) =>
        NameOnDisk(installRoot, relativePath) == relativePath;

    // Callers accepting a case variant first check that the requested path itself resolves on this disk.
    // Prefer an exact match where multiple spellings exist. Never guess between two other spellings.
    private static string? NameOnDisk(string installRoot, string relativePath)
    {
        var options = new EnumerationOptions
        {
            MatchCasing = MatchCasing.CaseInsensitive,
            MatchType = MatchType.Simple,
            RecurseSubdirectories = false,
            AttributesToSkip = 0,
            IgnoreInaccessible = false,
        };
        var current = Path.GetFullPath(installRoot);
        var segments = relativePath.Split('/');
        for (var i = 0; i < segments.Length; i++)
        {
            var segment = segments[i];
            if (segment.AsSpan().IndexOfAny('*', '?') >= 0) return null;
            try
            {
                string? match = null;
                var ambiguous = false;
                foreach (var entry in Directory.EnumerateFileSystemEntries(current, segment, options))
                {
                    var name = Path.GetFileName(entry);
                    if (name == segment)
                    {
                        match = name;
                        ambiguous = false;
                        break;
                    }
                    if (!string.Equals(name, segment, StringComparison.OrdinalIgnoreCase)) continue;
                    ambiguous = match is not null;
                    match = name;
                }
                if (match is null || ambiguous) return null;
                segments[i] = match;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return null;
            }
            current = Path.Combine(current, segment);
        }
        return string.Join('/', segments);
    }

    /// <summary><paramref name="attributes"/> are those of <paramref name="fullPath"/> (not followed).</summary>
    internal static bool IsLink(string fullPath, FileAttributes attributes)
    {
        if ((attributes & FileAttributes.ReparsePoint) == 0) return false;
        FileSystemInfo info = (attributes & FileAttributes.Directory) != 0 ? new DirectoryInfo(fullPath) : new FileInfo(fullPath);
        try { return info.LinkTarget is not null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return true; } // unknown: assume a link
    }
}
