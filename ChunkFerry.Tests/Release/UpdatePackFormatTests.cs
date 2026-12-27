using ChunkFerry.Common.Release;
using ChunkFerry.Tests.Infrastructure;

namespace ChunkFerry.Tests.Release;

public sealed class UpdatePackFormatTests : IDisposable
{
    private readonly ReleaseFixture _fx = new();
    public void Dispose() => _fx.Dispose();

    private async Task<(byte[] Json, ChunkTable Table, byte[] Snapshot)> BuildAsync(string version)
    {
        await _fx.BuildAsync(version, chunking: new() { MinSize = 2048, AverageSize = 4096, MaxSize = 8192 });
        var dir = _fx.VersionDirectory(version);
        var json = ReleaseMetadata.DecodeManifestJson(File.ReadAllBytes(Path.Combine(dir, ReleaseLayout.ManifestFileName)));
        var manifest = ReleaseMetadata.ParseManifest(json);
        var table = ReleaseMetadata.DecodeChunkTable(File.ReadAllBytes(Path.Combine(dir, ReleaseLayout.ChunkTableFileName)),
            manifest.ChunkTable, manifest.Files.Count);
        return (json, table, ReleaseSnapshot.TryEncode(json, table)!);
    }

    private async Task<((byte[] Json, ChunkTable Table, byte[] Snapshot) Old, (byte[] Json, ChunkTable Table, byte[] Snapshot) New)> TwoAsync()
    {
        _fx.Tree.Add("a.bin", TestTrees.Random(50_000, 1));
        _fx.Tree.Add("b.bin", TestTrees.Random(20_000, 2));
        _fx.Tree.Add("copy-of-a.bin", TestTrees.Random(50_000, 1));
        _fx.Tree.Add("empty.bin", []);
        var old = await BuildAsync("1.0.0");
        _fx.Tree.Add("b.bin", TestTrees.Random(20_000, 3));
        return (old, await BuildAsync("2.0.0"));
    }

    private static PatchBase Whole(ChunkTable table, int chunk) => new(chunk, 0, table.Chunks[chunk].Length);

    [Fact]
    public async Task Snapshot_RoundTrips()
    {
        var (_, (json, table, snapshot)) = await TwoAsync();
        var (manifest, decoded) = ReleaseSnapshot.Decode(snapshot);

        Assert.Equal("2.0.0", manifest.Version);
        Assert.Equal(json, ReleaseSnapshot.ManifestJson(snapshot).ToArray());
        Assert.Equal(table.Chunks, decoded.Chunks);
        Assert.Equal(table.FileCount, decoded.FileCount);
        for (var f = 0; f < table.FileCount; f++) Assert.Equal(table.GetFileChunks(f).ToArray(), decoded.GetFileChunks(f).ToArray());
        ReleaseValidator.Validate(manifest, decoded);
        Assert.Equal(snapshot, ReleaseSnapshot.TryEncode(json, decoded));
        Assert.Equal(snapshot, ReleaseSnapshot.Decompress(ReleaseSnapshot.Compress(snapshot)));
    }

    [Fact]
    public void Snapshot_KeepsGapsAndBundleSteps()
    {
        var hash = new ChunkFerry.Common.Hashing.Hash256(new byte[32]);
        ChunkRecord[] chunks = [new(hash, 1, 5, 10, 20, 0), new(hash, 1, 20, 1, 1, 0), new(hash, 4, 0, 7, 7, 0)];
        var json = "{}"u8.ToArray();
        var table = new ChunkTable(chunks, [0, 1, 0, 2], [0, 2, 4]);
        var snapshot = ReleaseSnapshot.TryEncode(json, table)!;
        // Only the table matters here, and "{}" is not a manifest.
        Assert.Throws<InvalidReleaseException>(() => ReleaseSnapshot.Decode(snapshot));
        Assert.Null(ReleaseSnapshot.TryEncode(json, new ChunkTable([chunks[2], chunks[0]], [0, 1], [0, 2])));
        Assert.Null(ReleaseSnapshot.TryEncode(json, new ChunkTable([chunks[1], chunks[0]], [0, 1], [0, 2])));
        Assert.Null(ReleaseSnapshot.TryEncode(json, new ChunkTable(chunks, [1, 0], [0, 2])));
        Assert.Null(ReleaseSnapshot.TryEncode(json, new ChunkTable([chunks[0] with { Transform = 1 }], [0], [0, 1])));
    }

    [Fact]
    public async Task DamagedSnapshot_IsRejectedOrDecodes_NeverAnotherException()
    {
        var (_, (_, _, snapshot)) = await TwoAsync();
        var random = new Random(5);
        for (var i = 0; i < 1500; i++)
        {
            var bad = snapshot.ToArray();
            for (var k = 0; k <= i % 3; k++) bad[random.Next(bad.Length)] = (byte)random.Next(256);
            if (i % 5 == 0) bad = bad[..random.Next(bad.Length)];
            try { ReleaseSnapshot.Decode(bad); } catch (InvalidReleaseException) { }
        }
    }

    [Fact]
    public async Task Pack_RoundTrips()
    {
        var (old, current) = await TwoAsync();
        ChunkPatch[] patches = [new(1, 0, 30, [Whole(old.Table, 2), new(3, 1024, 1024), Whole(old.Table, 1)]), new(4, 30, 7, [Whole(old.Table, old.Table.Chunks.Count - 1)])];
        var file = UpdatePackFormat.TryEncode(old.Snapshot, current.Snapshot, patches)!;

        Assert.Equal(current.Snapshot, UpdatePackFormat.ApplySnapshot(file, old.Snapshot));
        var (read, size) = UpdatePackFormat.ReadPatches(file, old.Table, current.Table);
        Assert.Equal(37, size);
        Assert.Equal(2, read.Count);
        for (var i = 0; i < 2; i++)
        {
            Assert.Equal((patches[i].Chunk, patches[i].Offset, patches[i].CompressedLength), (read[i].Chunk, read[i].Offset, read[i].CompressedLength));
            Assert.Equal(patches[i].Base, read[i].Base);
        }
    }

    [Fact]
    public async Task DamagedPack_IsRejectedOrDecodes_NeverAnotherException()
    {
        var (old, current) = await TwoAsync();
        var file = UpdatePackFormat.TryEncode(old.Snapshot, current.Snapshot, [new(1, 0, 30, [Whole(old.Table, 2), Whole(old.Table, 3), Whole(old.Table, 1)]), new(4, 30, 7, [Whole(old.Table, 0)])])!;
        var random = new Random(6);
        for (var i = 0; i < 1500; i++)
        {
            var bad = file.ToArray();
            for (var k = 0; k <= i % 3; k++) bad[random.Next(i % 2 == 0 ? 40 : bad.Length)] = (byte)random.Next(256);
            if (i % 5 == 0) bad = bad[..random.Next(bad.Length)];
            try { UpdatePackFormat.ApplySnapshot(bad, old.Snapshot); } catch (InvalidReleaseException) { }
            try { UpdatePackFormat.ReadPatches(bad, old.Table, current.Table); } catch (InvalidReleaseException) { }
        }
    }

    [Fact]
    public async Task PatchesOutsideTheTables_AreRejected()
    {
        var (old, current) = await TwoAsync();
        void Rejected(ChunkPatch patch) => Assert.Throws<InvalidReleaseException>(() => UpdatePackFormat.ReadPatches(
            UpdatePackFormat.TryEncode(old.Snapshot, current.Snapshot, [patch])!, old.Table, current.Table));
        Rejected(new(current.Table.Chunks.Count, 0, 5, [Whole(old.Table, 0)]));
        Rejected(new(0, 0, 1 << 22, [Whole(old.Table, 0)]));

        // Base parts: written for the old table, read with tables they do not fit.
        var last = old.Table.Chunks.Count - 1;
        ChunkRecord[] Shorter(int chunk, int length) => [.. old.Table.Chunks.Select((c, i) => i == chunk ? c with { Length = length } : c)];
        void DoesNotFit(PatchBase part, ChunkRecord[] chunks) => Assert.Throws<InvalidReleaseException>(() => UpdatePackFormat.ReadPatches(
            UpdatePackFormat.TryEncode(old.Snapshot, current.Snapshot, [new(0, 0, 5, [part])])!, new ChunkTable(chunks, [], [0]), current.Table));
        DoesNotFit(Whole(old.Table, last), [.. old.Table.Chunks.Take(last)]);
        DoesNotFit(new(0, 1024, 1024), Shorter(0, 1024)); // starts at the end
        DoesNotFit(new(0, 1024, old.Table.Chunks[0].Length - 1024), Shorter(0, 1000)); // starts past the end
        DoesNotFit(new(0, 0, 2048), Shorter(0, 2047));
    }

    [Fact]
    public async Task BasePartsTheFormatCannotHold_AreNotWritten()
    {
        var (old, current) = await TwoAsync();
        var chunk = Enumerable.Range(0, old.Table.Chunks.Count).First(i => old.Table.Chunks[i].Length % 1024 != 0);
        var size = old.Table.Chunks[chunk].Length;
        byte[]? Write(params PatchBase[] parts) => UpdatePackFormat.TryEncode(old.Snapshot, current.Snapshot, [new(0, 0, 5, parts)]);
        void Refused(params PatchBase[] parts) => Assert.Throws<ArgumentException>(() => Write(parts));

        Refused(new PatchBase(chunk, 0, 1500)); // would be read as the whole chunk
        Refused(new PatchBase(chunk, 0, size + 1));
        Refused(new PatchBase(chunk, 0, (size / 1024 + 1) * 1024));
        Refused(new PatchBase(chunk, size / 1024 * 1024 + 1024, 1024));
        Refused(new PatchBase(chunk, -1024, 1024));
        Refused(new PatchBase(chunk, 100, 1024));
        Refused(new PatchBase(chunk, 0, 0));
        Refused(new PatchBase(old.Table.Chunks.Count, 0, 1024));
        Refused(new PatchBase(-1, 0, 1024));
        Refused([.. Enumerable.Repeat(new PatchBase(chunk, 0, size), UpdatePackFormat.MaxBaseBytes / size + 1)]);

        PatchBase[] good = [new(chunk, 1024, size - 1024), new(chunk, 0, 1024)];
        Assert.Equal(good, UpdatePackFormat.ReadPatches(Write(good), old.Table, current.Table).Patches[0].Base);
    }

    [Fact]
    public void ChunkPatch_DecodesOnlyWithItsPrefix()
    {
        var prefix = TestTrees.Random(60_000, 1);
        var raw = prefix.AsSpan(10_000, 40_000).ToArray();
        raw[5]++;
        var record = new ChunkRecord(new(System.Security.Cryptography.SHA256.HashData(raw)), 0, 0, 0, raw.Length, ChunkCodec.PatchTransform);
        var frame = ChunkCodec.CompressPatch(raw, prefix, 19);
        Assert.InRange(frame.Length, 1, 100);

        var output = new byte[raw.Length];
        ChunkCodec.DecodePatchAndVerify(record, 0, frame, prefix, output);
        Assert.Equal(raw, output);

        prefix[20_000]++;
        Assert.Throws<ChunkIntegrityException>(() => ChunkCodec.DecodePatchAndVerify(record, 0, frame, prefix, output));
        Assert.Throws<InvalidReleaseException>(() => ChunkCodec.DecodePatchAndVerify(record, 0, frame.AsSpan(0, 5), prefix, output));
        Assert.Throws<InvalidReleaseException>(() => ChunkCodec.DecodePatchAndVerify(record, 0, frame, Array.Empty<byte>(), output));
    }
}
