using PatchSync.SDK.Release;

namespace PatchSync.SDK.Fetch;

/// <summary>How <see cref="BundleRangePlanner"/> turns chunks into byte ranges and requests.</summary>
internal sealed class FetchPlannerOptions
{
    /// <summary>Neighbouring frames are merged into one span when the bytes between them are at most this many.</summary>
    public int MaxGap { get; init; } = 64 * 1024;

    /// <summary>A merged span never grows past this length (a single larger frame still forms its own span).</summary>
    public long MaxSpanBytes { get; init; } = 32L << 20;

    /// <summary>Most spans packed into one multi-range request.</summary>
    public int MaxRangesPerRequest { get; init; } = 32;

    /// <summary>Most bytes from a multi-range request's first span start to its last span end.</summary>
    public long MaxRequestSpanBytes { get; init; } = 64L << 20;

    /// <summary>Pack several spans of one bundle into each request (only for hosts that support multi-range).</summary>
    public bool MultiRange { get; init; }
}

/// <summary>A contiguous byte range of a bundle and the chunks whose frames lie inside it.</summary>
/// <param name="ChunkIndices">Chunk indices, ascending by bundle offset.</param>
internal sealed record BundleSpan(long Offset, long Length, int[] ChunkIndices);

/// <summary>One storage request: one or more spans of a single bundle.</summary>
/// <param name="Path">Provider-relative bundle path (version prefix included).</param>
internal sealed record FetchRequest(int Bundle, string Path, IReadOnlyList<BundleSpan> Spans);

/// <summary>The requests that fetch a set of chunks. <see cref="WireBytes"/> includes merged gap bytes.</summary>
internal sealed record FetchPlan(IReadOnlyList<FetchRequest> Requests, int ChunkCount, long CompressedBytes, long WireBytes)
{
    public int RequestCount => Requests.Count;

    /// <summary>The options this plan was made with (set by <see cref="BundleRangePlanner.Plan"/>), so undelivered chunks can be re-planned alike.</summary>
    public FetchPlannerOptions? Options { get; init; }
}

/// <summary>
/// Pure planner: dedups chunk indices, sorts them by (bundle, offset), merges near neighbours into spans
/// and groups spans into requests. The same plan serves as the download estimate and the fetch input.
/// </summary>
internal static class BundleRangePlanner
{
    public static FetchPlan Plan(LoadedRelease release, IEnumerable<int> chunkIndices, FetchPlannerOptions options)
    {
        ArgumentNullException.ThrowIfNull(release);
        ArgumentNullException.ThrowIfNull(chunkIndices);
        ArgumentNullException.ThrowIfNull(options);
        if (options.MaxGap < 0) throw new ArgumentOutOfRangeException(nameof(options), "MaxGap must not be negative.");
        if (options.MaxRangesPerRequest < 1) throw new ArgumentOutOfRangeException(nameof(options), "MaxRangesPerRequest must be at least 1.");
        if (options.MaxSpanBytes <= 0) throw new ArgumentOutOfRangeException(nameof(options), "MaxSpanBytes must be positive.");
        if (options.MaxRequestSpanBytes <= 0) throw new ArgumentOutOfRangeException(nameof(options), "MaxRequestSpanBytes must be positive.");

        var chunks = release.Chunks.Chunks;
        var unique = new HashSet<int>();
        foreach (var index in chunkIndices)
        {
            if ((uint)index >= (uint)chunks.Count)
                throw new ArgumentOutOfRangeException(nameof(chunkIndices), index, $"Chunk index {index} is not in the chunk table.");
            unique.Add(index);
        }

        var sorted = unique.ToArray();
        Array.Sort(sorted, (a, b) =>
        {
            int byBundle = chunks[a].Bundle.CompareTo(chunks[b].Bundle);
            return byBundle != 0 ? byBundle : chunks[a].Offset.CompareTo(chunks[b].Offset);
        });

        long compressedBytes = 0;
        var spans = new List<(int Bundle, BundleSpan Span)>();
        var current = new List<int>();
        int spanBundle = -1;
        long spanStart = 0, spanEnd = 0;

        void Flush()
        {
            if (current.Count == 0) return;
            spans.Add((spanBundle, new BundleSpan(spanStart, spanEnd - spanStart, current.ToArray())));
            current.Clear();
        }

        foreach (var index in sorted)
        {
            var c = chunks[index];
            long end = c.Offset + c.CompressedLength;
            compressedBytes += c.CompressedLength;
            bool merge = current.Count > 0
                && c.Bundle == spanBundle
                && c.Offset - spanEnd <= options.MaxGap
                && Math.Max(end, spanEnd) - spanStart <= options.MaxSpanBytes;
            if (!merge)
            {
                Flush();
                spanBundle = c.Bundle;
                spanStart = c.Offset;
                spanEnd = end;
            }
            spanEnd = Math.Max(spanEnd, end);
            current.Add(index);
        }
        Flush();

        var requests = new List<FetchRequest>();
        long wireBytes = 0;
        int i = 0;
        while (i < spans.Count)
        {
            var (bundle, first) = spans[i];
            var group = new List<BundleSpan> { first };
            wireBytes += first.Length;
            i++;
            if (options.MultiRange)
            {
                while (i < spans.Count
                       && spans[i].Bundle == bundle
                       && group.Count < options.MaxRangesPerRequest
                       && spans[i].Span.Offset + spans[i].Span.Length - first.Offset <= options.MaxRequestSpanBytes)
                {
                    group.Add(spans[i].Span);
                    wireBytes += spans[i].Span.Length;
                    i++;
                }
            }
            requests.Add(new FetchRequest(bundle, release.VersionPrefix + release.Manifest.Bundles[bundle].Path, group));
        }

        return new FetchPlan(requests, sorted.Length, compressedBytes, wireBytes) { Options = options };
    }
}
