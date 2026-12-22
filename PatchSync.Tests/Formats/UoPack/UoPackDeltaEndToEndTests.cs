using System.Security.Cryptography;
using PatchSync.Common.Hashing;
using PatchSync.Common.Manifest;
using PatchSync.Common.Release;
using PatchSync.Formats.UoPack;
using PatchSync.SDK.Client;
using PatchSync.SDK.Engine;
using PatchSync.SDK.Fetch;
using PatchSync.SDK.Formats;
using PatchSync.SDK.Net;
using PatchSync.SDK.Planning;
using PatchSync.SDK.Release;
using PatchSync.Tests.Engine;
using PatchSync.Tests.Infrastructure;

namespace PatchSync.Tests.Formats.UoPack;

/// <summary>
/// P6 T6 (criterion 5, automated half): a client with the UoPack plugin patches a ModernUO client pack by fetching only
/// changed Kind 3 frames and record-store records (plus the table chunks around them) and copying the rest verbatim
/// from its local files; the installed tree is byte-identical to the release.
/// </summary>
public sealed class UoPackDeltaEndToEndTests
{
    private const string V1 = "1.0.0";
    private const string V2 = "2.0.0";
    private const string Page1 = "art/page_0001.bin";
    private const string Gumps = "gumps/gumps.bin";
    private static readonly FormatRegistry Formats = FormatRegistry.Empty.Add(new UoPackFormat());

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// One v1 → v2 pack update over a <see cref="FakeCdn"/>: both releases built with the uo-pack preset and
    /// <paramref name="formats"/>, v1 installed by a patch, v2 loaded but not yet applied.
    /// </summary>
    private sealed class PackScenario : IDisposable
    {
        public required ReleaseFixture Fx { get; init; }
        public required FormatRegistry Formats { get; init; }
        public required PackSpec Spec1 { get; init; }
        public required PackSpec Spec2 { get; init; }
        public required LoadedRelease R1 { get; init; }
        public required LoadedRelease R2 { get; init; }

        public string Install => Path.Combine(Fx.Tree.Root, "install");

        public string Full(string relative) => Path.Combine(Install, relative.Replace('/', Path.DirectorySeparatorChar));

        public long BundleBytes(string version) => Fx.Cdn.BytesServedUnder(ReleaseFixture.Prefix(version) + "bundles/");

        public PatchEngine Engine() => new(Fx.Storage, new PatchEngineOptions
        {
            MaxConcurrency = 2,
            Fetch = new ChunkFetcherOptions { Retry = EngineScenario.NoDelayRetry },
            FreeSpaceProbe = _ => long.MaxValue,
            Formats = Formats,
        });

        public PatchSyncClient Client() => new(Fx.Storage, new PatchClientOptions
        {
            RequireSignature = false,
            ManifestVerifier = UnsignedManifestVerifier.Instance,
            Retry = EngineScenario.NoDelayRetry,
            MaxConcurrency = 2,
            Formats = Formats,
        });

        public static async Task<PackScenario> CreateAsync(PackSpec v1, PackSpec v2, FormatRegistry? formats = null,
            CdnRangeMode mode = CdnRangeMode.MultiRange)
        {
            formats ??= UoPackDeltaEndToEndTests.Formats;
            var fx = new ReleaseFixture(mode);
            try
            {
                var r1 = await BuildAsync(fx, V1, v1, formats, previous: null);
                var r2 = await BuildAsync(fx, V2, v2, formats, previous: r1.Manifest);
                var s = new PackScenario { Fx = fx, Formats = formats, Spec1 = v1, Spec2 = v2, R1 = r1, R2 = r2 };
                await s.Engine().PatchAsync(s.Install, r1, null, Ct);
                s.AssertTree(r1);
                return s;
            }
            catch
            {
                fx.Dispose();
                throw;
            }
        }

        private static async Task<LoadedRelease> BuildAsync(ReleaseFixture fx, string version, PackSpec spec, FormatRegistry formats,
            ReleaseManifest? previous)
        {
            if (Directory.Exists(fx.Tree.Source)) Directory.Delete(fx.Tree.Source, recursive: true);
            Directory.CreateDirectory(fx.Tree.Source);
            SyntheticPack.Write(fx.Tree.Source, spec);
            await fx.BuildAsync(version, managed: UoPackPresets.Pack, previous: previous, formats: formats);
            return await ManifestLoader.LoadAsync(fx.Storage, ReleaseFixture.Prefix(version), version, UnsignedManifestVerifier.Instance, Ct);
        }

        /// <summary>The install holds exactly the release's files, each matching its manifest SHA-256.</summary>
        public void AssertTree(LoadedRelease release)
        {
            var expected = release.Manifest.Files.Select(f => f.Path).Order(StringComparer.Ordinal);
            var actual = Directory.EnumerateFiles(Install, "*", SearchOption.AllDirectories)
                .Select(p => Path.GetRelativePath(Install, p).Replace(Path.DirectorySeparatorChar, '/'))
                .Where(p => !p.StartsWith(".patchsync/", StringComparison.Ordinal))
                .Order(StringComparer.Ordinal);
            Assert.Equal(expected, actual);
            foreach (var file in release.Manifest.Files)
                Assert.Equal(file.Sha256, Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(Full(file.Path)))), ignoreCase: true);
        }

        public void Dispose() => Fx.Dispose();
    }

    // ---- Release helpers ----

    private static HashSet<Hash256> Hashes(LoadedRelease release) => release.Chunks.Chunks.Select(c => c.Hash).ToHashSet();

    private static int FileIndex(LoadedRelease release, string path)
    {
        for (var i = 0; i < release.Manifest.Files.Count; i++)
            if (release.Manifest.Files[i].Path == path) return i;
        throw new ArgumentException(path);
    }

    /// <summary>The chunks of <paramref name="path"/> with their byte ranges in the file.</summary>
    private static List<(int Chunk, long Offset, int Length)> FileChunks(LoadedRelease release, string path)
    {
        var list = new List<(int, long, int)>();
        long offset = 0;
        foreach (var c in release.Chunks.GetFileChunks(FileIndex(release, path)))
        {
            var length = release.Chunks.Chunks[c].Length;
            list.Add((c, offset, length));
            offset += length;
        }
        return list;
    }

    private static int ChunkOf(LoadedRelease release, ReadOnlySpan<byte> unit)
    {
        var hash = new Hash256(SHA256.HashData(unit));
        var chunks = release.Chunks.Chunks;
        for (var i = 0; i < chunks.Count; i++)
            if (chunks[i].Hash == hash) return i;
        throw new ArgumentException("unit is not a chunk of the release");
    }

    /// <summary>The format units of <paramref name="file"/> (asserted structured, not opaque).</summary>
    private static IReadOnlyList<FormatUnit> Units(byte[] file)
    {
        using var ms = new MemoryStream(file, writable: false);
        var analysis = UoPackFormat.Analyze(ms);
        Assert.NotEqual(UoPackLayoutKind.Opaque, analysis.Kind);
        return analysis.Units;
    }

    private static HashSet<int> ChunksOfFiles(LoadedRelease release, params string[] paths) =>
        paths.SelectMany(p => FileChunks(release, p).Select(c => c.Chunk)).ToHashSet();

    private static void AssertExpectedFetch(PackScenario s, PatchResult result)
    {
        // The local index cuts every v1 file exactly as the builder did, so exactly the hashes new in v2 are fetched.
        var expected = Hashes(s.R2);
        expected.ExceptWith(Hashes(s.R1));
        Assert.Equal(expected.Count, result.Summary.ChunksToFetch);
        Assert.True(expected.SetEquals(result.FetchedChunks.Select(c => s.R2.Chunks.Chunks[c].Hash)), "fetched hashes != hashes new in v2");
        Assert.Equal(s.BundleBytes(V2), result.Summary.WireBytes);
        Assert.Equal(result.Summary.WireBytes, result.BytesDownloaded);
        Assert.DoesNotContain(result.Warnings, w => w.Code is PatchWarningCodes.FormatNotRegistered or PatchWarningCodes.FormatPluginFailed);
    }

    // ---- Tests ----

    [Theory]
    [InlineData(CdnRangeMode.SingleRange)]
    [InlineData(CdnRangeMode.MultiRange)]
    public async Task ChangeFrame_FetchesOnlyChangedChunks_ByteIdentical(CdnRangeMode mode)
    {
        var v1 = SyntheticPack.Default(11);
        var v2 = SyntheticPack.Apply(v1, new PackMutation.ChangeFrame(Page1, 1));
        using var s = await PackScenario.CreateAsync(v1, v2, mode: mode);
        Assert.Equal(UoPackFormat.Id, s.R2.Manifest.Files.Single(f => f.Path == Page1).Format);

        var result = await s.Engine().PatchAsync(s.Install, s.R2, null, Ct);

        AssertExpectedFetch(s, result);
        s.AssertTree(s.R2);
        // Only the changed page (its frame and the frame-table chunk) and the pack's manifest.json are fetched.
        var page = SyntheticPack.Bytes(v2[Page1]);
        var units = Units(page);
        var fetched = result.FetchedChunks.ToHashSet();
        Assert.Subset(ChunksOfFiles(s.R2, Page1, "manifest.json"), fetched);
        Assert.Contains(ChunkOf(s.R2, page.AsSpan((int)units[1].Offset, (int)units[1].Length)), fetched);
        foreach (var other in new[] { units[0], units[2] })
            Assert.DoesNotContain(ChunkOf(s.R2, page.AsSpan((int)other.Offset, (int)other.Length)), fetched);
        Assert.Equal(FileDecision.UpToDate, result.Decisions["gumps/gumps.bin"]);
        Assert.True(result.BytesFromLocal >= units[0].Length + units[2].Length, $"from local {result.BytesFromLocal}");
    }

    [Fact]
    public async Task InsertRecord_FetchesNewPayloadAndTableChunksOnly()
    {
        const int at = 100;
        var v1 = SyntheticPack.Default(12);
        var v2 = SyntheticPack.Apply(v1, new PackMutation.InsertRecord(Gumps, at));
        using var s = await PackScenario.CreateAsync(v1, v2);

        var result = await s.Engine().PatchAsync(s.Install, s.R2, null, Ct);

        AssertExpectedFetch(s, result);
        s.AssertTree(s.R2);
        var fetched = result.FetchedChunks.ToHashSet();
        Assert.Subset(ChunksOfFiles(s.R2, Gumps, "manifest.json"), fetched);

        var store = SyntheticPack.Bytes(v2[Gumps]);
        var units = Units(store);
        var payloadStart = units.Min(u => u.Offset);
        var inserted = SyntheticPack.Stored(((StorePackFile)v2[Gumps]).Records[at]);
        var newUnit = units.Single(u => store.AsSpan((int)u.Offset, (int)u.Length).SequenceEqual(inserted));
        var minSize = s.R2.Manifest.Chunking.ToOptions().MinSize;

        // Every payload that is a chunk of its own (at least MinSize) and existed in v1 is copied from the local file.
        var old = SyntheticPack.Bytes(v1[Gumps]);
        var v1Payloads = Units(old).Select(u => Convert.ToHexString(SHA256.HashData(old.AsSpan((int)u.Offset, (int)u.Length)))).ToHashSet();
        foreach (var u in units.Where(u => u.Length >= minSize && u != newUnit))
        {
            Assert.Contains(Convert.ToHexString(SHA256.HashData(store.AsSpan((int)u.Offset, (int)u.Length))), v1Payloads);
            foreach (var c in FileChunks(s.R2, Gumps).Where(c => c.Offset < u.Offset + u.Length && u.Offset < c.Offset + c.Length))
                Assert.DoesNotContain(c.Chunk, fetched);
        }

        // Fetched store chunks: the tables (slots shift, offsets move), the new payload (alone or in its small-payload
        // group), and at most two neighbouring small-payload groups whose content-defined grouping changed.
        var gumpChunks = FileChunks(s.R2, Gumps).Where(c => fetched.Contains(c.Chunk)).ToList();
        Assert.Contains(gumpChunks, c => c.Offset < newUnit.Offset + newUnit.Length && newUnit.Offset < c.Offset + c.Length);
        var others = gumpChunks.Count(c => c.Offset + c.Length > payloadStart
            && !(c.Offset < newUnit.Offset + newUnit.Length && newUnit.Offset < c.Offset + c.Length));
        Assert.True(others <= 2, $"{others} payload chunks fetched besides the new record");
        var payloadFetched = gumpChunks.Where(c => c.Offset >= payloadStart).Sum(c => (long)c.Length);
        Assert.True(payloadFetched < (store.Length - payloadStart) / 10, $"payload bytes fetched {payloadFetched}");
    }

    [Fact]
    public async Task PluginWireBytes_AtMostPlain_OnChangeFrame()
    {
        var v1 = SyntheticPack.Default(13);
        var v2 = SyntheticPack.Apply(v1, new PackMutation.ChangeFrame(Page1, 1));
        using var plugin = await PackScenario.CreateAsync(v1, v2);
        using var plain = await PackScenario.CreateAsync(v1, v2, FormatRegistry.Empty);
        Assert.All(plain.R2.Manifest.Files, f => Assert.Null(f.Format));

        var withPlugin = await plugin.Engine().PatchAsync(plugin.Install, plugin.R2, null, Ct);
        var withoutPlugin = await plain.Engine().PatchAsync(plain.Install, plain.R2, null, Ct);

        plugin.AssertTree(plugin.R2);
        plain.AssertTree(plain.R2);
        Assert.True(withPlugin.Summary.WireBytes <= withoutPlugin.Summary.WireBytes,
            $"plugin {withPlugin.Summary.WireBytes} > plain {withoutPlugin.Summary.WireBytes}");
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"ChangeFrame wire bytes: plugin {withPlugin.Summary.WireBytes}, plain {withoutPlugin.Summary.WireBytes}");
    }

    [Fact]
    public async Task AddPage_NewFileFetched_OthersUpToDate()
    {
        var v1 = SyntheticPack.Default(14);
        var v2 = SyntheticPack.Apply(v1, new PackMutation.AddPage());
        using var s = await PackScenario.CreateAsync(v1, v2);
        const string added = "art/page_0003.bin";
        Assert.Equal(UoPackFormat.Id, s.R2.Manifest.Files.Single(f => f.Path == added).Format);

        var result = await s.Engine().PatchAsync(s.Install, s.R2, null, Ct);

        AssertExpectedFetch(s, result);
        s.AssertTree(s.R2);
        foreach (var (path, decision) in result.Decisions)
            Assert.Equal(path is added or "manifest.json" ? FileDecision.Stage : FileDecision.UpToDate, decision);
        Assert.Subset(ChunksOfFiles(s.R2, added, "manifest.json"), result.FetchedChunks.ToHashSet());
    }

    [Fact]
    public async Task RecompressFrame_DecodedSame_StoredDifferent_FetchedAndExact()
    {
        // Review Focus 1: a frame re-encoded at another zstd level decodes to the same bytes, but units are identified by
        // their stored bytes, so it is fetched and the installed file is the published one.
        const int frame = 2;
        var v1 = SyntheticPack.Default(15);
        var v2 = SyntheticPack.Apply(v1, new PackMutation.RecompressFrame(Page1, frame, 19));
        var old = SyntheticPack.Bytes(v1[Page1]);
        var page = SyntheticPack.Bytes(v2[Page1]);
        var oldUnit = Units(old)[frame];
        var unit = Units(page)[frame];
        Assert.False(old.AsSpan((int)oldUnit.Offset, (int)oldUnit.Length).SequenceEqual(page.AsSpan((int)unit.Offset, (int)unit.Length)));
        using var s = await PackScenario.CreateAsync(v1, v2);

        var result = await s.Engine().PatchAsync(s.Install, s.R2, null, Ct);

        AssertExpectedFetch(s, result);
        s.AssertTree(s.R2);
        var fetched = result.FetchedChunks.ToHashSet();
        Assert.Contains(ChunkOf(s.R2, page.AsSpan((int)unit.Offset, (int)unit.Length)), fetched);
        var units = Units(page);
        for (var i = 0; i < frame; i++)
            Assert.DoesNotContain(ChunkOf(s.R2, page.AsSpan((int)units[i].Offset, (int)units[i].Length)), fetched);
        Assert.Subset(ChunksOfFiles(s.R2, Page1, "manifest.json"), fetched);
    }

    [Fact]
    public async Task CodecEpoch_BrotliToZstd_ChangedFilesFullyFetched_ByteIdentical()
    {
        // D8: a codec change is a format epoch, a full download of the recompressed content. v1 (Brotli era) is built
        // plain (pages, regions) or opaque (record stores with codec-1 records); v2 is the same pack in zstd.
        var v2 = SyntheticPack.Default(16);
        var v1 = SyntheticPack.Apply(v2, new PackMutation.ToBrotliEpoch());
        using var s = await PackScenario.CreateAsync(v1, v2);
        Assert.Null(s.R1.Manifest.Files.Single(f => f.Path == Page1).Format);
        Assert.Equal(UoPackFormat.Id, s.R2.Manifest.Files.Single(f => f.Path == Page1).Format);

        var result = await s.Engine().PatchAsync(s.Install, s.R2, null, Ct);

        AssertExpectedFetch(s, result);
        s.AssertTree(s.R2);

        // The cost of the epoch: every chunk of the pages and regions, and every store chunk holding a record that was
        // Brotli (codec 1) in v1 and is zstd (codec 2) now. Raw (codec 0) records keep their bytes across the epoch and
        // may legitimately be reused (T5 ruling), so they are not counted.
        var recompressed = new HashSet<int>();
        foreach (var file in v2.Files)
        {
            switch (file)
            {
                case ChunkedPackFile:
                    recompressed.UnionWith(FileChunks(s.R2, file.Path).Select(c => c.Chunk));
                    break;
                case StorePackFile store:
                {
                    var zstd = store.Records.Where(r => r.AliasOf is null && r.Codec == 2)
                        .Select(r => Convert.ToHexString(SHA256.HashData(SyntheticPack.Stored(r)))).ToHashSet();
                    var bytes = SyntheticPack.Bytes(store);
                    var units = Units(bytes).Where(u =>
                        zstd.Contains(Convert.ToHexString(SHA256.HashData(bytes.AsSpan((int)u.Offset, (int)u.Length))))).ToList();
                    Assert.Equal(zstd.Count, units.Count);
                    recompressed.UnionWith(FileChunks(s.R2, file.Path)
                        .Where(c => units.Any(u => c.Offset < u.Offset + u.Length && u.Offset < c.Offset + c.Length))
                        .Select(c => c.Chunk));
                    break;
                }
            }
        }
        var epochCost = recompressed.Sum(c => (long)s.R2.Chunks.Chunks[c].CompressedLength);
        Assert.True(epochCost > 0);
        Assert.True(result.Summary.WireBytes >= 0.95 * epochCost, $"wire {result.Summary.WireBytes} < 0.95 x {epochCost}");
    }

    [Fact]
    public async Task Repair_CorruptFrame_FetchesOnlyThatUnit()
    {
        var v1 = SyntheticPack.Default(17);
        using var s = await PackScenario.CreateAsync(v1, v1);
        var page = SyntheticPack.Bytes(v1[Page1]);
        var unit = Units(page)[1];
        var mtime = File.GetLastWriteTimeUtc(s.Full(Page1));
        using (var fs = new FileStream(s.Full(Page1), FileMode.Open, FileAccess.ReadWrite))
        {
            fs.Position = unit.Offset + unit.Length / 2;
            var b = fs.ReadByte();
            fs.Position = unit.Offset + unit.Length / 2;
            fs.WriteByte((byte)(b ^ 0x5A));
        }
        File.SetLastWriteTimeUtc(s.Full(Page1), mtime);

        var result = await s.Client().RepairAsync(s.Install, s.R1, ct: Ct);

        Assert.Equal([Page1], result.Repaired);
        s.AssertTree(s.R1);
        // The frame table and the other frames are unchanged units of the corrupted file and are reused locally.
        Assert.Equal([ChunkOf(s.R1, page.AsSpan((int)unit.Offset, (int)unit.Length))], result.Patch.FetchedChunks);
        Assert.Equal(1, result.Patch.Summary.ChunksToFetch);
        Assert.DoesNotContain(result.Patch.Warnings, w => w.Code is PatchWarningCodes.FormatNotRegistered or PatchWarningCodes.FormatPluginFailed);
    }
}
