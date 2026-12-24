using System.Text;
using ChunkFerry.Common.Hashing;
using ChunkFerry.Common.Release;

namespace ChunkFerry.Tests.Release;

/// <summary>The compressed metadata files: <c>manifest.json.zst</c> and <c>chunks.bin.zst</c>.</summary>
public sealed class ReleaseMetadataTests
{
    private static readonly string Sha = new('a', 64);

    private static ReleaseManifest Manifest() => new()
    {
        SchemaVersion = 1,
        Version = "1.0.0",
        BuildDate = DateTime.UnixEpoch,
        Chunking = new ChunkingParameters("fastcdc-v1", 16384, 65536, 262144, 2),
        ChunkTable = new ChunkTableRef(ReleaseLayout.ChunkTableFileName, 100, Sha, 1, 200),
        Bundles = [new BundleRef(ReleaseLayout.BundlePath(0), 1000)],
        Files = [new ReleaseFile { Path = "a.bin", Size = 10, Sha256 = Sha }],
        Managed = ManagedSet.Exact,
    };

    private static (ChunkRecord[] Chunks, int[][] Files) Table()
    {
        var chunks = Enumerable.Range(0, 500)
            .Select(i => new ChunkRecord(new Hash256(Enumerable.Repeat((byte)i, 32).ToArray()), 0, i * 10L, 10, 20, 0)).ToArray();
        return (chunks, [Enumerable.Range(0, 500).ToArray()]);
    }

    [Fact]
    public void Manifest_RoundTrips_AsOneCompressedFrameOfCompactJson()
    {
        var bytes = ReleaseMetadata.EncodeManifest(Manifest());

        Assert.Equal("28b52ffd", Convert.ToHexStringLower(bytes.AsSpan(0, 4))); // zstd magic
        var json = Encoding.UTF8.GetString(ReleaseMetadata.Decompress(bytes, 1 << 20, "manifest.json.zst"));
        Assert.StartsWith("{\"schemaVersion\":1,", json);
        Assert.DoesNotContain('\n', json);
        Assert.Equal("a.bin", ReleaseMetadata.DecodeManifest(bytes).Files[0].Path);
    }

    [Fact]
    public void ChunkTable_RoundTrips_AndIsPinnedBySizeHashAndRawSize()
    {
        var (chunks, files) = Table();
        var (bytes, pin) = ReleaseMetadata.EncodeChunkTable(chunks, files);

        Assert.Equal("chunks.bin.zst", pin.Path);
        Assert.Equal(bytes.Length, pin.Size);
        Assert.Equal(500, pin.ChunkCount);
        Assert.True(pin.Size < pin.RawSize);
        var table = ReleaseMetadata.DecodeChunkTable(bytes, pin, expectedFileCount: 1);
        Assert.Equal(chunks, table.Chunks);
        Assert.Equal(files[0], table.GetFileChunks(0).ToArray());
    }

    [Fact]
    public void ChunkTable_RawSizeMismatch_IsRejected()
    {
        var (chunks, files) = Table();
        var (bytes, pin) = ReleaseMetadata.EncodeChunkTable(chunks, files);

        foreach (var raw in new[] { pin.RawSize - 1, pin.RawSize + 1 })
            Assert.Throws<InvalidReleaseException>(() =>
                ReleaseMetadata.DecodeChunkTable(bytes, pin with { RawSize = raw }, expectedFileCount: 1));
    }

    [Fact]
    public void Decompress_StopsAtTheLimit_WithoutAllocatingTheClaim()
    {
        // 256 MiB of zeros is a few kB of zstd: the output must be cut off at the limit, not materialised.
        var bomb = ReleaseMetadata.Compress(new byte[256 * 1024 * 1024]);
        Assert.True(bomb.Length < 100_000);

        var before = GC.GetAllocatedBytesForCurrentThread();
        var ex = Assert.Throws<InvalidReleaseException>(() => ReleaseMetadata.Decompress(bomb, 1 << 20, "x.zst"));
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Contains("x.zst", ex.Message);
        Assert.True(allocated < 8 << 20, $"allocated {allocated} bytes");
    }

    [Fact]
    public void Decompress_TruncatedTrailingOrPlainInput_IsRejected()
    {
        var good = ReleaseMetadata.Compress(Encoding.UTF8.GetBytes(new string('x', 5000)));
        byte[][] bad = [[], good[..^1], good[..5], [.. good, 0], [.. good, .. good], "{\"schemaVersion\":1}"u8.ToArray()];
        foreach (var bytes in bad)
            Assert.Throws<InvalidReleaseException>(() => ReleaseMetadata.Decompress(bytes, 1 << 20, "x.zst"));
        Assert.Equal(5000, ReleaseMetadata.Decompress(good, 5000, "x.zst").Length); // exactly at the limit is fine
    }

    [Fact]
    public void DecodeManifest_BadJson_NamesTheFile()
    {
        var ex = Assert.Throws<InvalidReleaseException>(() =>
            ReleaseMetadata.DecodeManifest(ReleaseMetadata.Compress("{ nope"u8)));
        Assert.StartsWith("manifest.json.zst is not valid", ex.Message);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(ReleaseValidator.MaxChunkTableSize + 1)]
    public void Validate_ChunkTableRawSizeOutOfBounds_IsRejected(long raw)
    {
        var m = Manifest();
        Assert.Throws<InvalidReleaseException>(() =>
            ReleaseValidator.Validate(m with { ChunkTable = m.ChunkTable with { RawSize = raw } }));
    }
}
