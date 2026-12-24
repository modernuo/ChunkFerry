using System.Security.Cryptography;
using ChunkFerry.Common.Chunking;
using ChunkFerry.Common.Hashing;
using ChunkFerry.Common.Manifest;
using ChunkFerry.Common.Release;
using ChunkFerry.SDK.Engine;
using ChunkFerry.SDK.Fetch;
using ChunkFerry.SDK.Formats;
using ChunkFerry.SDK.Net;
using ChunkFerry.SDK.Release;
using ChunkFerry.Tests.Formats;
using ChunkFerry.Tests.Infrastructure;

namespace ChunkFerry.Tests.Engine;

/// <summary>A format-aware client reuses unchanged units of its local format files and fetches only changed ones.</summary>
public sealed class FormatDeltaEndToEndTests : IDisposable
{
    private const string V1 = "1.0.0";
    private const string V2 = "2.0.0";
    private static readonly CancellationToken None = CancellationToken.None;
    private static readonly FormatRegistry Formats = FormatRegistry.Empty.Add(new TestUnitsFormat());
    private static readonly byte[] A = TestTrees.Random(3072, 1);
    private static readonly byte[] B = TestTrees.Random(3072, 2);
    private static readonly byte[] B2 = TestTrees.Random(3072, 3);
    private static readonly byte[] C = TestTrees.Random(3072, 4);
    private static readonly byte[] D = TestTrees.Random(3072, 5);
    private static readonly byte[] E = TestTrees.Random(3072, 6);

    private ReleaseFixture _fx = new();
    // Ahead of the file mtimes, so the cache's racy-entry rule keeps the entries.
    private readonly ManualTimeProvider _time = new(DateTimeOffset.UtcNow.AddHours(1));

    public void Dispose() => _fx.Dispose();

    private string Install => Path.Combine(_fx.Tree.Root, "install");
    private string Full(string rel) => Path.Combine(Install, rel.Replace('/', Path.DirectorySeparatorChar));

    private PatchEngine Engine(FormatRegistry? formats = null) => new(_fx.Storage, new PatchEngineOptions
    {
        MaxConcurrency = 2,
        Fetch = new ChunkFetcherOptions { Retry = new RetryPolicy { Delay = (_, _) => Task.CompletedTask } },
        FreeSpaceProbe = _ => long.MaxValue,
        Formats = formats ?? Formats,
        Time = _time,
    });

    private Task<LoadedRelease> LoadAsync(string version) =>
        ManifestLoader.LoadAsync(_fx.Storage, ReleaseFixture.Prefix(version), version, UnsignedManifestVerifier.Instance, None);

    /// <summary>Builds <paramref name="files"/> as <paramref name="version"/> with the plugin and loads it.</summary>
    private async Task<LoadedRelease> ReleaseAsync(string version, Dictionary<string, byte[]> files, params string[] tombstones)
    {
        foreach (var (path, content) in files) _fx.Tree.Add(path, content);
        await _fx.BuildAsync(version, formats: Formats,
            strategyOverrides: [.. tombstones.Select(t => (t, UpdateStrategy.Delete))]);
        return await LoadAsync(version);
    }

    private static HashSet<Hash256> Hashes(byte[] file)
    {
        using var ms = new MemoryStream(file, writable: false);
        return new TestUnitsFormat().GetChunks(ms, ReleaseFixture.SmallChunks).Select(c => new Hash256(c.Hash)).ToHashSet();
    }

    private static Hash256 UnitHash(byte[] unit) => new(SHA256.HashData(unit));

    private static int ChunkIndex(LoadedRelease release, Hash256 hash)
    {
        var chunks = release.Chunks.Chunks;
        for (var i = 0; i < chunks.Count; i++)
            if (chunks[i].Hash == hash) return i;
        throw new ArgumentException("chunk not in release");
    }

    private void AssertInstalled(LoadedRelease release, Dictionary<string, byte[]> files)
    {
        foreach (var (path, content) in files)
        {
            var installed = File.ReadAllBytes(Full(path));
            Assert.Equal(content, installed);
            var listed = release.Manifest.Files.Single(f => f.Path == path);
            Assert.Equal(listed.Sha256, Convert.ToHexStringLower(SHA256.HashData(installed)), ignoreCase: true);
        }
    }

    [Theory]
    [InlineData(CdnRangeMode.SingleRange)]
    [InlineData(CdnRangeMode.MultiRange)]
    public async Task EndToEnd_ChangedUnit_OnlyItFetched_RestCopiedVerbatim(CdnRangeMode mode)
    {
        _fx.Dispose();
        _fx = new ReleaseFixture(mode);
        var v1 = TestUnitsFormat.Create([A, B, C]);
        var v2 = TestUnitsFormat.Create([A, B2, C, D]);
        var r1 = await ReleaseAsync(V1, new() { ["pack.tu"] = v1 });
        await Engine().PatchAsync(Install, r1, null, None);
        var r2 = await ReleaseAsync(V2, new() { ["pack.tu"] = v2 });
        Assert.Equal(TestUnitsFormat.Id, r2.Manifest.Files.Single().Format);

        var result = await Engine().PatchAsync(Install, r2, null, None);

        var expected = Hashes(v2);
        expected.ExceptWith(Hashes(v1));
        Assert.Equal(expected.Count, result.Summary.ChunksToFetch);
        Assert.True(result.BytesFromLocal >= A.Length + C.Length, $"from local {result.BytesFromLocal}");
        var fetched = result.FetchedChunks.ToHashSet();
        Assert.Contains(ChunkIndex(r2, UnitHash(B2)), fetched);
        Assert.Contains(ChunkIndex(r2, UnitHash(D)), fetched);
        Assert.DoesNotContain(ChunkIndex(r2, UnitHash(A)), fetched);
        Assert.DoesNotContain(ChunkIndex(r2, UnitHash(C)), fetched);
        AssertInstalled(r2, new() { ["pack.tu"] = v2 });
        Assert.DoesNotContain(result.Warnings, w => w.Code is PatchWarningCodes.FormatNotRegistered or PatchWarningCodes.FormatPluginFailed);
    }

    [Fact]
    public async Task EndToEnd_UnitMovedToAnotherFile_ReusedFromLocal()
    {
        var r1 = await ReleaseAsync(V1, new() { ["a.tu"] = TestUnitsFormat.Create([A, B]), ["b.tu"] = TestUnitsFormat.Create([C]) });
        await Engine().PatchAsync(Install, r1, null, None);
        var v2 = new Dictionary<string, byte[]> { ["a.tu"] = TestUnitsFormat.Create([A]), ["b.tu"] = TestUnitsFormat.Create([C, B]) };
        var r2 = await ReleaseAsync(V2, v2);

        var result = await Engine().PatchAsync(Install, r2, null, None);

        Assert.DoesNotContain(ChunkIndex(r2, UnitHash(B)), result.FetchedChunks);
        AssertInstalled(r2, v2);
    }

    [Fact]
    public async Task EndToEnd_UnitFromTombstonedFile_ReusedFromLocal()
    {
        // A tombstone has Format = null in the manifest; its format is detected from its head, so its units are reused.
        var r1 = await ReleaseAsync(V1, new() { ["x.tu"] = TestUnitsFormat.Create([A, B]) });
        await Engine().PatchAsync(Install, r1, null, None);
        var v2 = new Dictionary<string, byte[]> { ["y.tu"] = TestUnitsFormat.Create([B, E]) };
        var r2 = await ReleaseAsync(V2, v2, "x.tu");
        Assert.Null(r2.Manifest.Files.Single(f => f.Path == "x.tu").Format);

        var result = await Engine().PatchAsync(Install, r2, null, None);

        Assert.DoesNotContain(ChunkIndex(r2, UnitHash(B)), result.FetchedChunks);
        Assert.Contains(ChunkIndex(r2, UnitHash(E)), result.FetchedChunks);
        AssertInstalled(r2, v2);
        Assert.False(File.Exists(Full("x.tu")));
    }

    [Fact]
    public async Task EndToEnd_ClientWithoutPlugin_WarnsAndStillExact()
    {
        var r1 = await ReleaseAsync(V1, new() { ["a.tu"] = TestUnitsFormat.Create([A, B]), ["b.tu"] = TestUnitsFormat.Create([C]) });
        await Engine(FormatRegistry.Empty).PatchAsync(Install, r1, null, None);
        var v2 = new Dictionary<string, byte[]> { ["a.tu"] = TestUnitsFormat.Create([A, B2]), ["b.tu"] = TestUnitsFormat.Create([C, D]) };
        var r2 = await ReleaseAsync(V2, v2);

        var result = await Engine(FormatRegistry.Empty).PatchAsync(Install, r2, null, None);

        var warning = Assert.Single(result.Warnings, w => w.Code == PatchWarningCodes.FormatNotRegistered);
        Assert.Equal("", warning.Path);
        Assert.Contains(TestUnitsFormat.Id, warning.Message);
        AssertInstalled(r2, v2);
    }

    [Fact]
    public async Task EndToEnd_CorruptLocalFormatFile_FallsBackOpaque_Exact()
    {
        var v1 = TestUnitsFormat.Create([A, B, C]);
        var r1 = await ReleaseAsync(V1, new() { ["pack.tu"] = v1 });
        await Engine().PatchAsync(Install, r1, null, None);
        // Truncated mid-B: the header promises units that do not fit, so the local file is opaque.
        File.WriteAllBytes(Full("pack.tu"), v1[..(v1.Length - C.Length - 1000)]);
        var v2 = new Dictionary<string, byte[]> { ["pack.tu"] = TestUnitsFormat.Create([A, B2, C]) };
        var r2 = await ReleaseAsync(V2, v2);

        var result = await Engine().PatchAsync(Install, r2, null, None);

        Assert.True(result.Success);
        AssertInstalled(r2, v2);
        Assert.DoesNotContain(result.Warnings, w => w.Code == PatchWarningCodes.FormatPluginFailed);
    }

    [Fact]
    public async Task Patch_CacheAfterCommit_MatchesLocalTiling()
    {
        var r1 = await ReleaseAsync(V1, new() { ["pack.tu"] = TestUnitsFormat.Create([A, B, C]), ["plain.bin"] = TestTrees.Random(5000, 9) });
        await Engine().PatchAsync(Install, r1, null, None);
        var r2 = await ReleaseAsync(V2, new() { ["pack.tu"] = TestUnitsFormat.Create([A, B2, C, D]), ["plain.bin"] = TestTrees.Random(5000, 9) });
        await Engine().PatchAsync(Install, r2, null, None);
        var requests = _fx.Cdn.Requests.Count;

        var indexing = new List<PatchEngineProgress>();
        var progress = new SyncProgress<PatchEngineProgress>(p =>
        {
            if (p.Phase == PatchEnginePhase.Indexing) lock (indexing) indexing.Add(p);
        });
        await Engine().PatchAsync(Install, r2, progress, None);

        Assert.Equal(requests, _fx.Cdn.Requests.Count);
        Assert.NotEmpty(indexing);
        Assert.Equal(2, indexing.Max(p => p.FilesComplete));
        Assert.All(indexing, p => Assert.Equal(0, p.BytesHashed));
    }
}
