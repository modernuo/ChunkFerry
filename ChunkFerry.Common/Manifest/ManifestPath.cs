namespace ChunkFerry.Common.Manifest;

/// <summary>
/// Thrown when a manifest contains a path that could escape the install root or is not portable.
/// </summary>
public sealed class UnsafeManifestPathException : FormatException
{
    /// <summary>The offending manifest path.</summary>
    public string Path { get; }

    public UnsafeManifestPathException(string path, string reason)
        : base($"Unsafe manifest path '{path}': {reason}")
    {
        Path = path;
    }
}

/// <summary>
/// Validates and resolves manifest-relative paths. A manifest with any invalid path is rejected as a whole,
/// before any file I/O.
/// </summary>
public static class ManifestPath
{
    /// <summary>The longest path accepted, in characters.</summary>
    public const int MaxLength = 1024;

    /// <summary>The longest file or folder name accepted, in UTF-8 bytes: the limit of common Linux and macOS file systems.</summary>
    internal const int MaxSegmentBytes = 255;

    private const string StateDirectory = ".chunkferry";

    /// <summary>
    /// Compares paths as the least strict file system would: equal when they differ only in letter case or in Unicode
    /// normalization (macOS sees a composed and a decomposed accent as the same name).
    /// </summary>
    public static IEqualityComparer<string> PortableComparer { get; } = new PortablePathComparer();

    private sealed class PortablePathComparer : IEqualityComparer<string>
    {
        public bool Equals(string? x, string? y) =>
            x is null || y is null ? x is null && y is null
                : string.Equals(Key(x), Key(y), StringComparison.OrdinalIgnoreCase);

        public int GetHashCode(string path) =>
            string.GetHashCode(Key(path), StringComparison.OrdinalIgnoreCase);

        // Upper case first: a few letters (U+1E9B) are case variants only while they are composed.
        private static string Key(string path) =>
            System.Text.Ascii.IsValid(path) ? path : UnicodeDecomposition.Decompose(path.ToUpperInvariant());
    }

    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
        "COM\u00B9", "COM\u00B2", "COM\u00B3", "LPT\u00B9", "LPT\u00B2", "LPT\u00B3",
    };

    /// <summary>
    /// Checks a manifest-relative path: '/'-separated, no empty/"."/".." segments, no '\', ':' or
    /// control characters, no reserved device names, no trailing dot or space, no name over 255 UTF-8 bytes, not rooted.
    /// </summary>
    public static bool IsValid(string? relativePath, out string? reason)
    {
        reason = null;
        if (string.IsNullOrEmpty(relativePath))
        {
            reason = "path is empty";
            return false;
        }
        if (relativePath.Length > MaxLength)
        {
            reason = $"is longer than {MaxLength} characters";
            return false;
        }

        foreach (var c in relativePath)
        {
            if (c == '\\') { reason = "contains a backslash"; return false; }
            if (c == ':') { reason = "contains ':'"; return false; }
            if (c is '*' or '?' or '"' or '<' or '>' or '|' or '%' or '#')
            { reason = $"contains '{c}'"; return false; }
            if (char.IsControl(c)) { reason = "contains a control character"; return false; }
        }

        if (relativePath[0] == '/')
        {
            reason = "path is rooted";
            return false;
        }

        var first = true;
        foreach (var segment in relativePath.Split('/'))
        {
            if (first && PortableComparer.Equals(segment, StateDirectory))
            { reason = "uses the reserved '.chunkferry' directory"; return false; }
            first = false;
            if (segment.EndsWith(".pstmp", StringComparison.OrdinalIgnoreCase))
            { reason = "segment ends with the reserved '.pstmp' suffix"; return false; }
            if (System.Text.Encoding.UTF8.GetByteCount(segment) > MaxSegmentBytes)
            { reason = $"has a file or folder name longer than {MaxSegmentBytes} bytes in UTF-8"; return false; }
            if (segment.Length == 0) { reason = "contains an empty segment"; return false; }
            if (segment == "." || segment == "..") { reason = $"contains a '{segment}' segment"; return false; }

            var last = segment[segment.Length - 1];
            if (last == '.' || last == ' ') { reason = "segment ends with a dot or space"; return false; }

            var dot = segment.IndexOf('.');
            var stem = (dot < 0 ? segment : segment.Substring(0, dot)).TrimEnd(' ');
            if (ReservedNames.Contains(stem)) { reason = $"'{segment}' is a reserved device name"; return false; }
        }

        return true;
    }

    /// <summary>
    /// Resolves a manifest path under <paramref name="installRoot"/>, guaranteeing the result stays inside it.
    /// </summary>
    /// <exception cref="UnsafeManifestPathException">The path is invalid or escapes the root.</exception>
    public static string Resolve(string installRoot, string relativePath)
    {
        if (!IsValid(relativePath, out var reason))
            throw new UnsafeManifestPathException(relativePath, reason!);

        var root = System.IO.Path.GetFullPath(installRoot);
        var full = System.IO.Path.GetFullPath(
            System.IO.Path.Combine(root, relativePath.Replace('/', System.IO.Path.DirectorySeparatorChar)));

        var prefix = root.EndsWith(System.IO.Path.DirectorySeparatorChar) ? root : root + System.IO.Path.DirectorySeparatorChar;
        if (!full.StartsWith(prefix, StringComparison.Ordinal))
            throw new UnsafeManifestPathException(relativePath, "resolves outside the install root");
        // Windows expands an existing short name such as CHUNKF~1.
        var name = full.AsSpan(prefix.Length);
        var end = name.IndexOf(System.IO.Path.DirectorySeparatorChar);
        if ((end < 0 ? name : name[..end]).Equals(StateDirectory, StringComparison.OrdinalIgnoreCase))
            throw new UnsafeManifestPathException(relativePath, "resolves into the reserved '.chunkferry' directory");

        return full;
    }

    /// <summary>
    /// Validates every file path in a release manifest and rejects duplicates (<see cref="PortableComparer"/>).
    /// </summary>
    /// <exception cref="UnsafeManifestPathException">The first offending path.</exception>
    public static void ValidateAll(Release.ReleaseManifest manifest)
    {
        var seen = new Dictionary<string, string>(PortableComparer);
        foreach (var file in manifest.Files)
        {
            if (!IsValid(file.Path, out var reason))
                throw new UnsafeManifestPathException(file.Path, reason!);
            if (!seen.TryAdd(file.Path, file.Path))
                throw new UnsafeManifestPathException(file.Path,
                    $"duplicate path (it differs from '{seen[file.Path]}' only in letter case or Unicode normalization, if at all)");
        }

        // A path cannot be both a file and a directory (e.g. 'a' alongside 'a/b'), in any case combination.
        var directories = new Dictionary<string, string>(PortableComparer);
        foreach (var file in manifest.Files)
        {
            for (var slash = file.Path.IndexOf('/'); slash >= 0; slash = file.Path.IndexOf('/', slash + 1))
                directories.TryAdd(file.Path[..slash], file.Path);
        }
        foreach (var file in manifest.Files)
        {
            if (directories.TryGetValue(file.Path, out var child))
                throw new UnsafeManifestPathException(file.Path, $"is a file but also a directory of '{child}'");
        }
    }
}
