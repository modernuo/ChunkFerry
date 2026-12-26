using ChunkFerry.CLI.Services;
using ChunkFerry.Common.Chunking;
using ChunkFerry.Common.Hashing;
using ChunkFerry.Common.Release;
using ChunkFerry.SDK.Formats;
using ChunkFerry.SDK.Release;

namespace ChunkFerry.CLI.Build;

/// <summary>
/// Cuts two game folders as <c>build</c> does with its defaults and adds up what a player of the old one would download. Reads both
/// folders and writes nothing.
/// </summary>
internal sealed class UpdateAnalyzer(FormatRegistry formats)
{
    /// <summary>Fast instead of the builder's 19: the download is an estimate, usually 10 to 20% too high.</summary>
    private const int CompressionLevel = 3;

    private readonly FastCDCChunker _chunker = new();

    private sealed record Chunk(long Offset, int Length, Hash256 Hash);

    private sealed class GameFile
    {
        public required string Path { get; init; }
        public required string FullPath { get; init; }
        public required long Size { get; init; }
        public List<Chunk> Chunks { get; set; } = [];
    }

    public AnalyzeResult Analyze(AnalyzeRequest r, IProgress<OwnerEvent>? progress, CancellationToken ct)
    {
        var (files, boundaries) = List(r.NewFolder);
        if (r.OldFolder is null)
        {
            var certain = files.Select(f => (File: f, Finding: PackagingAdvice.Check(f.Path, f.FullPath, f.Size, false, 0, 0)))
                .Where(x => x.Finding is not null).OrderByDescending(x => x.File.Size).ToList();
            return new AnalyzeResult(r.NewFolder, null, files.Count, files.Sum(f => f.Size), null, 0, 0,
                [.. certain.Take(r.Top).Select(x => new AnalyzedFile(x.File.Path, x.File.Size, null, null, false, x.Finding!.Cause))])
            {
                Warnings = PackagingAdvice.Limit([.. certain.Select(x => x.Finding!.Warning)], r.Top),
            };
        }

        var (oldFiles, oldBoundaries) = List(r.OldFolder);
        var total = files.Sum(f => f.Size) + oldFiles.Sum(f => f.Size);
        long done = 0;
        void Cut(List<GameFile> list, BoundaryRules rules) =>
            Parallel.ForEach(list, new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount, CancellationToken = ct }, f =>
            {
                f.Chunks = CutFile(f, rules);
                progress?.Report(new OwnerProgress("analyze", "bytes", Interlocked.Add(ref done, f.Size), total, f.Path));
            });
        Cut(oldFiles, oldBoundaries);
        Cut(files, boundaries);

        var oldChunks = oldFiles.SelectMany(f => f.Chunks).Select(c => c.Hash).ToHashSet();
        var byPath = oldFiles.ToDictionary(f => f.Path, StringComparer.OrdinalIgnoreCase);
        var counted = new HashSet<Hash256>();
        var rows = new List<(AnalyzedFile Row, ServiceWarning? Warning)>();
        int changed = 0, added = 0;
        long download = 0;
        foreach (var f in files)
        {
            ct.ThrowIfCancellationRequested();
            var old = byPath.GetValueOrDefault(f.Path);
            if (old is null) added++;
            else if (!old.Chunks.Select(c => c.Hash).SequenceEqual(f.Chunks.Select(c => c.Hash))) changed++;

            var missing = f.Chunks.Where(c => !oldChunks.Contains(c.Hash)).ToList();
            if (missing.Count == 0 && f.Size < PackagingAdvice.MinCompressedSize) continue;
            // A chunk is downloaded once; the first file that needs it carries the cost.
            var (allStored, ownStored) = Compress(f, missing, [.. missing.Select(c => counted.Add(c.Hash))], ct);
            download += ownStored;
            var missingBytes = missing.Sum(c => (long)c.Length);
            var finding = PackagingAdvice.Check(f.Path, f.FullPath, f.Size, old is not null, missingBytes, allStored);
            if (missing.Count == 0 && finding is null) continue;
            rows.Add((new AnalyzedFile(f.Path, f.Size, ownStored, Math.Round((double)missingBytes / f.Size, 4), old is null, finding?.Cause),
                finding?.Warning));
        }

        rows = [.. rows.OrderByDescending(x => x.Row.Download).ThenByDescending(x => x.Row.Size)];
        return new AnalyzeResult(r.NewFolder, r.OldFolder, files.Count, files.Sum(f => f.Size), download, changed, added,
            [.. rows.Take(r.Top).Select(x => x.Row)])
        {
            Warnings = PackagingAdvice.Limit([.. rows.Where(x => x.Warning is not null).Select(x => x.Warning!)], r.Top),
        };
    }

    /// <summary>The files <c>build</c> would release from the folder, in path order.</summary>
    private static (List<GameFile> Files, BoundaryRules Boundaries) List(string folder)
    {
        var root = Path.GetFullPath(folder);
        var boundaries = new BoundaryRules(root, null);
        var sidecars = boundaries.Sidecars.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var excludes = new ReleaseBuildOptions().ExcludePatterns.Append(".chunkferry/**").Select(GlobPattern.Parse).ToList();
        var files = new List<GameFile>();
        foreach (var full in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            var path = Path.GetRelativePath(root, full).Replace(Path.DirectorySeparatorChar, '/');
            if (sidecars.Contains(full) || excludes.Any(g => g.IsMatch(path))) continue;
            files.Add(new GameFile { Path = path, FullPath = full, Size = new FileInfo(full).Length });
        }
        files.Sort((a, b) => string.CompareOrdinal(a.Path, b.Path));
        return (files, boundaries);
    }

    private List<Chunk> CutFile(GameFile f, BoundaryRules rules)
    {
        using var stream = new FileStream(f.FullPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);
        if (rules.Lookup?.Invoke(f.Path, f.Size) is { Count: > 0 } starts)
            return Collect(UnitTiler.Tile(stream, Units(f, starts), ChunkingOptions.LargeFiles, _chunker));

        var head = new byte[FormatRegistry.HeadLength];
        var read = stream.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
        stream.Position = 0;
        if (formats.Detect(f.Path, head.AsSpan(0, read)) is { } plugin)
        {
            try
            {
                return Collect(plugin.GetChunks(stream, ChunkingOptions.LargeFiles));
            }
            catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException or FormatException or OverflowException)
            {
                stream.Position = 0; // build also cuts such a file as a plain one
            }
        }
        return Collect(_chunker.Chunk(stream, ChunkingOptions.LargeFiles));

        static List<Chunk> Collect(IEnumerable<ChunkBoundary> chunks) => [.. chunks.Select(c => new Chunk(c.Offset, c.Length, new Hash256(c.Hash)))];
    }

    private static List<FormatUnit> Units(GameFile f, IReadOnlyList<long> starts)
    {
        var units = new List<FormatUnit>(starts.Count);
        for (var i = 0; i < starts.Count; i++)
        {
            var end = i + 1 < starts.Count ? starts[i + 1] : f.Size;
            if (starts[i] < 0 || end <= starts[i] || end > f.Size)
                throw new InvalidDataException($"The boundaries of '{f.Path}' are not usable: offset {starts[i]} is out of order or outside the file.");
            units.Add(new FormatUnit(starts[i], end - starts[i], Splittable: true));
        }
        return units;
    }

    /// <summary>The compressed size of <paramref name="chunks"/>, and of only those marked in <paramref name="own"/>.</summary>
    private static (long All, long Own) Compress(GameFile f, List<Chunk> chunks, bool[] own, CancellationToken ct)
    {
        if (chunks.Count == 0) return (0, 0);
        long all = 0, ownTotal = 0;
        using var handle = File.OpenHandle(f.FullPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        Parallel.For(0, chunks.Count, new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount, CancellationToken = ct }, i =>
        {
            var raw = new byte[chunks[i].Length];
            if (RandomAccess.Read(handle, raw, chunks[i].Offset) != raw.Length) throw new IOException($"'{f.Path}' changed while it was read.");
            var stored = ChunkCodec.Compress(raw, CompressionLevel).Length;
            Interlocked.Add(ref all, stored);
            if (own[i]) Interlocked.Add(ref ownTotal, stored);
        });
        return (all, ownTotal);
    }
}
