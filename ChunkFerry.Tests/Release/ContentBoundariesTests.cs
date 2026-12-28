using ChunkFerry.Common.Manifest;
using ChunkFerry.Common.Release;
using ChunkFerry.SDK.Client;
using ChunkFerry.SDK.Release;
using ChunkFerry.Tests.Engine;
using ChunkFerry.Tests.Infrastructure;

namespace ChunkFerry.Tests.Release;

public sealed class ContentBoundariesTests : IDisposable
{
    private readonly ReleaseFixture _fx = new();
    public void Dispose() => _fx.Dispose();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private Task<ReleaseBuildResult> BuildAsync(string version, Func<string, long, IReadOnlyList<long>?> boundaries) =>
        new ReleaseBuilder(new Common.Chunking.FastCDCChunker()).BuildAsync(_fx.Tree.Source, _fx.VersionDirectory(version), version,
            new ReleaseBuildOptions { Chunking = ReleaseFixture.SmallChunks, CompressionLevel = 3, Boundaries = boundaries, Managed = ManagedSet.Exact },
            null, Ct);

    private static byte[] Pieces(IEnumerable<int> order, int header, int size) =>
        [.. TestTrees.Random(header, 7), .. order.SelectMany(i => TestTrees.Random(size, 1000 + i))];

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ShuffledPieces_CostNothing(bool savedRelease)
    {
        // Pieces of 700 bytes in chunks of 256 to 1024: each piece is a chunk of its own.
        _fx.Tree.Add("art.bin", Pieces(Enumerable.Range(0, 100), 40, 700));
        var fixedSize = (string path, long size) => path == "art.bin" ? ContentBoundaries.FixedSize(size, 700, 40) : null;
        await BuildAsync("1.0.0", fixedSize);
        using var client = new ChunkFerryClient(_fx.Storage, new PatchClientOptions { RequireSignature = false, Retry = EngineScenario.NoDelayRetry });
        var install = Path.Combine(_fx.Tree.Root, "install");
        var first = await client.GetReleaseAsync("1.0.0", ct: Ct);
        Assert.Equal(ContentBoundaries.FormatId, first.Manifest.Files.Single(f => f.Path == "art.bin").Format);
        await client.PatchAsync(install, first, null, Ct);
        File.Delete(Path.Combine(install, ".chunkferry", "chunkcache.bin"));
        if (!savedRelease) File.Delete(Path.Combine(install, ".chunkferry", "release.bin"));

        var shuffled = Pieces(Enumerable.Range(0, 100).Select(i => i * 37 % 100), 40, 700);
        _fx.Tree.Add("art.bin", shuffled);
        await BuildAsync("2.0.0", fixedSize);
        var result = await client.PatchAsync(install, await client.GetReleaseAsync("2.0.0", ct: Ct), null, Ct);

        Assert.Equal(shuffled, File.ReadAllBytes(Path.Combine(install, "art.bin")));
        Assert.Equal(0, result.BytesDownloaded);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChangingBoundariesWithoutChangingBytes_ReusesAllPiecesOnNextUpdate(bool previouslyCut)
    {
        const string path = "art.bin";
        var order = Enumerable.Range(0, 100);
        _fx.Tree.Add(path, Pieces(order, 0, 700));
        await BuildAsync("1.0.0", (_, size) => previouslyCut ? ContentBoundaries.FixedSize(size, 500) : null);
        await BuildAsync("1.0.1", (_, size) => ContentBoundaries.FixedSize(size, 700));
        var shuffled = Pieces(order.Reverse(), 0, 700);
        _fx.Tree.Add(path, shuffled);
        await BuildAsync("1.0.2", (_, size) => ContentBoundaries.FixedSize(size, 700));

        using var client = new ChunkFerryClient(_fx.Storage, new PatchClientOptions { RequireSignature = false, Retry = EngineScenario.NoDelayRetry });
        var install = Path.Combine(_fx.Tree.Root, "install");
        await client.PatchAsync(install, await client.GetReleaseAsync("1.0.0", ct: Ct), ct: Ct);
        // Ensure the next run saves the cache entry, outside the two-second timestamp window.
        File.SetLastWriteTimeUtc(Path.Combine(install, path), DateTime.UtcNow.AddDays(-1));
        var unchanged = await client.PatchAsync(install, await client.GetReleaseAsync("1.0.1", ct: Ct), ct: Ct);
        Assert.Equal(0, unchanged.FilesCommitted);

        var result = await client.PatchAsync(install, await client.GetReleaseAsync("1.0.2", ct: Ct), ct: Ct);
        Assert.Equal(0, result.BytesDownloaded);
        Assert.Equal(shuffled.Length, result.BytesFromLocal);
        Assert.Equal(shuffled, File.ReadAllBytes(Path.Combine(install, path)));
    }

    [Theory]
    [InlineData(new long[] { 0, 5, 5 })]
    [InlineData(new long[] { 9, 3 })]
    [InlineData(new long[] { 0, 100 })]
    [InlineData(new long[] { -1, 3 })]
    public async Task BoundariesThatDoNotFit_FailTheBuild(long[] starts)
    {
        _fx.Tree.Add("art.bin", TestTrees.Random(100, 1));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => BuildAsync("1.0.0", (_, _) => starts));
        Assert.Contains("art.bin", error.Message);
    }

    [Fact]
    public void ReadFile_SkipsCommentsAndNamesTheBadLine()
    {
        var path = Path.Combine(_fx.Tree.Root, "a.boundaries");
        File.WriteAllText(path, "# sprites\n0\n\n 4096 \r\n8192\n");
        Assert.Equal([0L, 4096, 8192], ContentBoundaries.ReadFile(path));
        File.WriteAllText(path, "0\n12x\n");
        Assert.Contains("line 2", Assert.Throws<InvalidDataException>(() => ContentBoundaries.ReadFile(path)).Message);
        File.WriteAllText(path, "8\n8\n");
        Assert.Contains("line 2", Assert.Throws<InvalidDataException>(() => ContentBoundaries.ReadFile(path)).Message);
    }

    [Fact]
    public void FixedSize_CoversTheFile()
    {
        Assert.Equal([10L, 30, 50], ContentBoundaries.FixedSize(55, 20, 10));
        Assert.Empty(ContentBoundaries.FixedSize(5, 20, 10));
        Assert.Throws<ArgumentOutOfRangeException>(() => ContentBoundaries.FixedSize(5, 0));
    }
}
