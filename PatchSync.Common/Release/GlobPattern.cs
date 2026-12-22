using System.Buffers;
using System.Text;

namespace PatchSync.Common.Release;

/// <summary>
/// Case-insensitive glob over '/'-separated, ManifestPath-normalized relative paths (managed-set rules).
/// '*' = any run inside one segment, '?' = one character, a '**' segment = whole segments (zero or more; one or more
/// when last). A pattern without '/' floats (matches at any depth); a leading '/' anchors. Matching is a memoized
/// segment DP, O(pattern segments x path segments) plus a bounded per-segment wildcard match: no regex, no exponential backtracking. Characters compare like OrdinalIgnoreCase (by rune).
/// </summary>
public sealed class GlobPattern
{
    public const int MaxLength = 260;
    public const int MaxSegments = 32;

    private readonly string[] _segments; // "**" is the only segment equal to that string

    public string Pattern { get; }

    private GlobPattern(string pattern, string[] segments)
    {
        Pattern = pattern;
        _segments = segments;
    }

    /// <summary>Parses a pattern; throws <see cref="FormatException"/> naming the rule broken.</summary>
    public static GlobPattern Parse(string pattern) =>
        TryParse(pattern, out var glob, out var error) ? glob! : throw new FormatException(error);

    public static bool TryParse(string pattern, out GlobPattern? glob, out string? error)
    {
        glob = null;
        error = Validate(pattern, out var segments);
        if (error is not null) return false;
        glob = new GlobPattern(pattern, segments!);
        return true;
    }

    private static string? Validate(string? pattern, out string[]? segments)
    {
        segments = null;
        if (string.IsNullOrWhiteSpace(pattern)) return "glob pattern is empty or whitespace";
        if (pattern.Length > MaxLength) return $"glob pattern is longer than {MaxLength} characters";
        foreach (var c in pattern)
        {
            if (c is '\\' or ':' or '[' or ']' or '{' or '}')
                return $"glob pattern '{Truncate(pattern)}' contains the unsupported character '{c}'";
        }
        if (pattern[0] == '!') return $"glob pattern '{Truncate(pattern)}' starts with '!' (negation is not supported; use an exclude rule)";

        var anchored = pattern[0] == '/';
        var body = anchored ? pattern[1..] : pattern;
        var parts = body.Split('/');
        if (parts.Length > MaxSegments) return $"glob pattern has more than {MaxSegments} segments";
        foreach (var p in parts)
        {
            if (p.Length == 0) return $"glob pattern '{Truncate(pattern)}' has an empty segment";
            if (p is "." or "..") return $"glob pattern '{Truncate(pattern)}' has a '{p}' segment";
            if (p != "**" && p.Contains("**", StringComparison.Ordinal))
                return $"glob pattern '{Truncate(pattern)}' combines '**' with other characters in one segment";
        }
        var list = new List<string>(parts.Length + 1);
        if (!anchored && parts.Length == 1) list.Add("**");
        foreach (var part in parts)
            if (part != "**" || list.Count == 0 || list[^1] != "**") list.Add(part); // '**/**' == '**'
        segments = [.. list];
        return null;
    }

    private static string Truncate(string s) => s.Length <= 64 ? s : s[..64] + "...";

    /// <summary>Whether the whole path matches. Assumes a ManifestPath-valid path ('/' separators, no empty segments).</summary>
    public bool IsMatch(string relativePath)
    {
        ArgumentNullException.ThrowIfNull(relativePath);
        var starts = new List<int>();
        var ends = new List<int>();
        var begin = 0;
        for (var i = 0; i <= relativePath.Length; i++)
        {
            if (i != relativePath.Length && relativePath[i] != '/') continue;
            starts.Add(begin);
            ends.Add(i);
            begin = i + 1;
        }

        // Bottom-up over pattern segments with two rows: next[s] = "pattern[p+1..] matches path segments s..".
        var m = starts.Count;
        var next = new bool[m + 1];
        var cur = new bool[m + 1];
        next[m] = true; // p == pattern length: matches only when the path is fully consumed
        for (var p = _segments.Length - 1; p >= 0; p--)
        {
            var seg = _segments[p];
            if (seg == "**")
            {
                if (p == _segments.Length - 1)
                    for (var s = 0; s <= m; s++) cur[s] = s < m; // last '**': one or more segments
                else
                {
                    cur[m] = next[m];
                    for (var s = m - 1; s >= 0; s--) cur[s] = next[s] || cur[s + 1];
                }
            }
            else
            {
                cur[m] = false;
                for (var s = 0; s < m; s++)
                    cur[s] = next[s + 1] && SegmentMatches(seg, relativePath.AsSpan(starts[s], ends[s] - starts[s]));
            }
            (next, cur) = (cur, next);
        }
        return next[0];
    }

    /// <summary>
    /// '*'/'?' matcher with a single backtrack point (worst case O(pattern x text) for one segment). Characters compare
    /// like OrdinalIgnoreCase (by rune, so surrogate pairs fold); '?' consumes one whole rune.
    /// </summary>
    private static bool SegmentMatches(string pattern, ReadOnlySpan<char> text)
    {
        int p = 0, t = 0, star = -1, mark = 0;
        while (t < text.Length)
        {
            if (p < pattern.Length && pattern[p] == '*') { star = p++; mark = t; }
            else if (p < pattern.Length && pattern[p] == '?') { p++; t += RuneLength(text, t); }
            else if (p < pattern.Length && LiteralEquals(pattern, p, text, t, out var pl, out var tl)) { p += pl; t += tl; }
            else if (star >= 0) { p = star + 1; mark += RuneLength(text, mark); t = mark; }
            else return false;
        }
        while (p < pattern.Length && pattern[p] == '*') p++;
        return p == pattern.Length;
    }

    private static int RuneLength(ReadOnlySpan<char> s, int i) =>
        Rune.DecodeFromUtf16(s[i..], out _, out var n) == OperationStatus.Done ? n : 1;

    private static bool LiteralEquals(string pattern, int p, ReadOnlySpan<char> text, int t, out int pl, out int tl)
    {
        if (Rune.DecodeFromUtf16(pattern.AsSpan(p), out var pr, out pl) == OperationStatus.Done
            && Rune.DecodeFromUtf16(text[t..], out var tr, out tl) == OperationStatus.Done)
            return Rune.ToUpperInvariant(pr) == Rune.ToUpperInvariant(tr);
        pl = tl = 1; // lone surrogate: compare the raw units
        return pattern[p] == text[t];
    }
}
