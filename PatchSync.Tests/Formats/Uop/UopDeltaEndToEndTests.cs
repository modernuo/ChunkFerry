using System.Security.Cryptography;
using PatchSync.Common.Chunking;
using PatchSync.Common.Hashing;
using PatchSync.Common.Manifest;
using PatchSync.Common.Release;
using PatchSync.Formats.Uop;
using PatchSync.SDK.Engine;
using PatchSync.SDK.Fetch;
using PatchSync.SDK.Formats;
using PatchSync.SDK.Net;
using PatchSync.SDK.Release;
using PatchSync.Tests.Infrastructure;

namespace PatchSync.Tests.Formats.Uop;

/// <summary>P6 T3: a client with the UOP plugin reuses unchanged entries of its local .uop files.</summary>
public sealed class UopDeltaEndToEndTests : IDisposable
{
    private const string V1 = "1.0.0";
    private const string V2 = "2.0.0";
    private const string Path1 = "gumpartLegacyMUL.uop";
    private static readonly CancellationToken None = CancellationToken.None;
    private static readonly FormatRegistry Formats = FormatRegistry.Empty.Add(new UopFormat());

    private ReleaseFixture _fx = new();

    public void Dispose() => _fx.Dispose();

    private string Install => Path.Combine(_fx.Tree.Root, "install");
    private string Full(string rel) => Path.Combine(Install, rel.Replace('/', Path.DirectorySeparatorChar));

    private PatchEngine Engine() => new(_fx.Storage, new PatchEngineOptions
    {
        MaxConcurrency = 2,
        Fetch = new ChunkFetcherOptions { Retry = new RetryPolicy { Delay = (_, _) => Task.CompletedTask } },
        FreeSpaceProbe = _ => long.MaxValue,
        Formats = Formats,
    });

    private async Task<LoadedRelease> ReleaseAsync(string version, Dictionary<string, byte[]> files, ReleaseManifest? previous = null)
    {
        foreach (var (path, content) in files) _fx.Tree.Add(path, content);
        await _fx.BuildAsync(version, formats: Formats, previous: previous);
        return await ManifestLoader.LoadAsync(_fx.Storage, ReleaseFixture.Prefix(version), version, UnsignedManifestVerifier.Instance, None);
    }

    private static HashSet<Hash256> Hashes(byte[] file)
    {
        using var ms = new MemoryStream(file, writable: false);
        return new UopFormat().GetChunks(ms, ReleaseFixture.SmallChunks).Select(c => new Hash256(c.Hash)).ToHashSet();
    }

    private static int ChunkIndex(LoadedRelease release, byte[] unit)
    {
        var hash = new Hash256(SHA256.HashData(unit));
        var chunks = release.Chunks.Chunks;
        for (var i = 0; i < chunks.Count; i++)
            if (chunks[i].Hash == hash) return i;
        throw new ArgumentException("unit is not a chunk of the release");
    }

    private void AssertInstalled(LoadedRelease release, string path, byte[] content)
    {
        var installed = File.ReadAllBytes(Full(path));
        Assert.Equal(content, installed);
        var listed = release.Manifest.Files.Single(f => f.Path == path);
        Assert.Equal(listed.Sha256, Convert.ToHexStringLower(SHA256.HashData(installed)), ignoreCase: true);
    }

    [Theory]
    [InlineData(CdnRangeMode.SingleRange)]
    [InlineData(CdnRangeMode.MultiRange)]
    public async Task EntryChanged_OnlyEntryFetched_ByteIdentical(CdnRangeMode mode)
    {
        _fx.Dispose();
        _fx = new ReleaseFixture(mode);
        var entries = SyntheticUop.RandomEntries(12, 700, seed: 21, headerLength: 4);
        var v1 = SyntheticUop.Build(entries, blockCapacity: 5);
        var changed = entries.ToList();
        changed[6] = changed[6] with { Stored = TestTrees.Random(700, 99) };
        var v2 = SyntheticUop.Build(changed, blockCapacity: 5);
        var r1 = await ReleaseAsync(V1, new() { [Path1] = v1 });
        await Engine().PatchAsync(Install, r1, null, None);
        var r2 = await ReleaseAsync(V2, new() { [Path1] = v2 });
        Assert.Equal(UopFormat.Id, r2.Manifest.Files.Single().Format);

        var result = await Engine().PatchAsync(Install, r2, null, None);

        var expected = Hashes(v2);
        expected.ExceptWith(Hashes(v1));
        Assert.Equal(expected.Count, result.Summary.ChunksToFetch);
        var fetched = result.FetchedChunks.ToHashSet();
        Assert.Contains(ChunkIndex(r2, SyntheticUop.UnitBytes(v2, 6, 5)), fetched);
        for (var i = 0; i < entries.Count; i++)
            if (i != 6)
                Assert.DoesNotContain(ChunkIndex(r2, SyntheticUop.UnitBytes(v2, i, 5)), fetched);
        // The changed entry plus the table chunk holding its slot; never the whole file.
        Assert.True(result.BytesFromLocal >= 11 * 704, $"from local {result.BytesFromLocal}");
        AssertInstalled(r2, Path1, v2);
        Assert.DoesNotContain(result.Warnings, w => w.Code is PatchWarningCodes.FormatNotRegistered or PatchWarningCodes.FormatPluginFailed);
    }

    [Fact]
    public async Task EntryAppendedAndTableRewritten_ByteIdentical()
    {
        var entries = SyntheticUop.RandomEntries(8, 900, seed: 31);
        var v1 = SyntheticUop.Build(entries, blockCapacity: 4);
        // A ninth entry needs a third block: block 2's next pointer and the header's file count are rewritten.
        var appended = entries.Concat(SyntheticUop.RandomEntries(1, 900, seed: 32)).ToList();
        var v2 = SyntheticUop.Build(appended, blockCapacity: 4);
        var r1 = await ReleaseAsync(V1, new() { [Path1] = v1 });
        await Engine().PatchAsync(Install, r1, null, None);
        var r2 = await ReleaseAsync(V2, new() { [Path1] = v2 });

        var result = await Engine().PatchAsync(Install, r2, null, None);

        var fetched = result.FetchedChunks.ToHashSet();
        Assert.Contains(ChunkIndex(r2, SyntheticUop.UnitBytes(v2, 8, 4)), fetched);
        for (var i = 0; i < entries.Count; i++)
            Assert.DoesNotContain(ChunkIndex(r2, SyntheticUop.UnitBytes(v2, i, 4)), fetched);
        AssertInstalled(r2, Path1, v2);
    }

    [Fact]
    public async Task InstallRoot_ContainsOnlyManifestPaths()
    {
        var gump = SyntheticUop.Build(SyntheticUop.RandomEntries(6, 500, seed: 41));
        var art = SyntheticUop.Build(SyntheticUop.RandomEntries(4, 800, seed: 42));
        var r1 = await ReleaseAsync(V1, new() { [Path1] = gump, ["artLegacyMUL.uop"] = art, ["Data/readme.txt"] = TestTrees.Random(300, 43) });
        await Engine().PatchAsync(Install, r1, null, None);
        File.Delete(Path.Combine(_fx.Tree.Source, "artLegacyMUL.uop"));
        var gump2 = SyntheticUop.Build(SyntheticUop.RandomEntries(7, 500, seed: 41));
        var r2 = await ReleaseAsync(V2, new() { [Path1] = gump2 }, previous: r1.Manifest);

        await Engine().PatchAsync(Install, r2, null, None);

        var expected = r2.Manifest.Files.Where(f => f.Strategy != UpdateStrategy.Delete).Select(f => f.Path).Order(StringComparer.Ordinal);
        var actual = Directory.EnumerateFiles(Install, "*", SearchOption.AllDirectories)
            .Select(p => Path.GetRelativePath(Install, p).Replace(Path.DirectorySeparatorChar, '/'))
            .Where(p => !p.StartsWith(".patchsync/", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal);
        Assert.Equal(expected, actual);
        AssertInstalled(r2, Path1, gump2);
    }

    [Fact]
    public void RealClient_AllUopFilesTile()
    {
        Assert.SkipWhen(TestData.UoClientPath is null, "PATCHSYNC_UO_CLIENT not set");
        var files = Directory.GetFiles(TestData.UoClientPath!, "*.uop", SearchOption.AllDirectories);
        Assert.NotEmpty(files);
        var plugin = new UopFormat();
        var options = ChunkingOptions.LargeFiles;
        var worst = (Ratio: 0.0, What: "");
        foreach (var path in files)
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.RandomAccess);
            var head = new byte[64];
            var n = fs.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
            Assert.True(plugin.Detect(Path.GetFileName(path), head.AsSpan(0, n)), $"{path}: not detected");
            fs.Position = 0;
            Assert.True(UopLayoutReader.TryRead(fs, out var layout, out var reason), $"{path}: {reason}");
            Assert.NotEmpty(layout!.Entries);
            // Not the opaque fallback: the first entry starts a chunk.
            var firstEntry = layout.Entries.Min(e => e.Offset);
            var entryCut = false;
            fs.Position = 0;
            long end = 0;
            foreach (var c in plugin.GetChunks(fs, options))
            {
                Assert.Equal(end, c.Offset);
                Assert.InRange(c.Length, 1, 4 << 20);
                entryCut |= c.Offset == firstEntry;
                end = c.End;
            }
            Assert.Equal(fs.Length, end);
            Assert.True(entryCut, $"{path}: no chunk starts at the first entry ({firstEntry})");

            // The short-piece cap (UnitTiler.Plan) must not make a real container fragmented. Units as UopFormat builds
            // them: entry ranges, distinct, sorted.
            var units = layout.Entries
                .Select(e => new FormatUnit(e.Offset, (long)e.HeaderLength + e.CompressedSize, e.Compression == 0))
                .DistinctBy(u => (u.Offset, u.Length)).OrderBy(u => u.Offset).ToList();
            foreach (var o in new[] { ChunkingOptions.Default, ChunkingOptions.LargeFiles })
            {
                var plan = UnitTiler.Plan(fs, units, o, new byte[o.MaxSize], stopAtCap: false);
                Assert.False(plan.Fragmented, $"{path}: {plan.ShortPieces} short pieces > cap {plan.Cap} (MinSize {o.MinSize})");
                var ratio = (double)plan.ShortPieces / plan.Cap;
                if (ratio > worst.Ratio) worst = (ratio, $"{Path.GetFileName(path)} at MinSize {o.MinSize}: {plan.ShortPieces} / {plan.Cap}");
            }
        }
        TestContext.Current.TestOutputHelper?.WriteLine($"{files.Length} .uop files; highest short pieces / cap: {worst.Ratio:P1} ({worst.What})");
    }
}
