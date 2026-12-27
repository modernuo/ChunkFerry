using System.Security.Cryptography;
using ChunkFerry.SDK.Client;
using ChunkFerry.SDK.Engine;
using ChunkFerry.SDK.Fetch;
using ChunkFerry.SDK.Install;
using ChunkFerry.SDK.Planning;
using ChunkFerry.SDK.Staging;
using ChunkFerry.Tests.Engine;
using ChunkFerry.Tests.Infrastructure;

namespace ChunkFerry.Tests.Client;

public sealed class ScanTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // The fixture owns (and disposes) the storage, so the clients here are not disposed.
    private static ChunkFerryClient Client(EngineScenario s, Func<string, long>? freeSpace = null) =>
        new(s.Fx.Storage, new PatchClientOptions { RequireSignature = false, Retry = EngineScenario.NoDelayRetry }, new PatchEngineOptions
        {
            MaxConcurrency = 2,
            Fetch = new ChunkFetcherOptions { Retry = EngineScenario.NoDelayRetry },
            FreeSpaceProbe = freeSpace ?? (_ => long.MaxValue),
        });

    /// <summary>Interrupts a v2 patch after its second checkpoint, leaving verified slots in staging.</summary>
    private static async Task InterruptV2Async(EngineScenario s)
    {
        await Assert.ThrowsAsync<SimulatedCrash>(() =>
            s.Engine(HookAt.Crash(FaultPoints.Checkpoint, 2), serial: true).PatchAsync(s.Install, s.R2, null, Ct));
        Assert.True(Directory.Exists(InstallLayout.StagingDir(s.Install)));
    }

    /// <summary>Every file under .chunkferry/ except the lock: relative path → length, mtime and SHA-256.</summary>
    private static SortedDictionary<string, (long, DateTime, string)> StateFiles(string install)
    {
        var dir = InstallLayout.StateDir(install);
        var files = new SortedDictionary<string, (long, DateTime, string)>(StringComparer.Ordinal);
        foreach (var path in Directory.GetFiles(dir, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(dir, path).Replace(Path.DirectorySeparatorChar, '/');
            if (relative == "lock") continue;
            files[relative] = (new FileInfo(path).Length, File.GetLastWriteTimeUtc(path),
                Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path))));
        }
        return files;
    }

    [Theory]
    [InlineData(CdnRangeMode.SingleRange)]
    [InlineData(CdnRangeMode.MultiRange)]
    public async Task Scan_WireBytesAndRequests_EqualFollowingPatchTraffic(CdnRangeMode mode)
    {
        using var s = await EngineScenario.CreateAsync(mode);
        await s.InstallV1Async();
        var client = Client(s);

        var scan = await client.ScanAsync(s.Install, s.R2, ct: Ct);

        Assert.Equal(0, s.BundleRequests(EngineScenario.V2));
        Assert.True(scan.Summary.WireBytes > 0);
        Assert.True(scan.Summary.BytesFromLocal > 0);
        var result = await client.PatchAsync(s.Install, s.R2, ct: Ct);
        Assert.Equal(scan.Summary, result.Summary);
        Assert.Equal(scan.Summary.WireBytes, s.BundleBytes(EngineScenario.V2));
        Assert.Equal(scan.Summary.RequestCount, s.BundleRequests(EngineScenario.V2));
        Assert.Equal(scan.Summary.WireBytes, result.BytesDownloaded);
        s.AssertTree(s.V2Files);
    }

    [Fact]
    public async Task Scan_AfterInterruptedRun_ReportsAlreadyStagedBytes()
    {
        using var s = await EngineScenario.CreateAsync();
        await s.InstallV1Async();
        await InterruptV2Async(s);
        var before = StateFiles(s.Install);

        var scan = await Client(s).ScanAsync(s.Install, s.R2, ct: Ct);

        Assert.True(scan.Summary.BytesAlreadyStaged > 0);
        Assert.False(scan.RecoveredInterruptedCommit);
        Assert.Equal(before, StateFiles(s.Install)); // staging was read, not touched
        var result = await Client(s).PatchAsync(s.Install, s.R2, ct: Ct);
        Assert.Equal(scan.Summary.BytesAlreadyStaged, result.BytesResumed);
        Assert.Equal(scan.Summary.WireBytes, result.BytesDownloaded);
        s.AssertTree(s.V2Files);
    }

    [Fact]
    public async Task Scan_OfNewerVersion_KeepsInterruptedRunsStaging()
    {
        using var s = await EngineScenario.CreateAsync(withV3: true);
        await s.InstallV1Async();
        await InterruptV2Async(s);
        var before = StateFiles(s.Install);

        var scan = await Client(s).ScanAsync(s.Install, s.R3, ct: Ct);

        Assert.Equal(0, scan.Summary.BytesAlreadyStaged); // v2's staging is not v3's
        Assert.Equal(before, StateFiles(s.Install));
        var result = await Client(s).PatchAsync(s.Install, s.R2, ct: Ct);
        Assert.True(result.BytesResumed > 0); // the v2 run still resumes
        s.AssertTree(s.V2Files);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task ScanAndRepair_IncludeOnlyRemovableObsoleteSpellings(bool edited, bool directory)
    {
        const string old = "cafe\u0301.bin", current = "caf\u00e9.bin";
        using var fx = new ReleaseFixture();
        var data = TestTrees.Random(5000, 1);
        fx.Tree.Add(old, data);
        var first = await fx.BuildAsync("1.0.0");
        File.Delete(Path.Combine(fx.Tree.Source, old));
        fx.Tree.Add(current, data);
        await fx.BuildAsync("2.0.0", previous: first.Manifest);
        using var client = new ChunkFerryClient(fx.Storage, new PatchClientOptions { RequireSignature = false });
        var install = Path.Combine(fx.Tree.Root, "install");
        await client.PatchAsync(install, await client.GetReleaseAsync("1.0.0", ct: Ct), ct: Ct);
        if (File.Exists(Path.Combine(install, current))) Assert.Skip("Both spellings identify the same file.");
        File.WriteAllBytes(Path.Combine(install, current), data);
        if (edited) File.WriteAllText(Path.Combine(install, old), "player");
        if (directory)
        {
            File.Delete(Path.Combine(install, old));
            Directory.CreateDirectory(Path.Combine(install, old));
            File.WriteAllText(Path.Combine(install, old, "mine"), "player");
        }

        var release = await client.GetReleaseAsync("2.0.0", ct: Ct);
        var scan = await client.ScanAsync(install, release, ct: Ct);
        var repair = await client.RepairAsync(install, release, ct: Ct);

        Assert.Equal(edited, File.Exists(Path.Combine(install, old)));
        if (directory) Assert.Equal("player", File.ReadAllText(Path.Combine(install, old, "mine")));
        Assert.Equal(edited || directory, scan.IsUpToDate);
        Assert.Equal(edited || directory ? 0 : 1, scan.Summary.FilesToDelete);
        Assert.Equal(scan.Summary.FilesToDelete, repair.Patch.FilesDeleted);
        Assert.Equal(scan.Summary, repair.Patch.Summary);
        if (edited || directory) Assert.Empty(repair.Deleted);
        else
        {
            Assert.Equal(FileDecision.Delete, scan.Files[old]);
            Assert.Equal([old], repair.Deleted);
        }
    }

    [Fact]
    public async Task Scan_UpToDate_ZeroWireBytes()
    {
        using var s = await EngineScenario.CreateAsync();
        await s.InstallV1Async();
        var before = s.Fx.Cdn.Requests.Count;

        var scan = await Client(s).ScanAsync(s.Install, s.R1, ct: Ct);

        Assert.True(scan.IsUpToDate);
        Assert.Equal(0, scan.Summary.WireBytes);
        Assert.Equal(0, scan.Summary.RequestCount);
        Assert.Equal(0, scan.Summary.StagingBytesRequired);
        Assert.Equal(0, scan.FreeSpaceRequiredBytes);
        Assert.All(scan.Files.Values, d => Assert.Equal(FileDecision.UpToDate, d));
        Assert.Equal(before, s.Fx.Cdn.Requests.Count);
    }

    [Fact]
    public async Task Scan_DoesNotCreateStagingFiles()
    {
        using var s = await EngineScenario.CreateAsync();
        await s.InstallV1Async();
        var before = StateFiles(s.Install);
        var progress = new List<PatchProgress>();

        var scan = await Client(s).ScanAsync(s.Install, s.R2,
            new SyncProgress<PatchProgress>(p => { lock (progress) progress.Add(p); }), Ct);

        Assert.False(scan.IsUpToDate);
        Assert.False(Directory.Exists(InstallLayout.StagingDir(s.Install)));
        Assert.Equal(before, StateFiles(s.Install)); // state and chunk cache untouched
        s.AssertTree(s.V1Files);
        Assert.Contains(progress, p => p.Phase == PatchPhase.Indexing);
        Assert.Equal(PatchPhase.Complete, progress[^1].Phase);
    }

    [Fact]
    public async Task Scan_ReportsStagingBytesRequired_AndFreeSpace()
    {
        using var s = await EngineScenario.CreateAsync();
        await s.InstallV1Async();
        const long free = 1_000_000;

        var scan = await Client(s, _ => free).ScanAsync(s.Install, s.R2, ct: Ct);

        var staged = s.R2.Manifest.Files.Where(f => scan.Files[f.Path] == FileDecision.Stage).ToList();
        Assert.NotEmpty(staged);
        Assert.Equal(staged.Count, scan.Summary.FilesToUpdate);
        Assert.Equal(staged.Sum(f => f.Size), scan.Summary.StagingBytesRequired);
        Assert.Equal(free, scan.FreeSpaceBytes);
        Assert.Equal(scan.Summary.StagingBytesRequired + DiskSpace.SafetyMargin, scan.FreeSpaceRequiredBytes);
        Assert.False(scan.HasEnoughFreeSpace);
        Assert.Equal(FileDecision.Delete, scan.Files["orig.bin"]);
        Assert.Equal(FileDecision.UpToDate, scan.Files["keep.bin"]);
    }

    [Fact]
    public async Task Scan_PendingJournal_CompletesCommit_ThenPlans()
    {
        using var s = await EngineScenario.CreateAsync();
        await s.InstallV1Async();
        await Assert.ThrowsAsync<SimulatedCrash>(() =>
            s.Engine(HookAt.Crash(FaultPoints.JournalWritten, 1)).PatchAsync(s.Install, s.R2, null, Ct));
        Assert.True(File.Exists(InstallLayout.JournalPath(s.Install)));

        var scan = await Client(s).ScanAsync(s.Install, s.R2, ct: Ct);

        Assert.True(scan.RecoveredInterruptedCommit);
        Assert.True(scan.IsUpToDate);
        Assert.False(File.Exists(InstallLayout.JournalPath(s.Install)));
        s.AssertTree(s.V2Files);
    }

    [Fact]
    public async Task Scan_WhileLocked_ThrowsInstallLocked()
    {
        using var s = await EngineScenario.CreateAsync();
        await s.InstallV1Async();

        using (InstallLock.Acquire(s.Install))
            await Assert.ThrowsAsync<InstallLockedException>(() => Client(s).ScanAsync(s.Install, s.R2, ct: Ct));
    }

    [Fact]
    public async Task Repair_InPlaceCorruptionWithPreservedSizeAndMtime_IsRepaired()
    {
        using var s = await EngineScenario.CreateAsync();
        // A clock an hour ahead makes the cache entries non-racy, so keep.bin's chunk list is cached.
        await s.InstallV1Async(time: new ManualTimeProvider(DateTimeOffset.UtcNow.AddHours(1)));
        var keep = s.Full("keep.bin");
        var mtime = File.GetLastWriteTimeUtc(keep);
        using (var fs = new FileStream(keep, FileMode.Open, FileAccess.Write))
            fs.Write(TestTrees.Random(1000, 77));
        File.SetLastWriteTimeUtc(keep, mtime);
        var client = Client(s);

        var verify = await client.VerifyAsync(s.Install, s.R1, ct: Ct);
        Assert.Equal(["keep.bin"], verify.Failed.Select(f => f.Path));
        // A plain patch trusts the cached chunk list and misses the damage.
        await client.PatchAsync(s.Install, s.R1, ct: Ct);
        Assert.False((await client.VerifyAsync(s.Install, s.R1, ct: Ct)).Success);

        var result = await client.RepairAsync(s.Install, s.R1, ct: Ct);

        Assert.Equal(["keep.bin"], result.Repaired);
        Assert.Equal(1, result.Patch.FilesCommitted);
        Assert.True((await client.VerifyAsync(s.Install, s.R1, ct: Ct)).Success);
        s.AssertTree(s.V1Files);
    }
}
