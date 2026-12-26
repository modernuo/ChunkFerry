using ChunkFerry.Common.Release;
using ChunkFerry.Common.Storage;
using ChunkFerry.SDK.Release;
using ChunkFerry.Tests.Infrastructure;

namespace ChunkFerry.Tests.Release;

public sealed class ManifestFuzzTests : IDisposable
{
    private readonly ReleaseFixture _fx = new();

    public void Dispose() => _fx.Dispose();

    private sealed class MemoryStorage : IStorageProvider
    {
        public Dictionary<string, byte[]> Files { get; } = new(StringComparer.Ordinal);

        public Task<Stream> GetAsync(string path, CancellationToken cancellationToken = default) =>
            Files.TryGetValue(path, out var bytes)
                ? Task.FromResult<Stream>(new MemoryStream(bytes, writable: false))
                : throw new FileNotFoundException(path);

        public Task<Stream> GetRangeAsync(string path, long offset, long length, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<RangePart> GetRangesAsync(string path, IReadOnlyList<ByteRange> ranges,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public bool SupportsMultiRange => false;
        public Uri BaseUrl { get; } = new("memory://cdn/");
    }

    private async Task<(byte[] Manifest, byte[] Table)> Sample()
    {
        _fx.Tree.Add("a.bin", TestTrees.Random(5000, 1));
        _fx.Tree.Add("dir/b.bin", TestTrees.Random(3000, 2));
        _fx.Tree.Add("dir/c.dat", TestTrees.Random(700, 3));
        await _fx.BuildAsync("1.0.0", managed: new ManagedSet
        {
            Mode = ManagedMode.Rules,
            Rules = [new ManagedRule(ManagedRuleKind.Include, "**"), new ManagedRule(ManagedRuleKind.Exclude, "*.log")],
        });
        var dir = _fx.VersionDirectory("1.0.0");
        return (File.ReadAllBytes(Path.Combine(dir, ReleaseLayout.ManifestFileName)),
            File.ReadAllBytes(Path.Combine(dir, ReleaseLayout.ChunkTableFileName)));
    }

    [Fact]
    public async Task Fuzz_ManifestLoad_OnlyThrowsInvalidRelease()
    {
        var (manifest, table) = await Sample();
        var json = System.Text.Encoding.UTF8.GetBytes(ManifestFile.ToJson(manifest));
        var storage = new MemoryStorage();
        storage.Files["versions/1.0.0/" + ReleaseLayout.ChunkTableFileName] = table;
        var rng = new Random(5101);
        var loaded = 0;
        var semantic = 0;

        for (var i = 0; i < 2500; i++)
        {
            // Mutating the compressed bytes would only test the zstd checks, so the JSON inside is mutated.
            var mutated = ReleaseMetadata.Compress(Mutator.Json(json, rng));
            storage.Files["versions/1.0.0/" + ReleaseLayout.ManifestFileName] = mutated;
            var ex = await Mutator.CatchAsync(() => ManifestLoader.LoadAsync(
                storage, "versions/1.0.0/", "1.0.0", UnsignedManifestVerifier.Instance, CancellationToken.None));
            // Unsigned here, so a mutation may raise schemaVersion: that is a newer release, not a damaged one.
            Mutator.AssertOnly(ex, i, typeof(InvalidReleaseException), typeof(ClientTooOldException));
            if (ex is null) loaded++;
            else if (!ex.Message.StartsWith("manifest.json.zst is not valid", StringComparison.Ordinal)) semantic++;
        }

        // Most mutations must parse and reach validation, not just break the JSON.
        Assert.True(semantic > 300, $"only {semantic} mutations reached validation");

        // Some mutations keep the manifest valid (for example a changed hash or file size that still sums).
        Assert.InRange(loaded, 1, 2400);
    }

    [Fact]
    public async Task Fuzz_ChunkTableRead_OnlyThrowsInvalidRelease_AllocationBounded()
    {
        var (manifestBytes, tableFile) = await Sample();
        var manifest = ReleaseMetadata.DecodeManifest(manifestBytes);
        var table = ReleaseMetadata.Decompress(tableFile, manifest.ChunkTable.RawSize, "chunks");
        var chunks = manifest.ChunkTable.ChunkCount;
        var files = manifest.Files.Count;
        var rng = new Random(5102);
        var parsed = 0;

        for (var i = 0; i < 4000; i++)
        {
            var mutated = Mutator.Bytes(table, rng, hotBytes: 24 + ChunkTableFormat.RecordSize * 2);
            // Usually the manifest's counts; sometimes whatever the mutated header claims, to get past the count check.
            var (expectChunks, expectFiles) = rng.Next(3) == 0 && mutated.Length >= 16
                ? ((int)Math.Min(BitConverter.ToUInt32(mutated, 8), int.MaxValue), (int)Math.Min(BitConverter.ToUInt32(mutated, 12), int.MaxValue))
                : (chunks, files);

            ChunkTable? read = null;
            var before = GC.GetAllocatedBytesForCurrentThread();
            var ex = Mutator.Catch(() => read = ChunkTableFormat.Read(mutated, expectChunks, expectFiles));
            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Mutator.AssertOnly(ex, i, typeof(InvalidReleaseException));
            Assert.True(allocated < (64 << 10) + 4L * mutated.Length, $"iteration {i}: {allocated} bytes for {mutated.Length} input bytes");
            if (read is null) continue;

            parsed++;
            var validate = Mutator.Catch(() => ReleaseValidator.Validate(manifest, read));
            Mutator.AssertOnly(validate, i, typeof(InvalidReleaseException));
        }

        Assert.InRange(parsed, 1, 3999);
    }

    [Fact]
    public async Task Fuzz_CompressedMetadata_OnlyThrowsInvalidRelease()
    {
        var (manifest, table) = await Sample();
        var pin = ReleaseMetadata.DecodeManifest(manifest).ChunkTable;
        var rng = new Random(5103);
        var rejected = 0;
        for (var i = 0; i < 4000; i++)
        {
            var ex = i % 2 == 0
                ? Mutator.Catch(() => ReleaseMetadata.DecodeManifest(Mutator.Bytes(manifest, rng, hotBytes: 16)))
                : Mutator.Catch(() => ReleaseMetadata.DecodeChunkTable(Mutator.Bytes(table, rng, hotBytes: 16), pin, 3));
            Mutator.AssertOnly(ex, i, typeof(InvalidReleaseException));
            if (ex is not null) rejected++;
        }
        Assert.True(rejected > 3000, $"only {rejected} mutations were rejected");
    }

    [Fact]
    public void ChunkTable_HugeClaimedCounts_RejectedWithoutAllocating()
    {
        var header = new byte[24];
        "CFCT"u8.CopyTo(header);
        header[4] = 1;
        BitConverter.TryWriteBytes(header.AsSpan(8), int.MaxValue);
        BitConverter.TryWriteBytes(header.AsSpan(12), int.MaxValue);
        BitConverter.TryWriteBytes(header.AsSpan(16), uint.MaxValue);

        var before = GC.GetAllocatedBytesForCurrentThread();
        Assert.Throws<InvalidReleaseException>(() => ChunkTableFormat.Read(header, int.MaxValue, int.MaxValue));
        Assert.True(GC.GetAllocatedBytesForCurrentThread() - before < 64 * 1024);
    }
}
