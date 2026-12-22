using PatchSync.Common.Manifest;
using PatchSync.Common.Storage;
using PatchSync.SDK.Fetch;
using PatchSync.SDK.Release;
using PatchSync.SDK.Storage;
using PatchSync.Tests.Infrastructure;

namespace PatchSync.Tests.Fetch;

/// <summary>Release criterion 6 (fresh install): build, plan every chunk, fetch, reassemble byte for byte.</summary>
public sealed class FreshInstallEndToEndTests
{
    private sealed class DictionarySink : IChunkSink
    {
        public readonly Dictionary<int, byte[]> Chunks = new();

        public ValueTask OnChunkAsync(int chunkIndex, ReadOnlyMemory<byte> data, CancellationToken ct)
        {
            lock (Chunks) Chunks.Add(chunkIndex, data.ToArray());
            return ValueTask.CompletedTask;
        }
    }

    [Theory]
    [InlineData(CdnRangeMode.SingleRange, false)]
    [InlineData(CdnRangeMode.MultiRange, false)]
    [InlineData(CdnRangeMode.MultiRangeCoalescing, false)]
    [InlineData(CdnRangeMode.IgnoresRanges, false)]
    [InlineData(CdnRangeMode.MultiRange, true)] // real sockets (SocketsHttpHandler over LoopbackCdnHost)
    public async Task FreshInstall_ReproducesTree(CdnRangeMode mode, bool loopback)
    {
        using var fx = new ReleaseFixture(mode);
        var dup = TestTrees.Random(9_000, 11);
        fx.Tree.Add("root.bin", TestTrees.Random(5_000, 10));
        fx.Tree.Add("a/b/c/deep.bin", TestTrees.Random(12_345, 12));
        fx.Tree.Add("empty.bin", []);
        fx.Tree.Add("tiny.txt", "hi"u8.ToArray());
        fx.Tree.Add("dup1.bin", dup);
        fx.Tree.Add("a/dup2.bin", dup);
        fx.Tree.Add("repeat.bin", Enumerable.Repeat(TestTrees.Random(1024, 13), 100).SelectMany(x => x).ToArray());
        fx.Tree.Add("big/random.bin", TestTrees.Random(3_000_000, 14));
        await fx.BuildAsync();

        await using var host = loopback ? new LoopbackCdnHost(fx.Cdn) : null;
        using var socketStorage = host is null ? null : new HttpStorageProvider(host.BaseUrl, fx.Storage.SupportsMultiRange);
        IStorageProvider storage = socketStorage ?? (IStorageProvider)fx.Storage;

        var release = await ManifestLoader.LoadAsync(storage, ReleaseFixture.Prefix("1.0.0"), "1.0.0", UnsignedManifestVerifier.Instance, CancellationToken.None);
        var all = Enumerable.Range(0, release.Chunks.Chunks.Count).ToArray();
        var plan = BundleRangePlanner.Plan(release, all, new FetchPlannerOptions { MultiRange = storage.SupportsMultiRange });

        var sink = new DictionarySink();
        var result = await new ChunkFetcher(storage).FetchAsync(release, plan, sink, CancellationToken.None);
        var bundleRequests = fx.Cdn.Requests.Where(r => r.Path.StartsWith("versions/1.0.0/bundles/", StringComparison.Ordinal)).ToArray();

        if (mode == CdnRangeMode.IgnoresRanges)
        {
            // A host that answers 200 to range requests: nothing is delivered, every chunk is accounted for,
            // and the fetcher never falls back to downloading whole bundles.
            Assert.Empty(result.Delivered);
            Assert.Empty(sink.Chunks);
            Assert.Equal(all, result.Undelivered.Keys.Order());
            Assert.All(result.Undelivered.Values, e => Assert.IsType<RangeNotSatisfiedException>(e));
            Assert.NotEmpty(bundleRequests);
            Assert.All(bundleRequests, r => Assert.NotEmpty(r.Ranges));
            return;
        }

        Assert.Empty(result.Undelivered);
        Assert.Empty(result.Warnings);
        Assert.Equal(plan.ChunkCount, result.Delivered.Count);
        Assert.All(bundleRequests, r => Assert.NotEmpty(r.Ranges));

        var install = fx.Tree.Output("install");
        for (int f = 0; f < release.Manifest.Files.Count; f++)
        {
            var rel = release.Manifest.Files[f].Path;
            Assert.True(ManifestPath.IsValid(rel, out _));
            var target = Path.Combine(install, rel.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            await using var output = File.Create(target);
            foreach (var c in release.Chunks.GetFileChunks(f).ToArray())
                output.Write(sink.Chunks[c]);
        }

        var sourceFiles = Directory.GetFiles(fx.Tree.Source, "*", SearchOption.AllDirectories)
            .Select(p => Path.GetRelativePath(fx.Tree.Source, p)).Order(StringComparer.Ordinal).ToArray();
        var installedFiles = Directory.GetFiles(install, "*", SearchOption.AllDirectories)
            .Select(p => Path.GetRelativePath(install, p)).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(sourceFiles, installedFiles);
        foreach (var rel in sourceFiles)
            Assert.Equal(File.ReadAllBytes(Path.Combine(fx.Tree.Source, rel)), File.ReadAllBytes(Path.Combine(install, rel)));

        // A coalescing host may serve extra gap bytes between merged parts; the others serve exactly the plan.
        if (mode != CdnRangeMode.MultiRangeCoalescing)
            Assert.Equal(plan.WireBytes, fx.Cdn.BytesServedUnder("versions/1.0.0/bundles/"));
        if (mode == CdnRangeMode.MultiRange)
            Assert.Equal(plan.RequestCount, bundleRequests.Length);
    }
}
