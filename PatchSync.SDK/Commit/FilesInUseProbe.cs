using PatchSync.Common.Manifest;
using PatchSync.SDK.Install;

namespace PatchSync.SDK.Commit;

/// <summary>
/// Install files the commit must replace or delete are open in another process (typically the running game). Thrown
/// before the commit journal is written: nothing was changed, and staging is kept so the next run resumes at once.
/// </summary>
public sealed class InstallFilesInUseException : IOException
{
    public InstallFilesInUseException(IReadOnlyList<string> paths)
        : base($"{paths.Count} install file(s) are in use by another program: {string.Join(", ", paths)}.")
    {
        Paths = paths;
    }

    /// <summary>Manifest paths that could not be opened exclusively.</summary>
    public IReadOnlyList<string> Paths { get; }
}

/// <summary>Checks, before the journal is written, that every file the commit touches can be replaced.</summary>
internal static class FilesInUseProbe
{
    /// <summary>
    /// Opens every existing file among <paramref name="paths"/> exclusively (<see cref="FileShare.None"/>) and closes
    /// it again. A sharing or lock violation means another process holds the file, and the commit's move or delete
    /// would fail half-way, so all such paths are collected and reported together. A read-only file is opened for
    /// reading only (the commit clears the attribute); other errors are left for the commit to report. A path that is a
    /// link, or lies under one, is not opened.
    /// </summary>
    /// <exception cref="InstallFilesInUseException">At least one file is open elsewhere.</exception>
    public static void EnsureNotInUse(string installRoot, IEnumerable<string> paths)
    {
        var inUse = new List<string>();
        foreach (var path in paths)
        {
            // Never open through a link: the file behind it may be outside the install (commit replaces the link).
            if (InstallPathGuard.IsLinkOrUnderLink(installRoot, path)) continue;
            var full = ManifestPath.Resolve(installRoot, path);
            try
            {
                if (!File.Exists(full)) continue;
                var access = (File.GetAttributes(full) & FileAttributes.ReadOnly) != 0 ? FileAccess.Read : FileAccess.ReadWrite;
                using var handle = File.OpenHandle(full, FileMode.Open, access, FileShare.None);
            }
            catch (IOException ex) when (InstallLock.IsContention(ex))
            {
                inUse.Add(path);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or UnauthorizedAccessException)
            {
                // Gone or not ours to judge: the commit handles (or reports) it.
            }
        }
        if (inUse.Count > 0) throw new InstallFilesInUseException(inUse);
    }
}
