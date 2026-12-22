using System.Security.Cryptography;
using System.Text;
using PatchSync.Formats.UoPack;
using PatchSync.SDK.Engine;
using PatchSync.SDK.Fetch;
using PatchSync.SDK.Formats;
using PatchSync.SDK.Net;
using PatchSync.SDK.Release;
using PatchSync.SDK.Storage;
using PatchSync.Tests.Engine;
using PatchSync.Tests.Formats.UoPack;
using PatchSync.Tests.Formats.Uop;
using PatchSync.Tests.Infrastructure;

namespace PatchSync.Tests.Benchmarks;

/// <summary>
/// P6 T7: the benchmark's method, on synthetic packs (runs in CI). The measured wire bytes are what a real patch
/// downloads, the published version directories are never written, and the D9 diagnostics count what they claim.
/// </summary>
public sealed class BenchmarkMethodologyTests : IDisposable
{
    private static readonly FormatRegistry UoPackFormats = FormatRegistry.Empty.Add(new UoPackFormat());
    private readonly string _root = Path.Combine(Path.GetTempPath(), "psbench-" + Guid.NewGuid().ToString("N"));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public BenchmarkMethodologyTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    /// <summary>Three synthetic pack versions written under the test root (pack-1, pack-2, pack-3).</summary>
    private IReadOnlyList<string> WriteChain()
    {
        var v1 = SyntheticPack.Default(5);
        var v2 = SyntheticPack.Apply(SyntheticPack.Apply(v1, new PackMutation.ChangeFrame("art/page_0001.bin", 1)),
            new PackMutation.InsertRecord("gumps/gumps.bin", 40));
        var v3 = SyntheticPack.Apply(SyntheticPack.Apply(v2, new PackMutation.AddPage()), new PackMutation.GrowRecord("audio/sounds.bin", 2));
        var dirs = new List<string>();
        foreach (var (spec, i) in new[] { v1, v2, v3 }.Select((s, i) => (s, i + 1)))
        {
            var dir = Path.Combine(_root, $"pack-{i}");
            Directory.CreateDirectory(dir);
            SyntheticPack.Write(dir, spec);
            dirs.Add(dir);
        }
        return dirs;
    }

    [Theory]
    [InlineData("plain")]
    [InlineData("uopack-v1")]
    public async Task SyntheticChain_WireBytes_EqualRealPatchBundleBytes(string mode)
    {
        var formats = mode == "plain" ? FormatRegistry.Empty : UoPackFormats;
        var dirs = WriteChain();
        var work = Path.Combine(_root, "work");

        var rows = await DeltaBenchmark.RunChainAsync(dirs, formats, mode, compressionLevel: 3, work, Ct);

        Assert.Equal(2, rows.Count);
        Assert.Equal(["pack-1", "pack-2"], rows.Select(r => r.From));
        Assert.Equal(["pack-2", "pack-3"], rows.Select(r => r.To));
        Assert.All(rows, r => Assert.Equal(mode, r.Mode));
        Assert.All(rows, r => Assert.Equal(mode == "plain", r.Units is null));

        // Real sequential patches of the same releases over a single-range CDN.
        var cdn = new FakeCdn(DeltaBenchmark.CdnRoot(work), CdnRangeMode.SingleRange);
        using var client = new HttpClient(new FakeCdnHandler(cdn)) { BaseAddress = new Uri("http://cdn.test/") };
        using var storage = new HttpStorageProvider(client, supportsMultiRange: false);
        var engine = new PatchEngine(storage, new PatchEngineOptions
        {
            MaxConcurrency = 2,
            Fetch = new ChunkFetcherOptions { Retry = EngineScenario.NoDelayRetry },
            FreeSpaceProbe = _ => long.MaxValue,
            Formats = formats,
        });
        var install = Path.Combine(_root, "install");
        for (var v = 0; v < dirs.Count; v++)
        {
            var version = Path.GetFileName(dirs[v]);
            var release = await ManifestLoader.LoadAsync(storage, DeltaBenchmark.VersionPrefix(version), version,
                UnsignedManifestVerifier.Instance, Ct);
            var result = await engine.PatchAsync(install, release, null, Ct);
            Assert.True(result.Success, result.Message);
            if (v == 0) continue;
            var row = rows[v - 1];
            Assert.Equal(cdn.BytesServedUnder(DeltaBenchmark.VersionPrefix(version) + "bundles/"), row.WireBytes);
            Assert.Equal(result.Summary.WireBytes, row.WireBytes);
            Assert.Equal(result.Summary.RequestCount, row.RequestCount);
            Assert.Equal(result.Summary.BytesFromLocal, row.BytesFromLocal);
            Assert.Equal(release.Chunks.Chunks.Count, row.ChunkCount);
            Assert.Equal(release.Manifest.ChunkTable.Size, row.ChunkTableBytes);
        }
        Assert.True(rows[0].WireBytes > 0);
        Assert.True(rows[0].WireBytes < rows[0].ShippedBytes / 2, $"wire {rows[0].WireBytes} of {rows[0].ShippedBytes}");
    }

    [Fact]
    public async Task SyntheticChain_ChangedFileBytes_IsTheFileLevelBaseline()
    {
        var dirs = WriteChain();
        var rows = await DeltaBenchmark.RunChainAsync(dirs, FormatRegistry.Empty, "plain", 3, Path.Combine(_root, "work"), Ct);

        // pack-1 → pack-2: page_0001, gumps.bin and manifest.json changed.
        var changed = new[] { "art/page_0001.bin", "gumps/gumps.bin", "manifest.json" }
            .Sum(p => new FileInfo(Path.Combine(dirs[1], p)).Length);
        Assert.Equal(changed, rows[0].ChangedFileBytes);
        var shipped = Directory.EnumerateFiles(dirs[1], "*", SearchOption.AllDirectories).Sum(p => new FileInfo(p).Length);
        Assert.Equal(shipped, rows[0].ShippedBytes);
    }

    [Fact]
    public async Task SyntheticChain_OldDirectoryNotWritten()
    {
        var dirs = WriteChain();
        var before = dirs.ToDictionary(d => d, Snapshot);

        await DeltaBenchmark.RunChainAsync(dirs, UoPackFormats, "uopack-v1", 3, Path.Combine(_root, "work"), Ct);

        foreach (var dir in dirs)
        {
            Assert.False(Directory.Exists(Path.Combine(dir, ".patchsync")), $"{dir} has .patchsync");
            Assert.Equal(before[dir], Snapshot(dir));
        }
    }

    private static string Snapshot(string dir)
    {
        var sb = new StringBuilder();
        foreach (var path in Directory.EnumerateFileSystemEntries(dir, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            var info = new FileInfo(path);
            sb.Append(Path.GetRelativePath(dir, path)).Append('|');
            if (info.Exists)
                sb.Append(info.Length).Append('|').Append(info.LastWriteTimeUtc.Ticks).Append('|')
                    .Append(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))));
            sb.Append('\n');
        }
        return sb.ToString();
    }

    // ---- UnitDiagnostics ----

    private (string Old, string New) WritePair(PackSpec v1, PackSpec v2)
    {
        var oldDir = Path.Combine(_root, "old");
        var newDir = Path.Combine(_root, "new");
        SyntheticPack.Write(Directory.CreateDirectory(oldDir).FullName, v1);
        SyntheticPack.Write(Directory.CreateDirectory(newDir).FullName, v2);
        return (oldDir, newDir);
    }

    private static IReadOnlyList<string> Paths(PackSpec spec) => [.. spec.Files.Select(f => f.Path), "manifest.json"];

    [Fact]
    public void UnitDiagnostics_RecompressedFrame_CountsDecodedSameStoredDifferent()
    {
        var v1 = SyntheticPack.Default(7);
        var v2 = SyntheticPack.Apply(v1, new PackMutation.RecompressFrame("art/page_0001.bin", 1, 19));
        var (oldDir, newDir) = WritePair(v1, v2);

        var diff = UnitDiagnostics.Compare(oldDir, newDir, Paths(v2));

        Assert.Equal(1, diff.DecodedSameStoredDifferent);
        Assert.Equal(diff.Units - 1, diff.UnitsReused);
        Assert.Equal(0, diff.FilesWithFrameCascade);
        // tiledata.bin is Kind 0 but not a record store: a pack file without units.
        Assert.Equal(1, diff.OpaqueFiles);
        Assert.Equal(["new: A Kind 0 file that is not a record store has no units. (1 file)"], diff.OpaqueReasons);
    }

    [Fact]
    public void UnitDiagnostics_ShiftedFrames_CountsCascade()
    {
        // Five 16 KiB frames; 100 bytes inserted in frame 1 shift the decoded bytes of frames 2, 3 and 4.
        var logical = Compressible(5 * 16 * 1024, 3);
        var shifted = logical[..(16 * 1024 + 500)].Concat(Compressible(100, 4)).Concat(logical[(16 * 1024 + 500)..]).ToArray();
        var inPlace = logical.ToArray();
        inPlace[16 * 1024 + 500] ^= 0xFF;
        var oldDir = Directory.CreateDirectory(Path.Combine(_root, "old")).FullName;
        var newDir = Directory.CreateDirectory(Path.Combine(_root, "new")).FullName;
        Directory.CreateDirectory(Path.Combine(oldDir, "art"));
        Directory.CreateDirectory(Path.Combine(newDir, "art"));
        File.WriteAllBytes(Path.Combine(oldDir, "art", "page_0000.bin"), SyntheticPack.Kind3(PackMagic.PPAK, logical, 16 * 1024));
        File.WriteAllBytes(Path.Combine(oldDir, "art", "page_0001.bin"), SyntheticPack.Kind3(PackMagic.PPAK, logical, 16 * 1024));
        File.WriteAllBytes(Path.Combine(newDir, "art", "page_0000.bin"), SyntheticPack.Kind3(PackMagic.PPAK, shifted, 16 * 1024));
        File.WriteAllBytes(Path.Combine(newDir, "art", "page_0001.bin"), SyntheticPack.Kind3(PackMagic.PPAK, inPlace, 16 * 1024));

        var diff = UnitDiagnostics.Compare(oldDir, newDir, ["art/page_0000.bin", "art/page_0001.bin"]);

        // Only the shifted page cascades; the in-place change touches frame 1 alone.
        Assert.Equal(1, diff.FilesWithFrameCascade);
        Assert.Equal(6 + 5, diff.Units);
        Assert.Equal(1 + 4, diff.UnitsReused);
        Assert.Equal(0, diff.DecodedSameStoredDifferent);
    }

    [Fact]
    public void UnitDiagnostics_BrotliOldSide_CountsOpaqueFilesWithReasons()
    {
        var v2 = SyntheticPack.Default(9);
        var v1 = SyntheticPack.Apply(v2, new PackMutation.ToBrotliEpoch());
        var (oldDir, newDir) = WritePair(v1, v2);

        var diff = UnitDiagnostics.Compare(oldDir, newDir, Paths(v2));

        // Old side: 3 pages + 2 regions are Kind 2 and gumps.bin holds codec-1 records; sounds.bin (raw records) stays
        // structured. New side: tiledata.bin has no units.
        Assert.Equal(7, diff.OpaqueFiles);
        Assert.Contains("old: Brotli file (kind 2, pre-1.6 pack). (5 files)", diff.OpaqueReasons);
        Assert.Contains(diff.OpaqueReasons, r => r.StartsWith("old: ", StringComparison.Ordinal)
            && r.Contains(RecordStoreTable.BrotliRecordReason, StringComparison.Ordinal) && r.EndsWith("(1 file)", StringComparison.Ordinal));
        // sounds.bin holds raw records only, so it has no units; nothing else is comparable, so nothing is reused.
        Assert.Equal(0, diff.UnitsReused);
        Assert.True(diff.Units > 0);
        Assert.Equal(0, diff.DecodedSameStoredDifferent);
        Assert.Equal(0, diff.FilesWithFrameCascade);
    }

    private static byte[] Compressible(int length, int seed)
    {
        var rng = new Random(seed);
        var words = new[] { "tile", "art", "gump", "hue", "map", "frame", "static", "land" };
        var sb = new StringBuilder();
        while (sb.Length < length) sb.Append(words[rng.Next(words.Length)]).Append(rng.Next(100)).Append(' ');
        return Encoding.ASCII.GetBytes(sb.ToString(0, length));
    }

    // ---- Report ----

    private static BenchmarkRow Row(string from, string to, string mode, long wire, UnitDiff? units = null) =>
        new(from, to, mode, ShippedBytes: 1_000_000_000, ChangedFileBytes: 600_000_000, WireBytes: wire, RequestCount: 12,
            BytesFromLocal: 400_000_000, ChunkTableBytes: 900_000, ChunkCount: 16_000, BuildTime: TimeSpan.FromSeconds(61),
            PlanTime: TimeSpan.FromSeconds(4), units);

    [Fact]
    public void Report_WritesRowPerPairAndMode_AndCriterionParagraph()
    {
        var clean = new UnitDiff(100, 90, 0, 0, 0, []);
        var violating = new UnitDiff(100, 80, 3, 1, 2, ["new: Brotli file (kind 2, pre-1.6 pack). (2 files)"]);
        var packRows = new[]
        {
            Row("classic-1.0", "classic-1.1", "plain", 200_000_000),
            Row("classic-1.0", "classic-1.1", "uopack-v1", 150_000_000, clean),
            Row("classic-1.1", "classic-1.2", "plain", 100_000_000),
            Row("classic-1.1", "classic-1.2", "uopack-v1", 110_000_000, violating),
        };
        var uopRows = new[] { Row("synthetic-uop-1", "synthetic-uop-2", "plain", 5_000), Row("synthetic-uop-1", "synthetic-uop-2", "uop-v1", 4_000) };
        var env = new BenchmarkEnvironment(new DateTime(2026, 12, 7, 0, 0, 0, DateTimeKind.Utc), "test machine", 8, 19, "abc1234");
        var path = Path.Combine(_root, "BENCHMARKS.md");

        BenchmarkReport.WriteMarkdown(path, packRows, uopRows, env, notes: ["A note."], uopNote: "No real UOP pair.");

        var lines = File.ReadAllLines(path);
        foreach (var r in packRows.Concat(uopRows))
            Assert.Single(lines, l => l.StartsWith($"| {r.From} → {r.To} | {r.Mode} |", StringComparison.Ordinal));
        var text = File.ReadAllText(path);
        Assert.Contains("## Release criterion 5", text);
        Assert.Contains("abc1234", text);
        Assert.Contains("A note.", text);
        Assert.Contains("No real UOP pair.", text);
        var criterion = text[text.IndexOf("## Release criterion 5", StringComparison.Ordinal)..];
        Assert.Contains("classic-1.0 → classic-1.1: plugin ≤ plain", criterion);
        Assert.Contains("classic-1.1 → classic-1.2: plugin > plain", criterion);
        // The D9 violations of the second pair are listed for the converter issue.
        Assert.Contains("classic-1.1 → classic-1.2: 3 units decoded-same/stored-different (D9.3), 1 file with a frame cascade (D9.2)", criterion);
        Assert.DoesNotContain("classic-1.0 → classic-1.1: 0 units", criterion);
    }

    [Fact]
    public void Report_NoUnitReuse_SaysPackHalfNeedsSecondZstdPack()
    {
        var epoch = new UnitDiff(100, 0, 0, 0, 40, ["old: Brotli file (kind 2, pre-1.6 pack). (40 files)"]);
        var rows = new[] { Row("classic-1.5", "classic-1.6", "plain", 700_000_000), Row("classic-1.5", "classic-1.6", "uopack-v1", 700_000_000, epoch) };
        var env = new BenchmarkEnvironment(DateTime.UtcNow, "m", 4, 9, null);
        var path = Path.Combine(_root, "BENCHMARKS.md");

        BenchmarkReport.WriteMarkdown(path, rows, [], env);

        var text = File.ReadAllText(path);
        Assert.Contains("second zstd-era pack", text);
        Assert.Contains("level 9", text);

        BenchmarkReport.WriteMarkdown(path, rows, [], env, zstdPackPairMeasured: true);
        Assert.DoesNotContain("second zstd-era pack", File.ReadAllText(path));
    }

    [Fact]
    public void Report_ProposedRule_ToleratesEpochPairWithinPerMille()
    {
        var env = new BenchmarkEnvironment(DateTime.UtcNow, "m", 4, 19, null);
        var path = Path.Combine(_root, "BENCHMARKS.md");
        BenchmarkRow[] epoch = [Row("classic-1.5", "classic-1.6", "plain", 1_000_000_000), Row("classic-1.5", "classic-1.6", "uopack-v1", 1_000_500_000)];

        BenchmarkReport.WriteMarkdown(path, epoch, [], env, epochPairs: new HashSet<string> { "classic-1.5 → classic-1.6" });
        var text = File.ReadAllText(path);
        Assert.Contains("pending owner sign-off", text);
        Assert.Contains("classic-1.5 → classic-1.6 (format epoch): plugin > plain", text);
        Assert.Contains("proposed rule holds", text);
        Assert.Contains("Likely cause (not verified)", text);
        Assert.Contains("The proposed rule holds on every measured upgrade.", text);

        // With the measured Kind 3 dedup, the line states the numbers instead of an unverified cause.
        var dedup = new KindThreeDedup(Files: 10, Bytes: 900_000_000, PlainChunks: 15_000, PlainUniqueBytes: 899_000_000,
            PluginChunks: 9_000, PluginUniqueBytes: 899_400_000);
        BenchmarkReport.WriteMarkdown(path, epoch, [], env, epochPairs: new HashSet<string> { "classic-1.5 → classic-1.6" },
            epochDedup: new Dictionary<string, KindThreeDedup> { ["classic-1.5 → classic-1.6"] = dedup });
        text = File.ReadAllText(path);
        Assert.Contains("plain cuts 15,000 chunks and dedups 1,000,000 bytes", text);
        Assert.Contains("the plugin cuts 9,000", text);
        Assert.Contains("dedup 400,000 bytes less", text);
        Assert.DoesNotContain("Likely cause (not verified)", text);

        // The same excess within one codec era fails the rule.
        BenchmarkReport.WriteMarkdown(path, epoch, [], env);
        text = File.ReadAllText(path);
        Assert.Contains("proposed rule **fails**", text);
        Assert.DoesNotContain("cause", text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Report_UopEditSection_AltRowsShownButNotJudged()
    {
        var env = new BenchmarkEnvironment(DateTime.UtcNow, "m", 4, 19, null);
        var path = Path.Combine(_root, "BENCHMARKS.md");
        BenchmarkRow[] edits =
        [
            Row("uop-edit-1", "uop-edit-2", "plain", 1_000_000),
            Row("uop-edit-1", "uop-edit-2", "uop-v1", 900_000),
            Row("uop-edit-1", "uop-edit-2", BenchmarkReport.AlternativePrefix + "x", 1_100_000),
        ];

        BenchmarkReport.WriteMarkdown(path, [], [], env, uopEditRows: edits, uopEditNote: "How the edits were made.");

        var text = File.ReadAllText(path);
        Assert.Contains("## UOP (real files, synthetic edits)", text);
        Assert.Contains("How the edits were made.", text);
        Assert.Contains($"| uop-edit-1 → uop-edit-2 | {BenchmarkReport.AlternativePrefix}x |", text);
        var criterion = text[text.IndexOf("## Release criterion 5", StringComparison.Ordinal)..];
        Assert.Contains("uop-edit-1 → uop-edit-2: plugin ≤ plain (uop-v1", criterion);
        Assert.Contains("real files with synthetic edits", criterion);
        // The alternative (worse than plain) is shown in the table but not judged, so the rule still holds.
        Assert.DoesNotContain(BenchmarkReport.AlternativePrefix + "x", criterion);
        Assert.Contains("The proposed rule holds on every measured upgrade.", text);
        Assert.Contains("UOP half: no real client upgrade", text);
    }

    [Fact]
    public void UopEditor_EditsEntries_KeepsTableConsistent_LeavesOtherEntriesIntact()
    {
        var entries = SyntheticUop.RandomEntries(250, 3000, seed: 5, compression: 0, headerLength: 8);
        var source = Path.Combine(_root, "v1.uop");
        var target = Path.Combine(_root, "v2.uop");
        var original = SyntheticUop.Build(entries, blockCapacity: 100);
        File.WriteAllBytes(source, original);

        var stats = UopEditor.Edit(source, target, seed: 1, rewrite: 0.05, grow: 0.02, add: 0.02);

        Assert.Equal(original, File.ReadAllBytes(source));
        Assert.Equal(250, stats.Entries);
        Assert.True(stats.Rewritten > 0 && stats.Grown > 0 && stats.Added == 5, stats.ToString());
        var before = Read(original);
        var after = Read(File.ReadAllBytes(target));
        Assert.Equal(250 + stats.Added, after.Count);
        // Every original entry is still listed under its name hash; all but the edited ones are byte-identical.
        var unchanged = before.Count(kv => after.TryGetValue(kv.Key, out var bytes) && bytes.AsSpan().SequenceEqual(kv.Value));
        Assert.True(before.Keys.All(after.ContainsKey));
        Assert.Equal(250 - stats.Rewritten - stats.Grown, unchanged);

        static Dictionary<ulong, byte[]> Read(byte[] file)
        {
            using var ms = new MemoryStream(file, writable: false);
            Assert.True(PatchSync.Formats.Uop.UopLayoutReader.TryRead(ms, out var layout, out var reason), reason);
            return layout!.Entries.ToDictionary(e => e.NameHash,
                e => file.AsSpan((int)e.Offset, e.HeaderLength + e.CompressedSize).ToArray());
        }
    }

    [Fact]
    public void UopUnitVariant_UncompressedAsGaps_EqualsPlain_EntriesAsUnitsEqualsUopV1()
    {
        var options = ReleaseFixture.SmallChunks;
        var file = SyntheticUop.Build(SyntheticUop.RandomEntries(150, 6000, seed: 8, compression: 0));
        List<(long, int)> Cut(Func<Stream, IEnumerable<PatchSync.Common.Chunking.ChunkBoundary>> chunk)
        {
            using var ms = new MemoryStream(file, writable: false);
            return chunk(ms).Select(c => (c.Offset, c.Length)).ToList();
        }

        var plain = Cut(ms => new PatchSync.Common.Chunking.FastCDCChunker().Chunk(ms, options));
        Assert.Equal(plain, Cut(ms => new UopUnitVariant("alt", uncompressedEntriesAreUnits: false).GetChunks(ms, options)));
        var units = Cut(ms => new PatchSync.Formats.Uop.UopFormat().GetChunks(ms, options));
        Assert.NotEqual(plain, units);
        Assert.Equal(units, Cut(ms => new UopUnitVariant("alt", uncompressedEntriesAreUnits: true).GetChunks(ms, options)));
    }
}
