using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using ChunkFerry.Formats.Uop;
using ChunkFerry.Formats.UoPack;
using ChunkFerry.SDK.Formats;
using ChunkFerry.Tests.Formats.Uop;

namespace ChunkFerry.Tests.Benchmarks;

/// <summary>
/// The delta benchmark over real data (manual), writing <c>docs/contributing/benchmarks.md</c>.
/// Skipped unless <c>CHUNKFERRY_BENCH=1</c> (it takes minutes to hours).
/// </summary>
/// <remarks>
/// Environment: <c>CHUNKFERRY_UO_PACKS</c> (root of the <c>classic-*</c> version folders; by default the current-format
/// ones in <see cref="TestData.CurrentPackVersions"/>), <c>CHUNKFERRY_BENCH_PACKS</c> (optional comma-separated folder
/// names to use instead), <c>CHUNKFERRY_BENCH_LEVEL</c>
/// (zstd level, default 19), <c>CHUNKFERRY_BENCH_REPORT</c> (default <c>docs/contributing/benchmarks.md</c> next to
/// <c>ChunkFerry.sln</c>), <c>CHUNKFERRY_BENCH_WORK</c> (scratch folder for the built releases, default a temp folder),
/// <c>CHUNKFERRY_UO_CLIENT_OLD</c> + <c>CHUNKFERRY_UO_CLIENT</c> (a real UOP pair). The source folders are only read.
/// Both tests share one run, which writes the whole report.
/// </remarks>
public sealed class FormatBenchmarkTests
{
    private const string Plain = "plain";
    private static readonly Lazy<Task<BenchmarkRun>> Run = new(RunAsync);

    private static bool Enabled => Environment.GetEnvironmentVariable("CHUNKFERRY_BENCH") == "1";

    [Fact]
    public async Task UoPacks_WritesReport()
    {
        Assert.SkipUnless(Enabled, "CHUNKFERRY_BENCH is not 1");
        Assert.SkipWhen(TestData.UoPacksPath is null, "CHUNKFERRY_UO_PACKS not set");
        var run = await Run.Value;

        Assert.NotEmpty(run.PackRows);
        AssertOneRowPerPairAndMode(run, run.PackRows, [Plain, UoPackFormat.Id], run.PackVersions.Count - 1);
    }

    [Fact]
    public async Task UopClient_AppendsRows()
    {
        Assert.SkipUnless(Enabled, "CHUNKFERRY_BENCH is not 1");
        Assert.SkipWhen(TestData.UoClientPath is null || TestData.UoClientOldPath is null,
            "CHUNKFERRY_UO_CLIENT and CHUNKFERRY_UO_CLIENT_OLD are needed for a real UOP pair");
        var run = await Run.Value;

        AssertOneRowPerPairAndMode(run, run.UopRows.Where(r => r.From == RealUopOld).ToArray(), [Plain, UopFormat.Id], 1);
    }

    [Fact]
    public async Task UopRealFilesSyntheticEdits_WritesRows()
    {
        Assert.SkipUnless(Enabled, "CHUNKFERRY_BENCH is not 1");
        Assert.SkipWhen(TestData.UoClientPath is null, "CHUNKFERRY_UO_CLIENT not set");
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

    private const string RealUopOld = "uo-client-old";
    private const string RealUop = "uo-client";

    private sealed record BenchmarkRun(string ReportPath, IReadOnlyList<string> PackVersions, IReadOnlyList<BenchmarkRow> PackRows,
        IReadOnlyList<BenchmarkRow> UopRows, IReadOnlyList<BenchmarkRow> UopEditRows);

    private static async Task<BenchmarkRun> RunAsync()
    {
        var ct = CancellationToken.None;
        var level = int.TryParse(Environment.GetEnvironmentVariable("CHUNKFERRY_BENCH_LEVEL"), NumberStyles.Integer,
            CultureInfo.InvariantCulture, out var l) ? l : 19;
        var reportPath = Environment.GetEnvironmentVariable("CHUNKFERRY_BENCH_REPORT") is { Length: > 0 } p
            ? Path.GetFullPath(p)
            : Path.Combine(RepoRoot(), "docs", "contributing", "benchmarks.md");
        // A new folder of this run's own, inside CHUNKFERRY_BENCH_WORK or the temp folder; only it is deleted afterwards,
        // never the user's folder or anything else in it.
        var workParent = Environment.GetEnvironmentVariable("CHUNKFERRY_BENCH_WORK") is { Length: > 0 } w
            ? Path.GetFullPath(w)
            : Path.GetTempPath();
        var workRoot = Path.Combine(workParent, "cfbench-run-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workRoot);
        var uoPack = FormatRegistry.Empty.Add(new UoPackFormat());
        var uop = FormatRegistry.Empty.Add(new UopFormat());

        try
        {
            var notes = new List<string>();
            var packRows = new List<BenchmarkRow>();
            var indexCosts = new List<IndexCost>();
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
                notes.Add(LevelNote(level));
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
                uopNote = $"Real pair: `CHUNKFERRY_UO_CLIENT_OLD` ({RealUopOld}) → `CHUNKFERRY_UO_CLIENT` ({RealUop}), managed preset vanilla-uo.";
                Log("uop real done");
            }
            else
            {
                uopNote = "**No real UOP pair.** Only one Ultima Online client was available (`CHUNKFERRY_UO_CLIENT`; no " +
                          "`CHUNKFERRY_UO_CLIENT_OLD`), so the real UOP rows are skipped. The rows below are **synthetic**: a pair " +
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
            BenchmarkReport.WriteMarkdown(reportPath, packRows, uopRows, env, notes, uopNote, indexCosts, uopEditRows, uopEditNote);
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

    /// <summary>
    /// The pack folders sorted by numeric version: <c>CHUNKFERRY_BENCH_PACKS</c> when set, else
    /// <see cref="TestData.CurrentPackVersions"/>.
    /// </summary>
    private static IReadOnlyList<string> PackVersionDirs(string root)
    {
        var only = Environment.GetEnvironmentVariable("CHUNKFERRY_BENCH_PACKS")?
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (only is null || only.Count == 0) only = TestData.CurrentPackVersions.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var dirs = Directory.GetDirectories(root, "classic-*")
            .Where(d => only.Contains(Path.GetFileName(d)))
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

    /// <summary>An alternative UOP tiling, measured beside uop-v1 for comparison (never shipped).</summary>
    private static readonly UopUnitVariant UopAlternative = new(UopAlternativeMode, uncompressedEntriesAreUnits: false);

    /// <summary>Mode label of <see cref="UopAlternative"/>; <see cref="BenchmarkReport"/> leaves "alt:" modes out of criterion 5.</summary>
    private const string UopAlternativeMode = BenchmarkReport.AlternativePrefix + "uncompressed-entries-as-gaps";

    /// <summary>Plain, uop-v1 and the alternative over one UOP version chain, interleaved per pair.</summary>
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

    /// <summary>The real-file UOP containers the real-file pair is made from: small uncompressed entries, mixed sizes, and entries above MaxSize.</summary>
    private static readonly string[] UopEditFiles = ["artLegacyMUL.uop", "gumpartLegacyMUL.uop", "map2LegacyMUL.uop"];

    /// <summary>
    /// A pair made from real client files. v1 is a copy of the files; v2 applies seeded entry-level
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
        sb.AppendLine("**Real files, synthetic edits** (not a real client upgrade). v1 is three `.uop` files copied from `CHUNKFERRY_UO_CLIENT`; v2 is");
        sb.AppendLine("made by `UopEditor` (seeded): about 3% of entries get a span of their data replaced (same length), 0.5% grow by 10–50%,");
        sb.AppendLine("0.5% new entries are added, and each file is rewritten like a full-rewrite tool, so every byte after the first edit");
        sb.AppendLine("moves. All three files store their entries uncompressed. The `alt:` row is an alternative tiling (uncompressed entries");
        sb.AppendLine("as FastCDC gaps), measured for comparison and never shipped.");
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

    private static string LevelNote(int level) =>
        $"All builds use zstd level {level}; plain and plugin are compared at the same level, so the plugin/plain ratio is a " +
        "like-for-like comparison.";

    private static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "ChunkFerry.sln"))) return dir.FullName;
        throw new InvalidOperationException("ChunkFerry.sln not found above the test binaries; set CHUNKFERRY_BENCH_REPORT.");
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
