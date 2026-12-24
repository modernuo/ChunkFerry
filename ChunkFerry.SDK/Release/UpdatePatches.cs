using ChunkFerry.Common.Release;
using ChunkFerry.SDK.Index;

namespace ChunkFerry.SDK.Release;

/// <summary>The chunk patches of an update pack from the installed release, before anything is known about the local files.</summary>
/// <param name="DataPath">Path of the data file inside the release's folder.</param>
/// <param name="BaseTable">The installed release's chunk table, which <see cref="ChunkPatch.Base"/> refers to.</param>
internal sealed record UpdatePatches(string DataPath, long DataSize, IReadOnlyList<ChunkPatch> Patches, ChunkTable BaseTable)
{
    /// <summary>
    /// <paramref name="release"/> with every usable patch in place of its chunk: the record points into the data file
    /// (as one more bundle), so planning, range requests and retries treat it like any chunk. A patch is usable when all
    /// its old chunks are in <paramref name="local"/>. Returns the release itself when there is nothing to use.
    /// </summary>
    public static LoadedRelease Apply(LoadedRelease release, LocalChunkIndex local)
    {
        if (release.Patches is not { } patches || release.Patched is not null) return release;
        var records = release.Chunks.Chunks.ToArray();
        var bases = new Dictionary<int, LocalChunkRef[]>();
        foreach (var patch in patches.Patches)
        {
            var record = records[patch.Chunk];
            if (patch.CompressedLength >= record.CompressedLength || local.TryFind(record.Hash, out _)) continue;
            var places = new LocalChunkRef[patch.Base.Count];
            var found = true;
            for (var i = 0; i < places.Length && found; i++)
            {
                var old = patches.BaseTable.Chunks[patch.Base[i].Chunk];
                found = local.TryFind(old.Hash, out var place) && place.Length == old.Length;
                places[i] = new LocalChunkRef(place.FileId, place.Offset + patch.Base[i].Start, patch.Base[i].Length);
            }
            if (!found) continue;
            bases[patch.Chunk] = places;
            records[patch.Chunk] = record with
            {
                Bundle = release.Manifest.Bundles.Count,
                Offset = patch.Offset,
                CompressedLength = patch.CompressedLength,
                Transform = ChunkCodec.PatchTransform,
            };
        }
        if (bases.Count == 0) return release;
        return release with
        {
            Manifest = release.Manifest with { Bundles = [.. release.Manifest.Bundles, new BundleRef(patches.DataPath, patches.DataSize)] },
            Chunks = release.Chunks.WithRecords(records),
            Patched = new PatchedFetch(release, bases),
        };
    }
}

/// <summary>Marks a release whose chunk records point at patches.</summary>
/// <param name="Full">The release as published, to fetch a chunk whole when its patch fails.</param>
/// <param name="Bases">Patched chunk → where its old data is in the install, in order.</param>
internal sealed record PatchedFetch(LoadedRelease Full, IReadOnlyDictionary<int, LocalChunkRef[]> Bases);
