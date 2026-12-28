using ChunkFerry.Common.Chunking;
using ChunkFerry.Common.Hashing;
using ChunkFerry.Common.Manifest;
using ChunkFerry.Common.Release;
using ChunkFerry.SDK.Engine;
using ChunkFerry.SDK.Formats;
using ChunkFerry.SDK.Install;
using ChunkFerry.SDK.Release;
using System.Security.Cryptography;

namespace ChunkFerry.SDK.Index;

internal readonly record struct LocalChunkRef(int FileId, long Offset, int Length);

internal sealed record LocalFile(string Path, string FullPath, long Size, Hash256 FileHash);

internal readonly record struct IndexProgress(int FilesDone, int FilesTotal, long BytesHashed, int CacheHits);

/// <summary>
/// Chunk hash to on-disk location for every readable file in the index scope. Reads only the given managed
/// paths, never follows a link or junction out of the install root, and is deterministic (first occurrence wins).
/// Format files are cut by their plugin, so their units are found wherever they live.
/// </summary>
internal sealed class LocalChunkIndex
{
    private readonly List<LocalFile> _files;
    private readonly Dictionary<string, int> _byPath;
    private readonly Dictionary<Hash256, LocalChunkRef> _chunks;

    private LocalChunkIndex(List<LocalFile> files, Dictionary<string, int> byPath, Dictionary<Hash256, LocalChunkRef> chunks)
    {
        _files = files;
        _byPath = byPath;
        _chunks = chunks;
    }

    public IReadOnlyList<LocalFile> Files => _files;

    public bool TryGetFile(string path, out int fileId) => _byPath.TryGetValue(path, out fileId);

    // An unreadable source can be skipped for chunk reuse, but it is not evidence that a file is gone.
    public required IReadOnlyDictionary<string, Exception> ReadErrors { get; init; }

    public bool TryFind(Hash256 chunk, out LocalChunkRef where) => _chunks.TryGetValue(chunk, out where);

    /// <summary>Non-fatal problems while indexing (a format plugin that failed on a local file, which was then indexed plain).</summary>
    public IReadOnlyList<PatchWarning> Warnings { get; private init; } = [];

    /// <summary>
    /// Indexes <paramref name="sources"/>. A file whose format (given, or detected from its head) is registered in
    /// <paramref name="formats"/> is chunked by that plugin, exactly as the release builder cut it; an unregistered format,
    /// or a plugin that fails on the file, gives the plain chunker's list (the latter with a warning). Cache entries are
    /// keyed by the format id the list was actually cut with.
    /// </summary>
    /// <param name="pieces">
    /// The chunk lengths of a file with supplied boundaries, adding up to the given size, or null for any other file. Wrong
    /// lengths only cost reuse: every chunk is hashed.
    /// </param>
    public static async Task<LocalChunkIndex> BuildAsync(
        string installRoot,
        IReadOnlyList<IndexSource> sources,
        ChunkingParameters chunking,
        IChunker chunker,
        FormatRegistry formats,
        ChunkCache cache,
        int maxConcurrency,
        IProgress<IndexProgress>? progress,
        CancellationToken ct,
        TimeProvider? time = null,
        Func<IndexSource, long, int[]?>? pieces = null)
    {
        time ??= TimeProvider.System;
        ArgumentNullException.ThrowIfNull(sources);
        ArgumentNullException.ThrowIfNull(chunking);
        ArgumentNullException.ThrowIfNull(chunker);
        ArgumentNullException.ThrowIfNull(formats);
        ArgumentNullException.ThrowIfNull(cache);
        var root = Path.GetFullPath(installRoot);
        var options = chunking.ToOptions();

        // First occurrence of a path wins (sources are normally unique already).
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var candidates = sources.Where(s => s.Path is not null && ManifestPath.IsValid(s.Path, out _) && seen.Add(s.Path))
            .OrderBy(s => s.Path, StringComparer.Ordinal).ToArray();
        var results = new Result?[candidates.Length];
        var context = new IndexContext(root, options, chunker, formats, cache, time, pieces);
        int done = 0;

        void Report() => progress?.Report(new IndexProgress(
            Volatile.Read(ref done), candidates.Length, context.BytesHashed, context.CacheHits));

        await Parallel.ForEachAsync(
            Enumerable.Range(0, candidates.Length),
            new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, maxConcurrency), CancellationToken = ct },
            (i, token) =>
            {
                token.ThrowIfCancellationRequested();
                results[i] = IndexOne(context, candidates[i], token);
                Interlocked.Increment(ref done);
                Report();
                return ValueTask.CompletedTask;
            }).ConfigureAwait(false);

        var files = new List<LocalFile>();
        var byPath = new Dictionary<string, int>(StringComparer.Ordinal);
        var chunks = new Dictionary<Hash256, LocalChunkRef>();
        var kept = new HashSet<string>(StringComparer.Ordinal);
        var warnings = new List<PatchWarning>();
        foreach (var r in results)
        {
            if (r is null) continue;
            if (r.Warning is not null) warnings.Add(r.Warning);
            var id = files.Count;
            files.Add(r.File);
            byPath[r.File.Path] = id;
            kept.Add(r.File.Path);
            long offset = 0;
            foreach (var c in r.Chunks)
            {
                chunks.TryAdd(c.Hash, new LocalChunkRef(id, offset, c.Length));
                offset += c.Length;
            }
        }

        cache.Retain(kept);
        Report();
        return new LocalChunkIndex(files, byPath, chunks) { Warnings = warnings, ReadErrors = context.ReadErrors };
    }

    private sealed record Result(LocalFile File, CachedChunk[] Chunks, PatchWarning? Warning = null);

    private sealed class IndexContext(string root, ChunkingOptions options, IChunker chunker, FormatRegistry formats,
        ChunkCache cache, TimeProvider time, Func<IndexSource, long, int[]?>? pieces)
    {
        private long _bytesHashed;
        private int _cacheHits;

        public string Root => root;
        public ChunkingOptions Options => options;
        public IChunker Chunker => chunker;
        public FormatRegistry Formats => formats;
        public ChunkCache Cache => cache;
        public Dictionary<string, Exception> ReadErrors { get; } = new(StringComparer.Ordinal);
        public TimeProvider Time => time;
        public Func<IndexSource, long, int[]?>? Pieces => pieces;
        public long BytesHashed => Interlocked.Read(ref _bytesHashed);
        public int CacheHits => Volatile.Read(ref _cacheHits);
        public void AddHashed(long bytes) => Interlocked.Add(ref _bytesHashed, bytes);
        public void AddCacheHit() => Interlocked.Increment(ref _cacheHits);
    }

    /// <summary>A plugin failed on the file: the file is indexed plain instead.</summary>
    private sealed class PluginFailedException(string stage, Exception inner)
        : Exception($"A format plugin failed ({stage}): {inner.Message}", inner);

    private static Result? IndexOne(IndexContext cx, IndexSource source, CancellationToken ct)
    {
        var path = source.Path;
        try
        {
            var full = SafeFullPath(cx.Root, path);
            if (full is null) return null;
            var observed = cx.Time.GetUtcNow().UtcDateTime.Ticks;
            var info = new FileInfo(full);
            var size = info.Length;
            var ticks = info.LastWriteTimeUtc.Ticks;

            // A file with supplied boundaries is cut where a release says: nothing in the file itself tells.
            if (cx.Pieces?.Invoke(source, size) is { } lengths)
                return Index(cx, path, full, size, ticks, observed, new KnownPieces(lengths), ct);

            PatchWarning? warning = null;
            IFormatPlugin? plugin;
            try
            {
                plugin = ResolvePlugin(cx.Formats, source, full, size, ct);
            }
            catch (PluginFailedException ex)
            {
                plugin = null;
                warning = Failed(path, ex);
            }

            if (plugin is not null)
            {
                try
                {
                    return Index(cx, path, full, size, ticks, observed, plugin, ct);
                }
                catch (PluginFailedException ex)
                {
                    // Not cached: the plugin is tried again next run.
                    var plain = Index(cx, path, full, size, ticks, observed, null, ct, cacheResult: false);
                    return plain with { Warning = Failed(path, ex) };
                }
            }

            var result = Index(cx, path, full, size, ticks, observed, null, ct, cacheResult: warning is null);
            return warning is null ? result : result with { Warning = warning };
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            lock (cx.ReadErrors) cx.ReadErrors[path] = ex;
            return null;
        }
    }

    private static PatchWarning Failed(string path, PluginFailedException ex) =>
        new(path, $"{ex.Message} The file was indexed as a plain file.", PatchWarningCodes.FormatPluginFailed);

    /// <summary>Cuts a file into chunks of known lengths, which add up to its size.</summary>
    private sealed class KnownPieces(int[] lengths) : IFormatPlugin
    {
        public string FormatId => ContentBoundaries.FormatId;
        public bool Detect(string relativePath, ReadOnlySpan<byte> head) => true;

        // The same file bytes and format ID can span several releases with different supplied cuts.
        public bool Matches(CachedChunk[] chunks)
        {
            if (chunks.Length != lengths.Length) return false;
            for (var i = 0; i < lengths.Length; i++)
                if (chunks[i].Length != lengths[i]) return false;
            return true;
        }

        public IEnumerable<ChunkBoundary> GetChunks(Stream file, ChunkingOptions options)
        {
            var buffer = new byte[lengths.Length == 0 ? 0 : lengths.Max()];
            long offset = 0;
            foreach (var length in lengths)
            {
                file.ReadExactly(buffer, 0, length);
                yield return new ChunkBoundary(offset, length, SHA256.HashData(buffer.AsSpan(0, length)));
                offset += length;
            }
        }
    }

    /// <summary>
    /// The plugin that chunks this file: the given format if registered (else plain), or for a detect source the plugin
    /// that accepts its first <see cref="FormatRegistry.HeadLength"/> bytes.
    /// </summary>
    private static IFormatPlugin? ResolvePlugin(FormatRegistry formats, IndexSource source, string full, long size,
        CancellationToken ct)
    {
        if (!source.DetectFormat)
            return source.FormatId is not null && formats.TryGet(source.FormatId, out var listed) ? listed : null;
        if (formats.FormatIds.Count == 0) return null;

        Span<byte> head = stackalloc byte[FormatRegistry.HeadLength];
        int n;
        using (var fs = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1))
            n = fs.ReadAtLeast(head, (int)Math.Min(head.Length, size), throwOnEndOfStream: false);
        try
        {
            return formats.Detect(source.Path, head[..n]);
        }
        catch (Exception ex) when (!IsCallerCancellation(ex, ct))
        {
            throw new PluginFailedException("detecting the format", ex);
        }
    }

    private static Result Index(IndexContext cx, string path, string full, long size, long ticks, long observed,
        IFormatPlugin? plugin, CancellationToken ct, bool cacheResult = true)
    {
        var formatId = plugin?.FormatId ?? "";
        if (cacheResult && cx.Cache.TryGet(path, size, ticks, formatId, out var hit)
            && (plugin is not KnownPieces pieces || pieces.Matches(hit.Chunks)))
        {
            cx.AddCacheHit();
            return new Result(new LocalFile(path, full, size, hit.FileHash), hit.Chunks);
        }

        CachedChunk[] chunks;
        Hash256 fileHash;
        long read;
        if (plugin is null)
        {
            var list = new List<CachedChunk>();
            using var fs = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                81920, FileOptions.SequentialScan);
            var hashing = new Sha256ReadStream(fs, leaveOpen: true);
            foreach (var b in cx.Chunker.Chunk(hashing, cx.Options))
            {
                ct.ThrowIfCancellationRequested();
                list.Add(new CachedChunk(new Hash256(b.Hash), b.Length));
            }
            fileHash = hashing.FinishHash();
            read = hashing.BytesRead;
            chunks = list.ToArray();
        }
        else
        {
            // A plugin may seek (tables at the end), so it gets a random-access stream; the file hash is a second,
            // sequential pass. A list that does not tile what the hash pass read is never cached.
            long tiled;
            using (var fs = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                       81920, FileOptions.RandomAccess))
                (chunks, tiled) = TileWithPlugin(plugin, fs, cx.Options, ct);
            using (var fs = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                       81920, FileOptions.SequentialScan))
            {
                var hashing = new Sha256ReadStream(fs, leaveOpen: true);
                hashing.CopyTo(Stream.Null);
                fileHash = hashing.FinishHash();
                read = hashing.BytesRead;
            }
            if (tiled != read) cacheResult = false;
        }
        cx.AddHashed(read);

        var after = new FileInfo(full);
        // Only cache when the file did not change while it was read.
        if (cacheResult && read == size && after.Exists && after.Length == size && after.LastWriteTimeUtc.Ticks == ticks)
            cx.Cache.Set(new CachedFile(path, read, ticks, fileHash, chunks, observed, formatId));
        else
            cx.Cache.Remove(path);
        return new Result(new LocalFile(path, full, read, fileHash), chunks);
    }

    /// <summary>
    /// Runs the plugin: any exception other than the caller's cancellation, or a list that
    /// does not tile the file with chunks of 1..<see cref="ReleaseValidator.MaxChunkSize"/> bytes, is a
    /// <see cref="PluginFailedException"/>. Returns the chunks and the bytes they cover.
    /// </summary>
    private static (CachedChunk[] Chunks, long Tiled) TileWithPlugin(IFormatPlugin plugin, FileStream fs, ChunkingOptions options,
        CancellationToken ct)
    {
        var length = fs.Length;
        var list = new List<CachedChunk>();
        long offset = 0;
        try
        {
            foreach (var b in plugin.GetChunks(fs, options))
            {
                ct.ThrowIfCancellationRequested();
                if (b.Offset != offset || b.Length <= 0 || b.Length > ReleaseValidator.MaxChunkSize ||
                    b.Length > length - offset || b.Hash is not { Length: 32 })
                    throw new InvalidDataException($"chunk at {b.Offset} (+{b.Length}) does not tile the file");
                list.Add(new CachedChunk(new Hash256(b.Hash), b.Length));
                offset += b.Length;
            }
            if (offset != length) throw new InvalidDataException($"chunks cover {offset} of {length} bytes");
        }
        catch (Exception ex) when (!IsCallerCancellation(ex, ct))
        {
            throw new PluginFailedException($"'{plugin.FormatId}' chunking", ex);
        }
        return (list.ToArray(), offset);
    }

    /// <summary>
    /// An <see cref="OperationCanceledException"/> while <paramref name="ct"/> is cancelled is the caller's cancellation and
    /// propagates; one a plugin throws on its own (the token not cancelled) is a plugin failure like any other.
    /// </summary>
    private static bool IsCallerCancellation(Exception ex, CancellationToken ct) =>
        ex is OperationCanceledException && ct.IsCancellationRequested;

    /// <summary>
    /// Resolves under the root, rejecting any symlink/junction component (<see cref="InstallPathGuard"/>), the path
    /// itself included, so nothing outside the root is read. The check-then-open race is accepted: swapping in a link
    /// needs a local writer already inside the install, and the patcher re-hashes every byte it copies from the index.
    /// </summary>
    private static string? SafeFullPath(string root, string relative)
    {
        var current = root;
        foreach (var segment in relative.Split('/'))
        {
            current = Path.Combine(current, segment);
            var attrs = File.GetAttributes(current);
            if (InstallPathGuard.IsLink(current, attrs)) return null;
        }
        var full = Path.GetFullPath(current);
        var prefix = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
        if (!full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return null;
        return (File.GetAttributes(full) & FileAttributes.Directory) != 0 ? null : full;
    }
}
