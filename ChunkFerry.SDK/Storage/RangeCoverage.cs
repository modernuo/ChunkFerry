using ChunkFerry.Common.Storage;

namespace ChunkFerry.SDK.Storage;

/// <summary>
/// Checks server-supplied parts against the ranges that were requested. Parts are mapped by
/// absolute offset, so a server may merge, reorder or coalesce them, but every part must lie inside
/// a requested span (requested ranges whose gap is at most <see cref="MaxMergedGap"/> form one span,
/// since servers may legitimately send the gap bytes), parts must not overlap, and together they
/// must cover every requested range.
/// </summary>
internal sealed class RangeCoverage
{
    /// <summary>Largest gap between two requested ranges that a server may have filled in.</summary>
    public const long MaxMergedGap = 64 * 1024;

    private readonly IReadOnlyList<ByteRange> _requested;
    private readonly List<(long Start, long End)> _spans = new();
    private readonly List<(long Start, long End)> _accepted = new();

    public RangeCoverage(IReadOnlyList<ByteRange> requested)
    {
        _requested = requested;
        foreach (var r in requested.OrderBy(r => r.Offset))
        {
            if (_spans.Count > 0 && r.Offset - _spans[^1].End <= MaxMergedGap)
                _spans[^1] = (_spans[^1].Start, Math.Max(_spans[^1].End, r.End));
            else
                _spans.Add((r.Offset, r.End));
        }
        MaxTotalBytes = _spans.Sum(s => s.End - s.Start);
    }

    /// <summary>Upper bound on the bytes a conforming response can carry.</summary>
    public long MaxTotalBytes { get; }

    public void Accept(long offset, long length)
    {
        // Never add offset + length before the span check: server-supplied values can wrap.
        if (_accepted.Count >= _requested.Count)
            throw new RangeNotSatisfiedException(
                $"Server returned more than the {_requested.Count} parts that were requested.");
        if (offset < 0 || length <= 0 || !_spans.Any(s => offset >= s.Start && length <= s.End - offset))
            throw new RangeNotSatisfiedException(
                $"Server returned {length} bytes at offset {offset}, which are outside the requested ranges.");
        var end = offset + length; // inside a span, so cannot overflow
        if (_accepted.Any(a => offset < a.End && a.Start < end))
            throw new RangeNotSatisfiedException($"Server returned overlapping bytes at {offset}-{end - 1}.");
        _accepted.Add((offset, end));
    }

    public void Complete()
    {
        var merged = new List<(long Start, long End)>();
        foreach (var a in _accepted.OrderBy(a => a.Start))
        {
            if (merged.Count > 0 && a.Start <= merged[^1].End)
                merged[^1] = (merged[^1].Start, Math.Max(merged[^1].End, a.End));
            else
                merged.Add(a);
        }

        foreach (var r in _requested)
        {
            if (!merged.Any(m => r.Offset >= m.Start && r.End <= m.End))
                throw new RangeNotSatisfiedException(
                    $"Server did not return requested bytes {r.Offset}-{r.End - 1}.");
        }
    }
}
