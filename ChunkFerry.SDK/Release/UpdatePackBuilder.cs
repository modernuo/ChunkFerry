using System.Security.Cryptography;
using ChunkFerry.Common.Hashing;
using ChunkFerry.Common.Release;
using Microsoft.Win32.SafeHandles;

namespace ChunkFerry.SDK.Release;

/// <summary>Options of <see cref="UpdatePackBuilder.BuildAsync"/>.</summary>
public sealed class UpdatePackOptions
{
    /// <summary>zstd level of the patches.</summary>
    public int CompressionLevel { get; init; } = 19;

    /// <summary>Threads to use.</summary>
    public int MaxParallelism { get; init; } = Environment.ProcessorCount;
}

/// <summary>An update pack on disk, inside the new release's folder.</summary>
/// <param name="From">SHA-256 of the old release's manifest.json.zst, lowercase hex.</param>
/// <param name="IndexPath">The index file, relative to the release's folder.</param>
/// <param name="IndexSize">Its size in bytes, for channel.json.</param>
/// <param name="IndexSha256">Its SHA-256, for channel.json.</param>
/// <param name="DataPath">The data file, relative to the release's folder; null when no chunk has a patch.</param>
/// <param name="DataSize">Its size in bytes.</param>
/// <param name="Patches">How many chunks have a patch.</param>
/// <param name="Reused">True when the pack was already there.</param>
public sealed record UpdatePack(string From, string IndexPath, long IndexSize, string IndexSha256, string? DataPath, long DataSize,
    int Patches, bool Reused);

/// <summary>
/// Makes update packs: what an install of one earlier release needs to become the new one, with changed data as patches
/// against data the install has. Packs only add to a release: clients without the earlier release, and files damaged or
/// changed by the player, use the release's own chunks.
/// </summary>
public static class UpdatePackBuilder
{
    // Old data per patch. More finds a little more, but costs build time and client reads.
    private const int MaxBaseBytes = 4 * 1024 * 1024;
    // Old data on each side of where a changed chunk is expected, for changes too dense to share a sample.
    private const int NeighbourBytes = 128 * 1024;

    /// <summary>The value of <c>current.releaseSha256</c> in channel.json for a release folder; null when it cannot have packs.</summary>
    /// <exception cref="InvalidReleaseException">The release is invalid.</exception>
    public static string? GetReleaseSha256(string releaseDirectory) =>
        ReleaseFolder.Load(releaseDirectory).Snapshot is { } snapshot ? ReleaseSnapshot.Sha256(snapshot) : null;

    /// <summary>The packs in a release folder that are complete, for example to list them again after a rollback.</summary>
    public static IReadOnlyList<UpdatePack> Find(string releaseDirectory, IEnumerable<string> oldReleaseDirectories)
    {
        ArgumentNullException.ThrowIfNull(oldReleaseDirectories);
        var release = ReleaseFolder.Load(releaseDirectory);
        var packs = new List<UpdatePack>();
        foreach (var directory in oldReleaseDirectories)
            if (TryReuse(ReleaseFolder.Load(directory), release) is { } pack)
                packs.Add(pack);
        return packs;
    }

    /// <summary>
    /// Writes the pack from the release in <paramref name="oldReleaseDirectory"/> into <paramref name="newReleaseDirectory"/>
    /// (or returns the one already there). Returns null when a release cannot be described by a pack.
    /// </summary>
    /// <param name="progress">The fraction done, 0 to 1; reported from worker threads.</param>
    /// <exception cref="InvalidReleaseException">A release is invalid or damaged.</exception>
    public static Task<UpdatePack?> BuildAsync(string oldReleaseDirectory, string newReleaseDirectory, UpdatePackOptions? options = null,
        IProgress<double>? progress = null, CancellationToken ct = default) =>
        Task.Run(() =>
        {
            try
            {
                return Build(oldReleaseDirectory, newReleaseDirectory, options ?? new UpdatePackOptions(), progress, ct);
            }
            catch (AggregateException ex)
            {
                // Several threads can meet the same problem; one report is enough.
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(ex.Flatten().InnerExceptions[0]);
                throw;
            }
        }, ct);

    private static UpdatePack? Build(string oldDirectory, string newDirectory, UpdatePackOptions options, IProgress<double>? progress, CancellationToken ct)
    {
        using var old = ReleaseFolder.Load(oldDirectory);
        using var current = ReleaseFolder.Load(newDirectory);
        if (old.Snapshot is null || current.Snapshot is null || old.ManifestSha256 == current.ManifestSha256) return null;
        if (TryReuse(old, current) is { } existing) return existing;

        var dataPath = Path.Combine(newDirectory, ReleaseLayout.UpdateDataPath(old.ManifestSha256));
        var indexPath = Path.Combine(newDirectory, ReleaseLayout.UpdatePackPath(old.ManifestSha256));
        Directory.CreateDirectory(Path.GetDirectoryName(dataPath)!);
        File.Delete(indexPath); // the index makes the pack complete, so it goes first and comes last
        var temp = dataPath + ".tmp";
        try
        {
            List<ChunkPatch> patches;
            using (var data = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20))
                patches = WritePatches(old, current, data, options, progress, ct);
            if (UpdatePackFormat.TryEncode(old.Snapshot, current.Snapshot, patches) is not { } index) return null;
            if (patches.Count > 0) File.Move(temp, dataPath, overwrite: true);
            else File.Delete(dataPath);
            File.WriteAllBytes(indexPath + ".tmp", index);
            File.Move(indexPath + ".tmp", indexPath, overwrite: true);
            return Describe(old.ManifestSha256, index, patches, reused: false);
        }
        finally
        {
            File.Delete(temp);
        }
    }

    private static List<ChunkPatch> WritePatches(ReleaseFolder old, ReleaseFolder current, Stream data, UpdatePackOptions options,
        IProgress<double>? progress, CancellationToken ct)
    {
        var patches = new List<ChunkPatch>();
        var changed = ChangedChunks(old.Table, current.Table);
        if (changed.Count == 0 || old.Table.Chunks.Count == 0) return patches;
        var parallel = new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, options.MaxParallelism), CancellationToken = ct };

        // Reading the old release is most of the work of a small update, and compressing most of a large one.
        var oldBytes = old.Table.Chunks.Sum(c => (long)c.Length);
        double total = oldBytes + changed.Sum(c => 40.0 * current.Table.Chunks[c.Chunk].Length);
        long done = 0;
        var finder = new OldDataFinder(oldBytes);
        Parallel.For(0, old.Table.Chunks.Count, parallel, i =>
        {
            var chunk = old.ReadChunk(i);
            finder.Add(i, chunk);
            if (i % 256 == 0) progress?.Report(Interlocked.Read(ref done) / total);
            Interlocked.Add(ref done, chunk.Length);
        });

        // In batches, so the frames are written in order without holding them all.
        var batch = Math.Max(64, parallel.MaxDegreeOfParallelism * 8);
        long offset = 0;
        for (var start = 0; start < changed.Count; start += batch)
        {
            var results = new (byte[] Frame, int[] Base)?[Math.Min(batch, changed.Count - start)];
            Parallel.For(0, results.Length, parallel, i =>
            {
                var (chunk, neighbours) = changed[start + i];
                var raw = current.ReadChunk(chunk);
                var bases = ChooseBase(old.Table, finder.Find(raw), neighbours);
                if (bases.Length > 0)
                {
                    var prefix = new byte[bases.Sum(b => old.Table.Chunks[b].Length)];
                    var at = 0;
                    foreach (var b in bases)
                    {
                        old.ReadChunk(b).CopyTo(prefix, at);
                        at += old.Table.Chunks[b].Length;
                    }
                    var frame = ChunkCodec.CompressPatch(raw, prefix, options.CompressionLevel);
                    // A patch costs the client disk reads and a place in the index, so it must save something.
                    if (frame.Length + 32 < current.Table.Chunks[chunk].CompressedLength * 0.95) results[i] = (frame, bases);
                }
                progress?.Report(Math.Min(1, Interlocked.Add(ref done, 40L * raw.Length) / total));
            });
            for (var i = 0; i < results.Length; i++)
            {
                if (results[i] is not { } patch) continue;
                data.Write(patch.Frame);
                patches.Add(new ChunkPatch(changed[start + i].Chunk, offset, patch.Frame.Length, patch.Base));
                offset += patch.Frame.Length;
            }
        }
        return patches;
    }

    /// <summary>The chosen old chunks in index order, which keeps runs together: matches then cross chunk borders.</summary>
    private static int[] ChooseBase(ChunkTable old, List<int> shared, int[] neighbours)
    {
        var chosen = new HashSet<int>();
        var bytes = 0;
        foreach (var chunk in neighbours.Concat(shared))
        {
            var length = old.Chunks[chunk].Length;
            if (chosen.Count == UpdatePackFormat.MaxBaseChunks) break;
            if (bytes + length > MaxBaseBytes || !chosen.Add(chunk)) continue;
            bytes += length;
        }
        var result = chosen.ToArray();
        Array.Sort(result);
        return result;
    }

    /// <summary>
    /// Every chunk the old release lacks, in index order, with the old chunks around the place it is expected at: as far
    /// from the last unchanged chunk before it as in the new file.
    /// </summary>
    private static List<(int Chunk, int[] Neighbours)> ChangedChunks(ChunkTable old, ChunkTable current)
    {
        var place = new Dictionary<Hash256, (int File, int Ref)>(old.Chunks.Count);
        var offsets = new long[old.FileCount][];
        for (var f = 0; f < old.FileCount; f++)
        {
            var refs = old.GetFileChunks(f);
            offsets[f] = new long[refs.Length + 1];
            for (var r = 0; r < refs.Length; r++)
            {
                place.TryAdd(old.Chunks[refs[r]].Hash, (f, r));
                offsets[f][r + 1] = offsets[f][r] + old.Chunks[refs[r]].Length;
            }
        }

        var changed = new SortedDictionary<int, int[]>();
        for (var f = 0; f < current.FileCount; f++)
        {
            var refs = current.GetFileChunks(f);
            var oldFile = -1;
            long shift = 0; // old offset minus new offset
            // A change at the start of the file: take the place from the first unchanged chunk after it.
            long at = 0;
            foreach (var r in refs)
            {
                if (place.TryGetValue(current.Chunks[r].Hash, out var p))
                {
                    (oldFile, shift) = (p.File, offsets[p.File][p.Ref] - at);
                    break;
                }
                at += current.Chunks[r].Length;
            }
            at = 0;
            foreach (var r in refs)
            {
                var chunk = current.Chunks[r];
                if (place.TryGetValue(chunk.Hash, out var p)) (oldFile, shift) = (p.File, offsets[p.File][p.Ref] - at);
                else if (!changed.ContainsKey(r))
                    changed[r] = oldFile < 0 ? [] : Around(old.GetFileChunks(oldFile), offsets[oldFile], at + shift, chunk.Length);
                at += chunk.Length;
            }
        }
        return [.. changed.Select(c => (c.Key, c.Value))];
    }

    private static int[] Around(ReadOnlySpan<int> refs, long[] offsets, long start, int length)
    {
        var found = new List<int>();
        var first = Array.BinarySearch(offsets, Math.Max(0, start - NeighbourBytes));
        for (var r = first >= 0 ? first : ~first - 1; r < refs.Length && offsets[r] < start + length + NeighbourBytes; r++)
            found.Add(refs[r]);
        return [.. found];
    }

    private static UpdatePack? TryReuse(ReleaseFolder old, ReleaseFolder current)
    {
        if (old.Snapshot is null || current.Snapshot is null) return null;
        var file = new FileInfo(Path.Combine(current.Directory, ReleaseLayout.UpdatePackPath(old.ManifestSha256)));
        if (!file.Exists || file.Length > UpdatePackFormat.MaxFileSize) return null;
        try
        {
            var index = File.ReadAllBytes(file.FullName);
            if (!UpdatePackFormat.ApplySnapshot(index, old.Snapshot).AsSpan().SequenceEqual(current.Snapshot)) return null;
            var (patches, dataSize) = UpdatePackFormat.ReadPatches(index, old.Table, current.Table);
            var data = new FileInfo(Path.Combine(current.Directory, ReleaseLayout.UpdateDataPath(old.ManifestSha256)));
            return patches.Count > 0 && (!data.Exists || data.Length != dataSize) ? null
                : Describe(old.ManifestSha256, index, patches, reused: true);
        }
        catch (InvalidReleaseException)
        {
            return null;
        }
    }

    private static UpdatePack Describe(string from, byte[] index, IReadOnlyList<ChunkPatch> patches, bool reused) =>
        new(from, ReleaseLayout.UpdatePackPath(from), index.Length, Convert.ToHexStringLower(SHA256.HashData(index)),
            patches.Count > 0 ? ReleaseLayout.UpdateDataPath(from) : null,
            patches.Count > 0 ? patches[^1].Offset + patches[^1].CompressedLength : 0, patches.Count, reused);

    /// <summary>A built release on disk, with random access to its chunks.</summary>
    private sealed class ReleaseFolder : IDisposable
    {
        private readonly Lock _gate = new();
        private readonly ReleaseManifest _manifest;
        private readonly SafeFileHandle?[] _bundles;

        private ReleaseFolder(string directory, string manifestSha256, ReleaseManifest manifest, ChunkTable table, byte[]? snapshot)
        {
            (Directory, ManifestSha256, _manifest, Table, Snapshot) = (directory, manifestSha256, manifest, table, snapshot);
            _bundles = new SafeFileHandle?[manifest.Bundles.Count];
        }

        public string Directory { get; }
        public string ManifestSha256 { get; }
        public ChunkTable Table { get; }
        public byte[]? Snapshot { get; }

        public static ReleaseFolder Load(string directory)
        {
            ArgumentException.ThrowIfNullOrEmpty(directory);
            var file = File.ReadAllBytes(Path.Combine(directory, ReleaseLayout.ManifestFileName));
            var json = ReleaseMetadata.DecodeManifestJson(file);
            var manifest = ReleaseMetadata.ParseManifest(json);
            ReleaseValidator.Validate(manifest);
            if (manifest.Bundles.Any(b => b.Version is not null))
                throw new InvalidReleaseException($"The release in '{directory}' shares bundles with another one, which update packs do not support.");
            var tableFile = File.ReadAllBytes(Path.Combine(directory, ReleaseLayout.ChunkTableFileName));
            var table = ReleaseMetadata.DecodeChunkTable(tableFile, manifest.ChunkTable, manifest.Files.Count);
            ReleaseValidator.Validate(manifest, table);
            return new ReleaseFolder(directory, Convert.ToHexStringLower(SHA256.HashData(file)), manifest, table,
                ReleaseSnapshot.TryEncode(json, table));
        }

        public byte[] ReadChunk(int index)
        {
            var record = Table.Chunks[index];
            var handle = _bundles[record.Bundle] ?? Open(record.Bundle);
            var frame = new byte[record.CompressedLength];
            for (var done = 0; done < frame.Length;)
            {
                var n = RandomAccess.Read(handle, frame.AsSpan(done), record.Offset + done);
                if (n == 0) throw new InvalidReleaseException($"Bundle {_manifest.Bundles[record.Bundle].Path} in '{Directory}' is too short.");
                done += n;
            }
            var data = new byte[record.Length];
            try
            {
                ChunkCodec.DecodeAndVerify(record, index, frame, data);
            }
            catch (Exception ex) when (ex is InvalidDataException or ChunkIntegrityException)
            {
                throw new InvalidReleaseException($"Bundle {_manifest.Bundles[record.Bundle].Path} in '{Directory}' is damaged. {ex.Message}");
            }
            return data;
        }

        private SafeFileHandle Open(int bundle)
        {
            lock (_gate)
                return _bundles[bundle] ??= File.OpenHandle(Path.Combine(Directory, _manifest.Bundles[bundle].Path));
        }

        public void Dispose()
        {
            foreach (var handle in _bundles) handle?.Dispose();
        }
    }
}
