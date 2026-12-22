using System.Diagnostics;
using PatchSync.Common.Chunking;
using PatchSync.Common.Manifest;
using PatchSync.Common.Release;
using PatchSync.Formats.UoPack;
using PatchSync.SDK.Fetch;
using PatchSync.SDK.Formats;
using PatchSync.SDK.Index;
using PatchSync.SDK.Install;
using PatchSync.SDK.Planning;
using PatchSync.SDK.Release;
using PatchSync.SDK.Staging;
using PatchSync.SDK.Storage;

namespace PatchSync.Tests.Benchmarks;

/// <summary>
/// One measured upgrade <paramref name="From"/> → <paramref name="To"/> in one <paramref name="Mode"/>.
/// </summary>
/// <param name="Mode"><c>"plain"</c>, <c>"uopack-v1"</c> or <c>"uop-v1"</c>.</param>
/// <param name="ShippedBytes">Σ sizes of the files the new release lists (its full download).</param>
/// <param name="ChangedFileBytes">File-level baseline: Σ sizes of new files whose SHA-256 changed or that are new.</param>
/// <param name="WireBytes">Bundle bytes the patch downloads (<see cref="PlanSummary.WireBytes"/>, single-range host).</param>
/// <param name="RequestCount">HTTP range requests of the patch.</param>
/// <param name="BytesFromLocal">Bytes copied from the old install.</param>
/// <param name="ChunkTableBytes">Size of the new release's <c>chunks.bin</c>.</param>
/// <param name="ChunkCount">Chunk records in the new release.</param>
/// <param name="BuildTime">Time to build the new release.</param>
/// <param name="PlanTime">Time to index the old install with an empty cache (the first-index cost) plus planning.</param>
/// <param name="Units">D9 diagnostics (UoPack plugin runs only).</param>
public sealed record BenchmarkRow(
    string From, string To, string Mode, long ShippedBytes, long ChangedFileBytes, long WireBytes, int RequestCount,
    long BytesFromLocal, long ChunkTableBytes, int ChunkCount, TimeSpan BuildTime, TimeSpan PlanTime, UnitDiff? Units);

/// <summary>
/// In-release dedup of a version's Kind 3 files (pack frames), plain vs plugin build: chunk references, and the unique
/// chunk bytes they need. <c>Bytes − UniqueBytes</c> is what chunk-level dedup within these files saves.
/// </summary>
public sealed record KindThreeDedup(int Files, long Bytes, int PlainChunks, long PlainUniqueBytes, int PluginChunks, long PluginUniqueBytes);

/// <summary>Indexing one install from scratch (empty cache): what a player's first patch with this client costs.</summary>
public sealed record IndexCost(string Version, string Mode, int Files, long Bytes, TimeSpan Time);

/// <summary>
/// P6 T7 (decision j): builds a chain of version directories as releases and measures each upgrade by its patch
/// <b>plan</b> (P4 decision f: the estimate is the plan itself), indexing the previous version's directory read-only.
/// </summary>
public static class DeltaBenchmark
{
    /// <summary>Chunk sizes of every benchmark build: the builder's and the CLI's default.</summary>
    public static ChunkingOptions Chunking => ChunkingOptions.LargeFiles;

    /// <summary>Where <see cref="RunChainAsync"/> writes its releases (<c>versions/&lt;dir name&gt;/</c>), a CDN root.</summary>
    public static string CdnRoot(string workDir) => Path.Combine(workDir, "cdn");

    public static string VersionPrefix(string version) => ReleaseLayout.VersionPrefix(version);

    /// <summary>
    /// Builds each of <paramref name="versionDirs"/> once (version = the directory name; each build gets the previous
    /// manifest, so tombstones are real), then for each consecutive pair indexes the old directory read-only with an
    /// empty, never-saved <see cref="ChunkCache"/> and state <c>ManagedFiles</c> = the old release's listed paths, and
    /// plans the new release with a single-range host. With the UoPack plugin registered, each row carries the D9
    /// <see cref="UnitDiagnostics"/>.
    /// </summary>
    /// <param name="managed">The releases' managed set; <see cref="ManagedSet.Exact"/> (the uo-pack preset) when null.</param>
    /// <param name="versionNames">Version names (and row labels) per directory; the directory names when null.</param>
    public static async Task<IReadOnlyList<BenchmarkRow>> RunChainAsync(
        IReadOnlyList<string> versionDirs, FormatRegistry formats, string mode, int compressionLevel, string workDir,
        CancellationToken ct, ManagedSet? managed = null, IReadOnlyList<string>? versionNames = null)
    {
        ArgumentNullException.ThrowIfNull(versionDirs);
        ArgumentNullException.ThrowIfNull(formats);
        versionNames ??= versionDirs.Select(d => Path.GetFileName(Path.TrimEndingDirectorySeparator(d))).ToArray();
        if (versionNames.Count != versionDirs.Count) throw new ArgumentException("One name per directory.", nameof(versionNames));
        var cdn = CdnRoot(workDir);
        var storage = new LocalStorageProvider(cdn);
        var builder = new ReleaseBuilder(new FastCDCChunker(), formats);
        var rows = new List<BenchmarkRow>();
        LoadedRelease? previous = null;
        string? previousDir = null;

        for (var v = 0; v < versionDirs.Count; v++)
        {
            var dir = versionDirs[v];
            var version = versionNames[v];
            var output = Path.Combine(cdn, "versions", version);
            if (Directory.Exists(output)) Directory.Delete(output, recursive: true);

            var sw = Stopwatch.StartNew();
            await builder.BuildAsync(dir, output, version, new ReleaseBuildOptions
            {
                Chunking = Chunking,
                CompressionLevel = compressionLevel,
                Managed = managed ?? ManagedSet.Exact,
                PreviousManifest = previous?.Manifest,
                BuildDate = new DateTime(2026, 12, 7, 0, 0, 0, DateTimeKind.Utc),
            }, null, ct).ConfigureAwait(false);
            var buildTime = sw.Elapsed;
            var release = await ManifestLoader.LoadAsync(storage, VersionPrefix(version), version, UnsignedManifestVerifier.Instance, ct)
                .ConfigureAwait(false);

            if (previous is not null)
            {
                sw.Restart();
                var (plan, _) = await PlanAsync(previousDir!, previous, release, formats, ct).ConfigureAwait(false);
                var planTime = sw.Elapsed;
                var listed = Listed(release).ToArray();
                var units = formats.TryGet(UoPackFormat.Id, out _)
                    ? UnitDiagnostics.Compare(previousDir!, dir, listed.Select(f => f.Path).ToArray())
                    : null;
                rows.Add(new BenchmarkRow(versionNames[v - 1], version, mode,
                    ShippedBytes: listed.Sum(f => f.Size),
                    ChangedFileBytes: ChangedFileBytes(previous.Manifest, release.Manifest),
                    plan.Summary.WireBytes, plan.Summary.RequestCount, plan.Summary.BytesFromLocal,
                    release.Manifest.ChunkTable.Size, release.Chunks.Chunks.Count, buildTime, planTime, units));
            }
            previous = release;
            previousDir = dir;
        }
        return rows;
    }

    /// <summary>
    /// Indexes <paramref name="installDir"/> as an install of <paramref name="release"/> (state: all of its listed files
    /// managed, with their hashes as bases) from an empty cache, and times it.
    /// </summary>
    public static async Task<IndexCost> MeasureFirstIndexAsync(string installDir, LoadedRelease release, FormatRegistry formats,
        string mode, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var index = await IndexAsync(installDir, StateAfter(release), release, formats, ct).ConfigureAwait(false);
        return new IndexCost(release.Manifest.Version, mode, index.Files.Count, index.Files.Sum(f => f.Size), sw.Elapsed);
    }

    /// <summary>Loads release <paramref name="version"/> built by <see cref="RunChainAsync"/> under <paramref name="workDir"/>.</summary>
    public static async Task<LoadedRelease> LoadAsync(string workDir, string version, CancellationToken ct)
    {
        var storage = new LocalStorageProvider(CdnRoot(workDir));
        return await ManifestLoader.LoadAsync(storage, VersionPrefix(version), version, UnsignedManifestVerifier.Instance, ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// <see cref="KindThreeDedup"/> over the files of <paramref name="versionDir"/> whose FileHeader is Kind 3, from the
    /// plain and plugin releases of that version.
    /// </summary>
    public static KindThreeDedup MeasureKindThreeDedup(string versionDir, LoadedRelease plain, LoadedRelease plugin)
    {
        var kind3 = Listed(plugin).Where(f => IsKind3(ManifestPath.Resolve(versionDir, f.Path))).Select(f => f.Path)
            .ToHashSet(StringComparer.Ordinal);
        var (plainChunks, plainUnique, bytes) = Dedup(plain, kind3);
        var (pluginChunks, pluginUnique, _) = Dedup(plugin, kind3);
        return new KindThreeDedup(kind3.Count, bytes, plainChunks, plainUnique, pluginChunks, pluginUnique);
    }

    private static (int Chunks, long UniqueBytes, long Bytes) Dedup(LoadedRelease release, IReadOnlySet<string> paths)
    {
        var refs = 0;
        long bytes = 0;
        var unique = new HashSet<int>();
        for (var i = 0; i < release.Manifest.Files.Count; i++)
        {
            if (!paths.Contains(release.Manifest.Files[i].Path)) continue;
            foreach (var c in release.Chunks.GetFileChunks(i))
            {
                refs++;
                bytes += release.Chunks.Chunks[c].Length;
                unique.Add(c);
            }
        }
        return (refs, unique.Sum(c => (long)release.Chunks.Chunks[c].Length), bytes);
    }

    private static bool IsKind3(string full)
    {
        Span<byte> head = stackalloc byte[PackFileHeader.Size];
        using var fs = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read, 1);
        return fs.ReadAtLeast(head, head.Length, throwOnEndOfStream: false) == head.Length
               && PackFileHeader.TryRead(head, out var h) && PackMagic.IsKnown(h.Magic) && h.Kind == PackFileHeader.KindChunkedZstd;
    }

    private static IEnumerable<ReleaseFile> Listed(LoadedRelease release) =>
        release.Manifest.Files.Where(f => f.Strategy != UpdateStrategy.Delete);

    /// <summary>The install state a clean patch to <paramref name="release"/> leaves behind.</summary>
    private static InstallState StateAfter(LoadedRelease release) => new()
    {
        Version = release.Manifest.Version,
        ManifestSha256 = release.ManifestSha256,
        ManagedFiles = Listed(release).Select(f => f.Path).ToArray(),
        OriginalHashes = Listed(release).ToDictionary(f => f.Path, f => f.Sha256, StringComparer.OrdinalIgnoreCase),
    };

    private static async Task<(PatchPlan Plan, LocalChunkIndex Index)> PlanAsync(string oldDir, LoadedRelease oldRelease,
        LoadedRelease newRelease, FormatRegistry formats, CancellationToken ct)
    {
        var state = StateAfter(oldRelease);
        var index = await IndexAsync(oldDir, state, newRelease, formats, ct).ConfigureAwait(false);
        var plan = PatchPlanner.Plan(newRelease, index, StagingSnapshot.Empty, state,
            new PlannerOptions { Fetch = new FetchPlannerOptions { MultiRange = false } });
        return (plan, index);
    }

    /// <summary>The engine's index (P6 decision i) of <paramref name="installDir"/> for <paramref name="target"/>; reads only.</summary>
    private static Task<LocalChunkIndex> IndexAsync(string installDir, InstallState state, LoadedRelease target,
        FormatRegistry formats, CancellationToken ct)
    {
        var chunking = target.Manifest.Chunking;
        var sources = IndexScope.ComputeSources(target.Manifest, ManagedScope.Create(target.Manifest), state);
        return LocalChunkIndex.BuildAsync(installDir, sources, chunking, new FastCDCChunker(), formats,
            ChunkCache.CreateEmpty(chunking), Environment.ProcessorCount, null, ct);
    }

    private static long ChangedFileBytes(ReleaseManifest old, ReleaseManifest next)
    {
        var before = old.Files.Where(f => f.Strategy != UpdateStrategy.Delete)
            .ToDictionary(f => f.Path, f => f.Sha256, StringComparer.Ordinal);
        return next.Files.Where(f => f.Strategy != UpdateStrategy.Delete)
            .Where(f => !before.TryGetValue(f.Path, out var sha) || !string.Equals(sha, f.Sha256, StringComparison.OrdinalIgnoreCase))
            .Sum(f => f.Size);
    }
}
