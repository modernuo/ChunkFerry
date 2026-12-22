using System.Security.Cryptography;
using PatchSync.Common.Manifest;
using PatchSync.Common.Release;
using PatchSync.Formats.Uop;
using PatchSync.SDK.Client;
using PatchSync.SDK.Engine;
using PatchSync.SDK.Fetch;
using PatchSync.SDK.Index;
using PatchSync.SDK.Staging;
using PatchSync.SDK.Install;
using PatchSync.SDK.Planning;
using PatchSync.SDK.Release;
using PatchSync.Tests.Infrastructure;

namespace PatchSync.Tests.Engine;

/// <summary>
/// Criterion 4 (plan decision g): repair restores every managed file to the manifest state and leaves unmanaged files
/// (overrides, player config) byte-identical. Unmanaged sentinels are held open exclusively while repair runs (decision i).
/// </summary>
public sealed class RepairTests : IDisposable
{
    private const string A = "art.uop";
    private const string B = "Data/map0.mul";
    private const string C = "Data/sound.mul";
    private const string D = "gumps.uop";
    private static readonly string[] Healthy = ["hues.mul", "Data/tiles.mul"];

    private readonly ReleaseFixture _fx = new();

    // An hour ahead: cache entries written at install are not racy, so a patch trusts them (decision g's contrast).
    private readonly ManualTimeProvider _time = new(DateTimeOffset.UtcNow.AddHours(1));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private string Install => Path.Combine(_fx.Tree.Root, "install");
    private string Outside => Path.Combine(_fx.Tree.Root, "outside");
    private static string Full(string root, string relative) => Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
    private string Full(string relative) => Full(Install, relative);

    public RepairTests()
    {
        Directory.CreateDirectory(Install);
        Directory.CreateDirectory(Outside);
    }

    public void Dispose() => _fx.Dispose();

    private PatchSyncClient Client(IPatchFaultHook? hook = null) => new(_fx.Storage,
        new PatchClientOptions
        {
            RequireSignature = false,
            ManifestVerifier = UnsignedManifestVerifier.Instance,
            Retry = EngineScenario.NoDelayRetry,
            MaxConcurrency = 2,
        },
        new PatchEngineOptions
        {
            MaxConcurrency = 2,
            Fetch = new ChunkFetcherOptions { Retry = EngineScenario.NoDelayRetry },
            FreeSpaceProbe = _ => long.MaxValue,
            FaultHook = hook,
            Time = _time,
            StagingCheckpointBytes = 4096, // checkpoint often so an interruption leaves verified slots behind
        });

    private Task<LoadedRelease> Load(PatchSyncClient client, string version) =>
        client.GetReleaseAsync(version, ReleaseFixture.Prefix(version), Ct);

    private Task<ReleaseBuildResult> Build(string version, ManagedSet? managed = null, ReleaseManifest? previous = null,
        IReadOnlyList<(string, UpdateStrategy)>? overrides = null) =>
        _fx.BuildAsync(version, managed: managed ?? UopPresets.VanillaUo, previous: previous, strategyOverrides: overrides);

    /// <summary>A–D plus two files that stay healthy, built as 1.0.0 (vanilla preset), installed, then loaded.</summary>
    private async Task<(PatchSyncClient Client, LoadedRelease Release)> InstallVanillaAsync(
        IReadOnlyList<(string, UpdateStrategy)>? overrides = null, IPatchFaultHook? hook = null)
    {
        _fx.Tree.Add(A, TestTrees.Random(40_000, 1));
        _fx.Tree.Add(B, TestTrees.Random(30_000, 2));
        _fx.Tree.Add(C, TestTrees.Random(10_000, 3));
        _fx.Tree.Add(D, TestTrees.Random(20_000, 4));
        _fx.Tree.Add(Healthy[0], TestTrees.Random(8_000, 5));
        _fx.Tree.Add(Healthy[1], TestTrees.Random(15_000, 6));
        await Build("1.0.0", overrides: overrides);
        var client = Client(hook);
        var release = await Load(client, "1.0.0");
        await Client().PatchAsync(Install, release, ct: Ct);
        return (client, release);
    }

    private static void FlipByteKeepMtime(string path, long offset)
    {
        var mtime = File.GetLastWriteTimeUtc(path);
        using (var fs = new FileStream(path, FileMode.Open, FileAccess.ReadWrite))
        {
            fs.Position = offset;
            var b = fs.ReadByte();
            fs.Position = offset;
            fs.WriteByte((byte)(b ^ 0x5A));
        }
        File.SetLastWriteTimeUtc(path, mtime);
    }

    private void Damage()
    {
        using (var fs = new FileStream(Full(A), FileMode.Open, FileAccess.Write)) fs.SetLength(fs.Length / 2);
        FlipByteKeepMtime(Full(B), 12_345);
        File.Delete(Full(C));
        File.WriteAllBytes(Full(D), TestTrees.Random(20_000, 99));
    }

    private static string Sha(string path) => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));

    private static void AssertMatchesManifest(string root, LoadedRelease release)
    {
        foreach (var file in release.Manifest.Files.Where(f => f.Strategy != UpdateStrategy.Delete))
            Assert.Equal(file.Sha256, Sha(Full(root, file.Path)), ignoreCase: true);
    }

    /// <summary>Bytes and last write time of every install file outside <c>.patchsync/</c>.</summary>
    private static Dictionary<string, (byte[] Bytes, DateTime Mtime)> Snapshot(string root) =>
        Directory.GetFiles(root, "*", SearchOption.AllDirectories)
            .Where(p => !Path.GetRelativePath(root, p).Replace('\\', '/')
                .StartsWith(InstallLayout.StateDirectory + "/", StringComparison.Ordinal))
            .ToDictionary(p => p, p => (File.ReadAllBytes(p), File.GetLastWriteTimeUtc(p)));

    private static void AssertSameSnapshot(Dictionary<string, (byte[] Bytes, DateTime Mtime)> before, string root)
    {
        var after = Snapshot(root);
        Assert.Equal(before.Keys.Order(), after.Keys.Order());
        foreach (var (path, (bytes, mtime)) in before)
        {
            Assert.True(bytes.AsSpan().SequenceEqual(after[path].Bytes), $"{path} was written");
            Assert.Equal(mtime, after[path].Mtime);
        }
    }

    private static int IndexOf(LoadedRelease release, string path)
    {
        for (int i = 0; i < release.Manifest.Files.Count; i++)
            if (release.Manifest.Files[i].Path == path) return i;
        throw new ArgumentException(path);
    }

    [Fact]
    public async Task Repair_RestoresDamagedManaged_LeavesUnmanagedByteIdentical()
    {
        var (client, release) = await InstallVanillaAsync();
        var sentinels = SentinelTree.Create(Install, Outside);
        var healthyMtimes = Healthy.ToDictionary(p => p, p => File.GetLastWriteTimeUtc(Full(p)));
        Damage();

        RepairResult result;
        using (sentinels.LockAll())
            result = await client.RepairAsync(Install, release, ct: Ct);

        AssertMatchesManifest(Install, release);
        Assert.Equal(new[] { A, B, C, D }.Order(), result.Repaired.Order());
        Assert.Empty(result.Kept);
        Assert.Empty(result.Deleted);
        Assert.Equal(release.Manifest.Files.Count, result.FilesVerified);
        sentinels.AssertUnchanged();
        foreach (var (path, mtime) in healthyMtimes)
            Assert.Equal(mtime, File.GetLastWriteTimeUtc(Full(path)));

        var allowed = new HashSet<int>();
        foreach (var path in new[] { A, B, C, D })
            foreach (var chunk in release.Chunks.GetFileChunks(IndexOf(release, path)))
                allowed.Add(chunk);
        Assert.NotEmpty(result.Patch.FetchedChunks);
        Assert.All(result.Patch.FetchedChunks, c => Assert.Contains(c, allowed));
    }

    [Fact]
    public async Task Patch_TrustsCache_Repair_DetectsSameSizeSameMtimeCorruption()
    {
        var (client, release) = await InstallVanillaAsync();
        FlipByteKeepMtime(Full(B), 12_345);

        var patch = await client.PatchAsync(Install, release, ct: Ct);
        Assert.Equal(0, patch.Summary.FilesToUpdate);
        Assert.NotEqual(release.Manifest.Files.Single(f => f.Path == B).Sha256, Sha(Full(B)));

        var result = await client.RepairAsync(Install, release, ct: Ct);

        Assert.Equal([B], result.Repaired);
        AssertMatchesManifest(Install, release);
        // The rebuilt cache is saved and trusted again: a following patch finds nothing to do.
        Assert.Equal(0, (await client.PatchAsync(Install, release, ct: Ct)).Summary.FilesToUpdate);
    }

    [Fact]
    public async Task Repair_ModifiedUpdateIfNotModified_KeptByDefault_RestoredWithOption()
    {
        const string ini = "options.ini";
        _fx.Tree.Add(ini, TestTrees.Random(3_000, 10));
        var (client, release) = await InstallVanillaAsync([(ini, UpdateStrategy.UpdateIfNotModified)]);
        var edited = TestTrees.Random(3_100, 11);
        File.WriteAllBytes(Full(ini), edited);

        var kept = await client.RepairAsync(Install, release, ct: Ct);

        Assert.Equal([ini], kept.Kept);
        Assert.Empty(kept.Repaired);
        Assert.Equal(FileDecision.SkipLocallyModified, kept.Patch.Decisions[ini]);
        Assert.DoesNotContain(kept.Patch.Warnings, w => w.Code == PatchWarningCodes.NoBaseHash); // the base is known
        Assert.Equal(edited, File.ReadAllBytes(Full(ini)));

        var restored = await client.RepairAsync(Install, release, new RepairOptions { RestoreModified = true }, ct: Ct);

        Assert.Equal([ini], restored.Repaired);
        Assert.Empty(restored.Kept);
        AssertMatchesManifest(Install, release);
    }

    [Fact]
    public async Task Repair_ModifiedUpdateIfNotModified_UnknownBase_KeptWithWarning_RestoredWithOption()
    {
        const string ini = "options.ini";
        _fx.Tree.Add(ini, TestTrees.Random(3_000, 10));
        var (client, release) = await InstallVanillaAsync([(ini, UpdateStrategy.UpdateIfNotModified)]);
        Assert.Null(release.Manifest.Files.Single(f => f.Path == ini).BaseHash);
        File.Delete(InstallLayout.StatePath(Install)); // no recorded base either
        var edited = TestTrees.Random(3_100, 11);
        File.WriteAllBytes(Full(ini), edited);

        var kept = await client.RepairAsync(Install, release, ct: Ct);

        Assert.Equal([ini], kept.Kept);
        Assert.Contains(kept.Patch.Warnings, w => w.Path == ini && w.Code == PatchWarningCodes.NoBaseHash);
        Assert.Equal(edited, File.ReadAllBytes(Full(ini)));

        // An explicit restore overwrites it even though its provenance is unknown: that is what the player asked for.
        var restored = await client.RepairAsync(Install, release, new RepairOptions { RestoreModified = true }, ct: Ct);

        Assert.Equal([ini], restored.Repaired);
        AssertMatchesManifest(Install, release);
    }

    [Fact]
    public async Task Repair_CreateOnly_ExistingKept_MissingRestored()
    {
        const string user = "user.ini";
        _fx.Tree.Add(user, TestTrees.Random(2_000, 20));
        var (client, release) = await InstallVanillaAsync([(user, UpdateStrategy.CreateOnly)]);
        var edited = TestTrees.Random(2_500, 21);
        File.WriteAllBytes(Full(user), edited);

        // Kept even with RestoreModified: CreateOnly content is the player's once created (F24).
        var kept = await client.RepairAsync(Install, release, new RepairOptions { RestoreModified = true }, ct: Ct);

        Assert.Equal([user], kept.Kept);
        Assert.Empty(kept.Repaired);
        Assert.Equal(FileDecision.SkipCreateOnly, kept.Patch.Decisions[user]);
        Assert.Equal(edited, File.ReadAllBytes(Full(user)));

        File.Delete(Full(user));
        var restored = await client.RepairAsync(Install, release, ct: Ct);

        Assert.Equal([user], restored.Repaired);
        AssertMatchesManifest(Install, release);
    }

    [Fact]
    public async Task Repair_PresentTombstone_Deleted()
    {
        const string gone = "gone.bin";
        var goneBytes = TestTrees.Random(5_000, 30);
        _fx.Tree.Add(gone, goneBytes);
        _fx.Tree.Add(A, TestTrees.Random(40_000, 1));
        var v1 = await Build("1.0.0");
        File.Delete(Path.Combine(_fx.Tree.Source, gone));
        await Build("2.0.0", previous: v1.Manifest);
        var client = Client();
        var r2 = await Load(client, "2.0.0");
        Assert.Equal(UpdateStrategy.Delete, r2.Manifest.Files.Single(f => f.Path == gone).Strategy);
        await client.PatchAsync(Install, await Load(client, "1.0.0"), ct: Ct);
        await client.PatchAsync(Install, r2, ct: Ct);
        Assert.False(File.Exists(Full(gone)));
        File.WriteAllBytes(Full(gone), goneBytes); // e.g. restored from a backup
        var sentinels = SentinelTree.Create(Install, Outside);

        RepairResult result;
        using (sentinels.LockAll())
            result = await client.RepairAsync(Install, r2, ct: Ct);

        Assert.Equal([gone], result.Deleted);
        Assert.Empty(result.Repaired);
        Assert.Equal(1, result.Patch.FilesDeleted);
        Assert.False(File.Exists(Full(gone)));
        AssertMatchesManifest(Install, r2);
        sentinels.AssertUnchanged();
    }

    [Fact]
    public async Task Repair_HealthyInstall_NoBundleRequests_NoWrites()
    {
        var (client, release) = await InstallVanillaAsync();
        var sentinels = SentinelTree.Create(Install, Outside);
        var before = Snapshot(Install);
        var requests = _fx.Cdn.Requests.Count;

        RepairResult result;
        using (sentinels.LockAll())
            result = await client.RepairAsync(Install, release, new RepairOptions { RestoreModified = true }, ct: Ct);

        Assert.True(result.Patch.Success);
        Assert.Empty(result.Repaired);
        Assert.Empty(result.Kept);
        Assert.Empty(result.Deleted);
        Assert.Equal(release.Manifest.Files.Count, result.FilesVerified);
        Assert.Equal(requests, _fx.Cdn.Requests.Count);
        AssertSameSnapshot(before, Install);
        sentinels.AssertUnchanged();
    }

    [Fact]
    public async Task Repair_SavesRebuiltChunkCache()
    {
        var (client, release) = await InstallVanillaAsync();
        File.Delete(InstallLayout.ChunkCachePath(Install));
        Damage();

        await client.RepairAsync(Install, release, ct: Ct);

        var cache = ChunkCache.Load(InstallLayout.ChunkCachePath(Install), release.Manifest.Chunking, out var warning);
        Assert.Null(warning);
        // Every listed non-Delete file was re-hashed, so every one has an entry (not only the repaired ones).
        Assert.Equal(release.Manifest.Files.Count(f => f.Strategy != UpdateStrategy.Delete), cache.Count);
    }

    [Fact]
    public async Task Repair_InterruptedMidFetch_RerunResumesVerifiedChunks()
    {
        var (_, release) = await InstallVanillaAsync();
        Damage();
        var crashing = Client(new HookAt(FaultPoints.ChunkDelivered, 40, () => throw new IOException("disk full")));

        await Assert.ThrowsAsync<IOException>(() => crashing.RepairAsync(Install, release, ct: Ct));

        var snapshot = await StagingArea.ReadSnapshotAsync(Install, release, Ct);
        var verifiedChunks = new HashSet<int>();
        for (int f = 0; f < release.Manifest.Files.Count; f++)
        {
            if (release.Manifest.Files[f].Strategy == UpdateStrategy.Delete) continue;
            var refs = release.Chunks.GetFileChunks(f);
            for (int i = 0; i < refs.Length; i++)
                if (snapshot.IsSlotVerified(f, i)) verifiedChunks.Add(refs[i]);
        }
        Assert.NotEmpty(verifiedChunks); // some downloaded chunks were checkpointed before the crash

        var rerun = await Client().RepairAsync(Install, release, ct: Ct);

        Assert.True(rerun.Patch.BytesResumed > 0);
        Assert.Empty(verifiedChunks.Intersect(rerun.Patch.FetchedChunks)); // nothing verified is downloaded again
        AssertMatchesManifest(Install, release);
        Assert.Empty((await Client().RepairAsync(Install, release, ct: Ct)).Repaired);
    }

    [Fact]
    public async Task Repair_CrashAtCommitMove_RerunConverges()
    {
        var (crashing, release) = await InstallVanillaAsync(hook: HookAt.Crash(FaultPoints.Move, 1));
        var sentinels = SentinelTree.Create(Install, Outside);
        Damage();

        using (sentinels.LockAll())
            await Assert.ThrowsAsync<SimulatedCrash>(() => crashing.RepairAsync(Install, release, ct: Ct));

        RepairResult result;
        using (sentinels.LockAll())
            result = await Client().RepairAsync(Install, release, ct: Ct);

        Assert.True(result.Patch.Success);
        AssertMatchesManifest(Install, release);
        Assert.False(File.Exists(InstallLayout.JournalPath(Install)));
        sentinels.AssertUnchanged();
        // Converged: a further repair finds nothing.
        Assert.Empty((await Client().RepairAsync(Install, release, ct: Ct)).Repaired);
    }

    [Fact]
    public async Task Repair_ExactModePack_OverridesUntouched()
    {
        var pack = Path.Combine(Install, "pack");
        _fx.Tree.Add("art.uop", TestTrees.Random(30_000, 40));
        _fx.Tree.Add("gumpartLegacyMUL.uop", TestTrees.Random(20_000, 41));
        _fx.Tree.Add("map0LegacyMUL.uop", TestTrees.Random(25_000, 42));
        await Build("1.0.0", ManagedSet.Exact);
        var client = Client();
        var release = await Load(client, "1.0.0");
        await client.PatchAsync(pack, release, ct: Ct);
        // files_override/ and settings.json are siblings of pack/ (the other sentinels too): all outside the root.
        var sentinels = SentinelTree.Create(Install, Outside);
        var unlisted = Path.Combine(pack, "notes.txt");
        File.WriteAllBytes(unlisted, TestTrees.Random(100, 43));
        File.Delete(Path.Combine(pack, "gumpartLegacyMUL.uop"));

        RepairResult result;
        using (sentinels.LockAll())
        using (new FileStream(unlisted, FileMode.Open, FileAccess.Read, FileShare.None))
            result = await client.RepairAsync(pack, release, ct: Ct);

        Assert.Equal(["gumpartLegacyMUL.uop"], result.Repaired);
        AssertMatchesManifest(pack, release);
        Assert.True(File.Exists(unlisted));
        sentinels.AssertUnchanged();
    }
}
