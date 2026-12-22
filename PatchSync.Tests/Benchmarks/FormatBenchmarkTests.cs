using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using PatchSync.Formats.Uop;
using PatchSync.Formats.UoPack;
using PatchSync.SDK.Formats;
using PatchSync.Tests.Formats.Uop;

namespace PatchSync.Tests.Benchmarks;

/// <summary>
/// P6 T7 step 5 (manual, release criterion 5): the delta benchmark over real data, writing <c>dev-docs/benchmarks.md</c>.
/// Skipped unless <c>PATCHSYNC_BENCH=1</c> (it takes minutes to hours).
/// </summary>
/// <remarks>
/// Environment: <c>PATCHSYNC_UO_PACKS</c> (root of the <c>classic-*</c> version folders, sorted by numeric version),
/// <c>PATCHSYNC_BENCH_PACKS</c> (optional comma-separated subset of those folder names), <c>PATCHSYNC_BENCH_LEVEL</c>
/// (zstd level, default 19), <c>PATCHSYNC_BENCH_REPORT</c> (default <c>dev-docs/benchmarks.md</c> next to
/// <c>PatchSync.sln</c>), <c>PATCHSYNC_BENCH_WORK</c> (scratch folder for the built releases, default a temp folder),
/// <c>PATCHSYNC_UO_CLIENT_OLD</c> + <c>PATCHSYNC_UO_CLIENT</c> (a real UOP pair). The source folders are only read.
/// Both tests share one run, which writes the whole report.
/// </remarks>
public sealed class FormatBenchmarkTests
{
    private const string Plain = "plain";
    private static readonly Lazy<Task<BenchmarkRun>> Run = new(RunAsync);

    private static bool Enabled => Environment.GetEnvironmentVariable("PATCHSYNC_BENCH") == "1";

    [Fact]
    public async Task UoPacks_WritesReport()
    {
        Assert.SkipUnless(Enabled, "PATCHSYNC_BENCH is not 1");
        Assert.SkipWhen(TestData.UoPacksPath is null, "PATCHSYNC_UO_PACKS not set");
        var run = await Run.Value;

        Assert.NotEmpty(run.PackRows);
        AssertOneRowPerPairAndMode(run, run.PackRows, [Plain, UoPackFormat.Id], run.PackVersions.Count - 1);
    }

    [Fact]
    public async Task UopClient_AppendsRows()
    {
        Assert.SkipUnless(Enabled, "PATCHSYNC_BENCH is not 1");
        Assert.SkipWhen(TestData.UoClientPath is null || TestData.UoClientOldPath is null,
            "PATCHSYNC_UO_CLIENT and PATCHSYNC_UO_CLIENT_OLD are needed for a real UOP pair");
        var run = await Run.Value;

        AssertOneRowPerPairAndMode(run, run.UopRows.Where(r => r.From == RealUopOld).ToArray(), [Plain, UopFormat.Id], 1);
    }

    [Fact]
    public async Task UopRealFilesSyntheticEdits_WritesRows()
    {
        Assert.SkipUnless(Enabled, "PATCHSYNC_BENCH is not 1");
        Assert.SkipWhen(TestData.UoClientPath is null, "PATCHSYNC_UO_CLIENT not set");
        var run = await Run.Value;

        AssertOneRowPerPairAndMode(run, run.UopEditRows, [Plain, UopFormat.Id, UopAlternativeMode], 1);
    }

    private static void AssertOneRowPerPairAndMode(BenchmarkRun run, IReadOnlyList<BenchmarkRow> rows, string[] modes, int pairs)
    {
        Assert.True(File.Exists(run.ReportPath), run.ReportPath);
        var lines = File.ReadAllLines(run.ReportPath);
        Assert.Equal(pairs * modes.Length, rows.Count);
        foreach (var mode in modes)
            Assert.Equal(pairs, rows.Count(r => r.Mode == mode));
        foreach (var r in rows)
            Assert.Single(lines, l => l.StartsWith($"| {r.From} → {r.To} | {r.Mode} |", StringComparison.Ordinal));
    }

    // ---- The run ----

    private const string RealUopOld = "uo-client-old";
    private const string RealUop = "uo-client";

    private sealed record BenchmarkRun(string ReportPath, IReadOnlyList<string> PackVersions, IReadOnlyList<BenchmarkRow> PackRows,
        IReadOnlyList<BenchmarkRow> UopRows, IReadOnlyList<BenchmarkRow> UopEditRows);

    private static async Task<BenchmarkRun> RunAsync()
    {
        var ct = CancellationToken.None;
        var level = int.TryParse(Environment.GetEnvironmentVariable("PATCHSYNC_BENCH_LEVEL"), NumberStyles.Integer,
            CultureInfo.InvariantCulture, out var l) ? l : 19;
        var reportPath = Environment.GetEnvironmentVariable("PATCHSYNC_BENCH_REPORT") is { Length: > 0 } p
            ? Path.GetFullPath(p)
            : Path.Combine(RepoRoot(), "dev-docs", "benchmarks.md");
        // A new folder of this run's own, inside PATCHSYNC_BENCH_WORK or the temp folder; only it is deleted afterwards,
        // never the user's folder or anything else in it.
        var workParent = Environment.GetEnvironmentVariable("PATCHSYNC_BENCH_WORK") is { Length: > 0 } w
            ? Path.GetFullPath(w)
            : Path.GetTempPath();
        var workRoot = Path.Combine(workParent, "psbench-run-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workRoot);
        var uoPack = FormatRegistry.Empty.Add(new UoPackFormat());
        var uop = FormatRegistry.Empty.Add(new UopFormat());

        try
        {
            var notes = new List<string>();
            var packRows = new List<BenchmarkRow>();
            var indexCosts = new List<IndexCost>();
            var zstdPair = false;
            var epochPairs = new HashSet<string>(StringComparer.Ordinal);
            var epochDedup = new Dictionary<string, KindThreeDedup>(StringComparer.Ordinal);
            IReadOnlyList<string> packDirs = [];
            if (TestData.UoPacksPath is { } packs)
            {
                packDirs = PackVersionDirs(packs);
                Log($"packs: {string.Join(", ", packDirs.Select(Path.GetFileName))} at level {level}");
                var plainRows = await DeltaBenchmark.RunChainAsync(packDirs, FormatRegistry.Empty, Plain, level,
                    Path.Combine(workRoot, "packs-plain"), ct);
                Log("packs plain done");
                var pluginRows = await DeltaBenchmark.RunChainAsync(packDirs, uoPack, UoPackFormat.Id, level,
                    Path.Combine(workRoot, "packs-plugin"), ct);
                Log("packs plugin done");
                packRows.AddRange(plainRows.Zip(pluginRows).SelectMany(x => new[] { x.First, x.Second }));

                var last = packDirs[^1];
                var name = Path.GetFileName(last);
                var plainRelease = await DeltaBenchmark.LoadAsync(Path.Combine(workRoot, "packs-plain"), name, ct);
                var pluginRelease = await DeltaBenchmark.LoadAsync(Path.Combine(workRoot, "packs-plugin"), name, ct);
                // Warm the OS cache first so both timings read from memory.
                await DeltaBenchmark.MeasureFirstIndexAsync(last, plainRelease, FormatRegistry.Empty, Plain, ct);
                indexCosts.Add(await DeltaBenchmark.MeasureFirstIndexAsync(last, plainRelease, FormatRegistry.Empty, Plain, ct));
                indexCosts.Add(await DeltaBenchmark.MeasureFirstIndexAsync(last, pluginRelease, uoPack, UoPackFormat.Id, ct));
                var (census, zstdVersions) = PackCensus(packDirs);
                // A consecutive pair with zstd-era (Kind 3) files on both sides measures frame-level reuse.
                zstdPair = zstdVersions.Zip(zstdVersions.Skip(1)).Any(x => x.First && x.Second);
                for (var i = 1; i < packDirs.Count; i++)
                    if (zstdVersions[i] && !zstdVersions[i - 1])
                    {
                        var key = $"{Path.GetFileName(packDirs[i - 1])} → {Path.GetFileName(packDirs[i])}";
                        epochPairs.Add(key);
                        var to = Path.GetFileName(packDirs[i]);
                        epochDedup[key] = DeltaBenchmark.MeasureKindThreeDedup(packDirs[i],
                            await DeltaBenchmark.LoadAsync(Path.Combine(workRoot, "packs-plain"), to, ct),
                            await DeltaBenchmark.LoadAsync(Path.Combine(workRoot, "packs-plugin"), to, ct));
                    }
                notes.Add(census);
                notes.Add(PackEraNote());
                notes.Add(LevelNote(level, plainRows));
            }

            var uopRows = new List<BenchmarkRow>();
            string uopNote;
            if (TestData.UoClientOldPath is { } oldClient && TestData.UoClientPath is { } client)
            {
                string[] dirs = [oldClient, client];
                string[] names = [RealUopOld, RealUop];
                uopRows.AddRange(Interleave(
                    await DeltaBenchmark.RunChainAsync(dirs, FormatRegistry.Empty, Plain, level, Path.Combine(workRoot, "uop-plain"), ct,
                        UopPresets.VanillaUo, names),
                    await DeltaBenchmark.RunChainAsync(dirs, uop, UopFormat.Id, level, Path.Combine(workRoot, "uop-plugin"), ct,
                        UopPresets.VanillaUo, names)));
                uopNote = $"Real pair: `PATCHSYNC_UO_CLIENT_OLD` ({RealUopOld}) → `PATCHSYNC_UO_CLIENT` ({RealUop}), managed preset vanilla-uo.";
                Log("uop real done");
            }
            else
            {
                uopNote = "**No real UOP pair.** Only one Ultima Online client was available (`PATCHSYNC_UO_CLIENT`; no " +
                          "`PATCHSYNC_UO_CLIENT_OLD`), so the real UOP rows are skipped. The rows below are **synthetic**: a pair " +
                          "of three `.uop` files from the T3 generator (`SyntheticUop`, 120 entries of 24 KiB each, 100 per block), " +
                          "where v2 rewrites two entries of the first file with different lengths and inserts one entry into the " +
                          "second. They show the container delta mechanism, not real-data savings.";
            }
            uopRows.AddRange(await SyntheticUopRowsAsync(workRoot, level, uop, ct));
            Log("uop synthetic done");

            IReadOnlyList<BenchmarkRow> uopEditRows = [];
            string? uopEditNote = null;
            if (TestData.UoClientPath is { } realClient)
            {
                (uopEditRows, uopEditNote) = await UopEditRowsAsync(realClient, workRoot, level, uop, ct);
                Log("uop real files, synthetic edits done");
            }

            var env = new BenchmarkEnvironment(DateTime.UtcNow,
                $"{RuntimeInformation.OSDescription} {RuntimeInformation.OSArchitecture}, .NET {Environment.Version}",
                Environment.ProcessorCount, level, GitCommit());
            BenchmarkReport.WriteMarkdown(reportPath, packRows, uopRows, env, notes, uopNote, indexCosts, zstdPair, epochPairs, epochDedup,
                uopEditRows, uopEditNote);
            Log($"report: {reportPath}");
            return new BenchmarkRun(reportPath, packDirs.Select(Path.GetFileName).ToArray()!, packRows, uopRows, uopEditRows);
        }
        finally
        {
            try { Directory.Delete(workRoot, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private static IEnumerable<BenchmarkRow> Interleave(IReadOnlyList<BenchmarkRow> plain, IReadOnlyList<BenchmarkRow> plugin) =>
        plain.Zip(plugin).SelectMany(x => new[] { x.First, x.Second });

    /// <summary>The <c>classic-*</c> folders sorted by numeric version, optionally filtered by <c>PATCHSYNC_BENCH_PACKS</c>.</summary>
    private static IReadOnlyList<string> PackVersionDirs(string root)
    {
        var only = Environment.GetEnvironmentVariable("PATCHSYNC_BENCH_PACKS")?
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var dirs = Directory.GetDirectories(root, "classic-*")
            .Where(d => only is null || only.Count == 0 || only.Contains(Path.GetFileName(d)))
            .Select(d => (Dir: d, Version: Version.TryParse(Path.GetFileName(d)["classic-".Length..], out var v) ? v : null))
            .Where(x => x.Version is not null)
            .OrderBy(x => x.Version)
            .Select(x => x.Dir)
            .ToArray();
        Assert.True(dirs.Length >= 2, $"need at least two classic-* versions under {root}");
        return dirs;
    }

    /// <summary>A synthetic UOP pair (three files; two entries rewritten, one inserted), plain vs uop-v1.</summary>
    private static async Task<IReadOnlyList<BenchmarkRow>> SyntheticUopRowsAsync(string workRoot, int level, FormatRegistry uop,
        CancellationToken ct)
    {
        var v1 = Path.Combine(workRoot, "src", "synthetic-uop-1");
        var v2 = Path.Combine(workRoot, "src", "synthetic-uop-2");
        var files = Enumerable.Range(0, 3).Select(i => SyntheticUop.RandomEntries(120, 24 * 1024, seed: 70 + i)).ToArray();
        WriteUop(v1, files);
        var changed = files.Select(f => f.ToList()).ToArray();
        var fresh = SyntheticUop.RandomEntries(3, 30 * 1024, seed: 99);
        changed[0][10] = changed[0][10] with { Stored = fresh[0].Stored };
        changed[0][50] = changed[0][50] with { Stored = fresh[1].Stored[..(20 * 1024)] };
        changed[1].Insert(5, fresh[2]);
        WriteUop(v2, changed);

        string[] dirs = [v1, v2];
        return await UopModesAsync(dirs, null, workRoot, "syn", level, uop, ct);
    }

    /// <summary>The rejected alternative of the I2 decision, measured beside uop-v1 for the record (never shipped).</summary>
    private static readonly UopUnitVariant UopAlternative = new(UopAlternativeMode, uncompressedEntriesAreUnits: false);

    /// <summary>Mode label of <see cref="UopAlternative"/>; <see cref="BenchmarkReport"/> leaves "alt:" modes out of criterion 5.</summary>
    private const string UopAlternativeMode = BenchmarkReport.AlternativePrefix + "uncompressed-entries-as-gaps";

    /// <summary>Plain, uop-v1 and the I2 alternative over one UOP version chain, interleaved per pair.</summary>
    private static async Task<IReadOnlyList<BenchmarkRow>> UopModesAsync(string[] dirs, string[]? names, string workRoot, string tag,
        int level, FormatRegistry uop, CancellationToken ct)
    {
        var plain = await DeltaBenchmark.RunChainAsync(dirs, FormatRegistry.Empty, Plain, level, Path.Combine(workRoot, tag + "-plain"),
            ct, UopPresets.VanillaUo, names);
        var plugin = await DeltaBenchmark.RunChainAsync(dirs, uop, UopFormat.Id, level, Path.Combine(workRoot, tag + "-plugin"), ct,
            UopPresets.VanillaUo, names);
        var alt = await DeltaBenchmark.RunChainAsync(dirs, FormatRegistry.Empty.Add(UopAlternative), UopAlternativeMode, level,
            Path.Combine(workRoot, tag + "-alt"), ct, UopPresets.VanillaUo, names);
        return plain.Zip(plugin, alt).SelectMany(x => new[] { x.First, x.Second, x.Third }).ToArray();
    }

    /// <summary>The real-file UOP containers the I2 pair is made from: small uncompressed entries, mixed sizes, and entries above MaxSize.</summary>
    private static readonly string[] UopEditFiles = ["artLegacyMUL.uop", "gumpartLegacyMUL.uop", "map2LegacyMUL.uop"];

    /// <summary>
    /// I2 (P6 final review): a pair made from real client files. v1 is a copy of the files; v2 applies seeded entry-level
    /// edits through <see cref="UopEditor"/> and rewrites each file. The client folder is only read.
    /// </summary>
    private static async Task<(IReadOnlyList<BenchmarkRow> Rows, string Note)> UopEditRowsAsync(string client, string workRoot,
        int level, FormatRegistry uop, CancellationToken ct)
    {
        var v1 = Path.Combine(workRoot, "src", "uop-edit-1");
        var v2 = Path.Combine(workRoot, "src", "uop-edit-2");
        Directory.CreateDirectory(v1);
        Directory.CreateDirectory(v2);
        var stats = new List<UopEditStats>();
        for (var i = 0; i < UopEditFiles.Length; i++)
        {
            var source = Path.Combine(client, UopEditFiles[i]);
            Assert.True(File.Exists(source), $"{source} is missing");
            File.Copy(source, Path.Combine(v1, UopEditFiles[i]));
            stats.Add(UopEditor.Edit(Path.Combine(v1, UopEditFiles[i]), Path.Combine(v2, UopEditFiles[i]), seed: 600 + i));
        }
        var rows = await UopModesAsync([v1, v2], null, workRoot, "uop-edit", level, uop, ct);

        var sb = new StringBuilder();
        sb.AppendLine("**Real files, synthetic edits** (not a real client upgrade). v1 is three `.uop` files copied from `PATCHSYNC_UO_CLIENT`; v2 is");
        sb.AppendLine("made by `UopEditor` (seeded): about 3% of entries get a span of their data replaced (same length), 0.5% grow by 10–50%,");
        sb.AppendLine("0.5% new entries are added, and each file is rewritten like a full-rewrite tool, so every byte after the first edit");
        sb.AppendLine("moves. All three files store their entries uncompressed. The `alt:` row is the I2 alternative (uncompressed entries");
        sb.AppendLine("as FastCDC gaps), measured for the decision and never shipped.");
        sb.AppendLine();
        sb.AppendLine("| File | Entries | Rewritten | Grown | Added |");
        sb.AppendLine("|---|---:|---:|---:|---:|");
        foreach (var s in stats)
            sb.AppendLine($"| {s.File} | {s.Entries:N0} | {s.Rewritten:N0} | {s.Grown:N0} | {s.Added:N0} |");
        return (rows, sb.ToString().TrimEnd());
    }

    private static void WriteUop(string dir, IReadOnlyList<List<SyntheticUopEntry>> files)
    {
        Directory.CreateDirectory(dir);
        for (var i = 0; i < files.Count; i++)
            File.WriteAllBytes(Path.Combine(dir, $"synthetic{i}LegacyMUL.uop"), SyntheticUop.Build(files[i], blockCapacity: 100, seed: i));
    }

    /// <summary>
    /// Per version: how many pack files are zstd-structured, Brotli, or opaque for another reason (a Markdown table), and
    /// whether the version has Kind 3 files.
    /// </summary>
    private static (string Table, bool[] HasKind3) PackCensus(IReadOnlyList<string> dirs)
    {
        var hasKind3 = new bool[dirs.Count];
        var v = 0;
        var sb = new StringBuilder();
        sb.AppendLine("Codec era of each pack version (pack files only, by `UoPackFormat.Analyze`):");
        sb.AppendLine();
        sb.AppendLine("| Version | Pack files | Kind 3 (zstd frames) | Record stores (structured) | Kind 1/2 (Brotli) | Stores with Brotli records | Other opaque |");
        sb.AppendLine("|---|---:|---:|---:|---:|---:|---:|");
        foreach (var dir in dirs)
        {
            int total = 0, kind3 = 0, stores = 0, brotli = 0, brotliStores = 0, other = 0;
            foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            {
                using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.RandomAccess);
                var head = new byte[PackFileHeader.Size];
                if (fs.ReadAtLeast(head, head.Length, throwOnEndOfStream: false) < head.Length
                    || !PackFileHeader.TryRead(head, out var h) || !PackMagic.IsKnown(h.Magic)) continue;
                total++;
                var a = UoPackFormat.Analyze(fs);
                switch (a.Kind)
                {
                    case UoPackLayoutKind.ChunkedZstd: kind3++; break;
                    case UoPackLayoutKind.RecordStore: stores++; break;
                    default:
                        if (h.Kind is PackFileHeader.KindBrotli or PackFileHeader.KindChunkedBrotli) brotli++;
                        else if (a.OpaqueReason?.Contains(RecordStoreTable.BrotliRecordReason, StringComparison.Ordinal) == true) brotliStores++;
                        else other++;
                        break;
                }
            }
            hasKind3[v++] = kind3 > 0;
            sb.AppendLine($"| {Path.GetFileName(dir)} | {total:N0} | {kind3:N0} | {stores:N0} | {brotli:N0} | {brotliStores:N0} | {other:N0} |");
        }
        return (sb.ToString().TrimEnd(), hasKind3);
    }

    private static string PackEraNote() =>
        "**What the pack rows can and cannot show.** Only versions whose pages are Kind 3 are zstd-era packs (in uo-packs, " +
        "classic-1.6 alone; classic-1.0 to 1.5 are Brotli: Kind 2 pages and regions, and record stores holding codec-1 " +
        "records). The plugin detects only structured files, so Brotli-era pages and regions are built as plain files and a " +
        "Brotli record store tiles opaque, so the plugin row equals the plain row there. Raw (codec 0) record payloads are " +
        "never units in any era: they are chunked content-defined like plain data. Every real pack pair is therefore Brotli→Brotli (plugin = " +
        "plain) or 1.5→1.6, a **format epoch** (D8: Brotli→zstd is a full download of the changed files; no client-side " +
        "recompression). No real pair measures frame-level reuse between two zstd packs.";

    private static string LevelNote(int level, IReadOnlyList<BenchmarkRow> plainRows)
    {
        var sb = new StringBuilder();
        sb.Append($"All builds use zstd level {level}; plain and plugin are compared at the same level, so the plugin/plain " +
                  "ratio is a like-for-like comparison.");
        if (plainRows.FirstOrDefault(r => r.From == "classic-1.2" && r.To == "classic-1.3") is { } r)
            sb.Append($" Cross-check: the plain classic-1.2 → classic-1.3 wire size is {r.WireBytes / 1e6:N1} MB, against the 85 MB " +
                      "whole-install delta in design.md (whole-install matching), an earlier FastCDC chunk-index measurement of the same upgrade (not this " +
                      "pipeline: no bundle compression or range overhead" +
                      (level == 19 ? ")." : $"; this run is at level {level}, not 19)."));
        return sb.ToString();
    }

    private static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "PatchSync.sln"))) return dir.FullName;
        throw new InvalidOperationException("PatchSync.sln not found above the test binaries; set PATCHSYNC_BENCH_REPORT.");
    }

    private static string? GitCommit()
    {
        try
        {
            using var git = Process.Start(new ProcessStartInfo("git", "rev-parse --short HEAD")
            {
                WorkingDirectory = RepoRoot(),
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            });
            if (git is null) return null;
            var sha = git.StandardOutput.ReadToEnd().Trim();
            git.WaitForExit();
            return git.ExitCode == 0 && sha.Length > 0 ? sha : null;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    private static void Log(string message) =>
        Console.Error.WriteLine($"[bench {DateTime.Now:HH:mm:ss}] {message}");
}
