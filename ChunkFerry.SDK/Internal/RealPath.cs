namespace ChunkFerry.SDK.Internal;

/// <summary>Resolves symbolic links and junctions anywhere in a path. Directories are resolved once per instance.</summary>
internal sealed class RealPath
{
    // Deep enough for any real tree; a link cycle ends here.
    private const int MaxLinks = 64;

    private readonly Dictionary<string, string> _directories =
        new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    /// <param name="fullPath">A fully qualified path; parts that do not exist are kept as they are.</param>
    /// <exception cref="IOException">Too many links.</exception>
    public string Resolve(string fullPath) => Resolve(Path.TrimEndingDirectorySeparator(Path.GetFullPath(fullPath)), 0);

    private string Resolve(string path, int links)
    {
        if (links > MaxLinks) throw new IOException($"Too many links in '{path}'.");
        if (Path.GetDirectoryName(path) is not { Length: > 0 } parent) return path;
        if (!_directories.TryGetValue(parent, out var realParent))
            _directories[parent] = realParent = Resolve(parent, links);
        var real = Path.Combine(realParent, Path.GetFileName(path));
        var info = new FileInfo(real);
        // Attributes is -1 (every flag set) for a missing path; LinkTarget is then null.
        if ((info.Attributes & FileAttributes.ReparsePoint) == 0 || info.LinkTarget is not { } target) return real;
        return Resolve(Path.TrimEndingDirectorySeparator(Path.GetFullPath(target, realParent)), links + 1);
    }
}
