using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using ChunkFerry.Common.Hashing;
using ChunkFerry.Common.Manifest;
using ChunkFerry.Common.Release;

namespace ChunkFerry.SDK.Index;

internal readonly record struct CachedChunk(Hash256 Hash, int Length);

/// <param name="ObservedUtcTicks">When the file was stat'ed for this entry (0 = unknown; <see cref="ChunkCache.Save"/> then uses its own now).</param>
/// <param name="FormatId">
/// The format whose tiling <paramref name="Chunks"/> follows (<c>""</c> = the plain chunker). An entry is only served
/// for the same format id, so a plain list is never used for a format file or the reverse.
/// </param>
internal sealed record CachedFile(string Path, long Size, long LastWriteUtcTicks, Hash256 FileHash, CachedChunk[] Chunks,
    long ObservedUtcTicks = 0, string FormatId = "");

/// <summary>
/// Persistent per-file chunk lists (<c>.chunkferry/chunkcache.bin</c>), keyed by (path, size, last-write ticks, format id)
/// and valid only for one set of chunking parameters. The file is untrusted on read: any parse error, bound violation,
/// version or parameter mismatch yields an empty cache plus a warning, never an exception. It ends with the SHA-256 of all
/// before it: a damaged file hash would make an untouched file look like the player's edit, which updates then keep.
/// </summary>
internal sealed class ChunkCache
{
    private static readonly byte[] Magic = "CFCC"u8.ToArray();
    private const ushort FormatVersion = 2;
    private const long MaxCacheFileBytes = 128L * 1024 * 1024;
    private const int MaxPathBytes = 4096;
    private const int MinEntryBytes = 2 + 1 + 1 + 8 + 8 + 32 + 4;
    private const int ChunkEntryBytes = 32 + 4;
    private static readonly TimeSpan RacyWindow = TimeSpan.FromSeconds(2);

    private readonly object _gate = new();
    private readonly Dictionary<string, CachedFile> _files = new(StringComparer.Ordinal);
    private readonly ChunkingParameters _chunking;

    private ChunkCache(ChunkingParameters chunking) => _chunking = chunking;

    public int Count { get { lock (_gate) return _files.Count; } }

    /// <summary>A cache with no entries (repair: every file is re-hashed, and the rebuilt cache replaces the old one).</summary>
    public static ChunkCache CreateEmpty(ChunkingParameters chunking)
    {
        ArgumentNullException.ThrowIfNull(chunking);
        return new ChunkCache(chunking);
    }

    public static ChunkCache Load(string path, ChunkingParameters chunking, out string? warning)
    {
        ArgumentNullException.ThrowIfNull(chunking);
        warning = null;
        var cache = new ChunkCache(chunking);
        byte[] data;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return cache;
            if (info.Length > MaxCacheFileBytes)
            {
                warning = "Ignoring oversized chunk cache.";
                return cache;
            }
            data = File.ReadAllBytes(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            warning = $"Ignoring unreadable chunk cache: {ex.Message}";
            return cache;
        }

        var parsed = new Dictionary<string, CachedFile>(StringComparer.Ordinal);
        var error = TryParse(data, chunking, parsed);
        if (error is not null)
        {
            warning = $"Ignoring chunk cache: {error}";
            return cache;
        }

        foreach (var (k, v) in parsed) cache._files[k] = v;
        return cache;
    }

    /// <param name="formatId">The format the caller will chunk the file with (<c>""</c> = plain); a different one is a miss.</param>
    public bool TryGet(string path, long size, long lastWriteUtcTicks, string formatId, out CachedFile file)
    {
        ArgumentNullException.ThrowIfNull(formatId);
        lock (_gate)
        {
            if (_files.TryGetValue(path, out var f) && f.Size == size && f.LastWriteUtcTicks == lastWriteUtcTicks &&
                string.Equals(f.FormatId, formatId, StringComparison.Ordinal))
            {
                file = f;
                return true;
            }
        }
        file = null!;
        return false;
    }

    public void Set(CachedFile file)
    {
        ArgumentNullException.ThrowIfNull(file);
        lock (_gate) _files[file.Path] = file;
    }

    public void Remove(string path)
    {
        lock (_gate) _files.Remove(path);
    }

    /// <summary>Drops every entry whose path is not in <paramref name="keep"/> so the cache does not grow without bound.</summary>
    public void Retain(IReadOnlySet<string> keep)
    {
        lock (_gate)
        {
            foreach (var key in _files.Keys.Where(k => !keep.Contains(k)).ToList()) _files.Remove(key);
        }
    }

    /// <summary>
    /// Writes the cache atomically (tmp, flush to disk, move). Entries whose mtime is within 2 s of the time the
    /// file was observed (or <paramref name="nowUtc"/> when unknown) are dropped: the file could still change
    /// without changing its timestamp.
    /// </summary>
    public void Save(string path, DateTime nowUtc)
    {
        if (_chunking.Normalization is < 0 or > byte.MaxValue)
            throw new InvalidOperationException("Normalization does not fit the cache header.");
        var alg = Encoding.ASCII.GetBytes(_chunking.Algorithm);
        if (alg.Length > byte.MaxValue) throw new InvalidOperationException("Algorithm id too long for the cache header.");

        var cutoff = nowUtc.ToUniversalTime().Ticks - RacyWindow.Ticks;
        CachedFile[] entries;
        lock (_gate)
        {
            entries = _files.Values
                .Where(f => f.LastWriteUtcTicks < (f.ObservedUtcTicks != 0 ? f.ObservedUtcTicks - RacyWindow.Ticks : cutoff) &&
                            Encoding.UTF8.GetByteCount(f.Path) <= MaxPathBytes && IsStorableFormatId(f.FormatId))
                .OrderBy(f => f.Path, StringComparer.Ordinal)
                .ToArray();
        }

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var tmp = path + ".tmp";
        try
        {
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024))
            {
                using var sha = SHA256.Create();
                using (var hashed = new CryptoStream(fs, sha, CryptoStreamMode.Write, leaveOpen: true))
                using (var w = new BinaryWriter(new BufferedStream(hashed, 64 * 1024), Encoding.UTF8))
                {
                    w.Write(Magic);
                    w.Write(FormatVersion);
                    w.Write((ushort)0);
                    w.Write((byte)alg.Length);
                    w.Write(alg);
                    w.Write((uint)_chunking.MinSize);
                    w.Write((uint)_chunking.AverageSize);
                    w.Write((uint)_chunking.MaxSize);
                    w.Write((byte)_chunking.Normalization);
                    w.Write((uint)entries.Length);
                    Span<byte> hash = stackalloc byte[32];
                    foreach (var e in entries)
                    {
                        var p = Encoding.UTF8.GetBytes(e.Path);
                        w.Write((ushort)p.Length);
                        w.Write(p);
                        w.Write((byte)e.FormatId.Length);
                        w.Write(Encoding.ASCII.GetBytes(e.FormatId));
                        w.Write(e.Size);
                        w.Write(e.LastWriteUtcTicks);
                        e.FileHash.CopyTo(hash);
                        w.Write(hash);
                        w.Write((uint)e.Chunks.Length);
                        foreach (var c in e.Chunks)
                        {
                            c.Hash.CopyTo(hash);
                            w.Write(hash);
                            w.Write((uint)c.Length);
                        }
                    }
                }
                fs.Write(sha.Hash!);
                fs.Flush(true);
            }
            File.Move(tmp, path, overwrite: true);
        }
        catch
        {
            try { File.Delete(tmp); } catch (IOException) { }
            throw;
        }
    }

    private static string? TryParse(byte[] data, ChunkingParameters chunking, Dictionary<string, CachedFile> into)
    {
        var r = new Cursor(data);
        if (!r.TryRead(4, out var magic) || !magic.SequenceEqual(Magic)) return "bad magic";
        if (!r.TryU16(out var version)) return "truncated header";
        if (version != FormatVersion) return $"unsupported version {version}";
        if (!r.TryU16(out _)) return "truncated header";
        if (!r.TryU8(out var algLen) || !r.TryRead(algLen, out var alg)) return "truncated header";
        if (!r.TryU32(out var min) || !r.TryU32(out var avg) || !r.TryU32(out var max) || !r.TryU8(out var norm) ||
            !r.TryU32(out var count))
            return "truncated header";

        if (Encoding.ASCII.GetString(alg) != chunking.Algorithm || min != chunking.MinSize ||
            avg != chunking.AverageSize || max != chunking.MaxSize || norm != chunking.Normalization)
            return "chunking parameters changed";

        // Bound the count by what the remaining bytes could possibly hold before trusting it.
        if (count > (uint)(r.Remaining / MinEntryBytes)) return "entry count exceeds file size";

        for (uint i = 0; i < count; i++)
        {
            if (!r.TryU16(out var pathLen) || pathLen == 0 || pathLen > MaxPathBytes || !r.TryRead(pathLen, out var pathBytes))
                return "bad entry path";
            string path;
            try { path = new UTF8Encoding(false, true).GetString(pathBytes); }
            catch (ArgumentException) { return "path is not valid UTF-8"; }
            if (!ManifestPath.IsValid(path, out _)) return "unsafe entry path";
            if (!r.TryU8(out var formatLen) || !r.TryRead(formatLen, out var formatBytes)) return "truncated entry";
            foreach (var b in formatBytes)
                if (b is < (byte)'!' or > (byte)'~') return "bad format id";
            var formatId = Encoding.ASCII.GetString(formatBytes);
            // A plain list holds chunks up to the chunker's MaxSize; a format tiling up to ReleaseValidator.MaxChunkSize.
            var maxChunk = ReleaseValidator.MaxChunkLength(formatId.Length == 0 ? null : formatId, chunking.MaxSize);

            if (!r.TryI64(out var size) || !r.TryI64(out var mtime) || size < 0) return "bad entry header";
            if (!r.TryRead(32, out var fileHash) || !r.TryU32(out var chunkCount)) return "truncated entry";
            if (chunkCount > (uint)(r.Remaining / ChunkEntryBytes)) return "chunk count exceeds file size";

            var chunks = new CachedChunk[chunkCount];
            long total = 0;
            for (var c = 0; c < chunks.Length; c++)
            {
                if (!r.TryRead(32, out var h) || !r.TryU32(out var len)) return "truncated chunk";
                if (len == 0 || len > maxChunk) return "chunk length out of range";
                total += len;
                chunks[c] = new CachedChunk(new Hash256(h), (int)len);
            }
            if (total != size) return "chunk lengths do not sum to file size";
            if (!into.TryAdd(path, new CachedFile(path, size, mtime, new Hash256(fileHash), chunks, FormatId: formatId))) return "duplicate entry";
        }

        if (!r.TryRead(SHA256.HashSizeInBytes, out var checksum)) return "truncated checksum";
        if (r.Remaining != 0) return "trailing bytes";
        return checksum.SequenceEqual(SHA256.HashData(data.AsSpan(0, data.Length - checksum.Length))) ? null : "wrong checksum";
    }

    /// <summary>Printable ASCII, at most 255 bytes (the u8 length prefix); <c>""</c> is plain.</summary>
    private static bool IsStorableFormatId(string id)
    {
        if (id.Length > byte.MaxValue) return false;
        foreach (var c in id)
            if (c is < '!' or > '~') return false;
        return true;
    }

    private sealed class Cursor(byte[] data)
    {
        private int _pos;
        public int Remaining => data.Length - _pos;

        public bool TryRead(int n, out ReadOnlySpan<byte> span)
        {
            if (n < 0 || n > Remaining) { span = default; return false; }
            span = data.AsSpan(_pos, n);
            _pos += n;
            return true;
        }

        public bool TryU8(out byte v)
        {
            if (!TryRead(1, out var s)) { v = 0; return false; }
            v = s[0];
            return true;
        }

        public bool TryU16(out ushort v)
        {
            if (!TryRead(2, out var s)) { v = 0; return false; }
            v = BinaryPrimitives.ReadUInt16LittleEndian(s);
            return true;
        }

        public bool TryU32(out uint v)
        {
            if (!TryRead(4, out var s)) { v = 0; return false; }
            v = BinaryPrimitives.ReadUInt32LittleEndian(s);
            return true;
        }

        public bool TryI64(out long v)
        {
            if (!TryRead(8, out var s)) { v = 0; return false; }
            v = BinaryPrimitives.ReadInt64LittleEndian(s);
            return true;
        }
    }
}
