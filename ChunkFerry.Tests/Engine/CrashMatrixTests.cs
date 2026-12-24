using System.ComponentModel;
using System.Diagnostics;
using ChunkFerry.Common.Manifest;
using ChunkFerry.SDK.Engine;
using ChunkFerry.SDK.Staging;
using ChunkFerry.Tests.Infrastructure;

namespace ChunkFerry.Tests.Engine;

/// <summary>
/// Crash at every fault point (in-process: the hook throws, which equals a kill because every durable step flushes
/// before the next starts), then rerun: the install converges to v2 with no mixed files and no verified chunk
/// downloaded twice. One test proves the in-process equivalence with a real <see cref="Environment.FailFast"/>.
/// </summary>
public sealed class CrashMatrixTests
{
    private const int LastHit = 0;

    /// <summary>In commit order. Points from <see cref="FaultPoints.JournalWritten"/> on are after the commit decision.</summary>
    private static readonly string[] Points =
    [
        FaultPoints.LocalCopied, FaultPoints.ChunkDelivered, FaultPoints.Checkpoint, FaultPoints.FileVerified,
        FaultPoints.JournalWritten, FaultPoints.Move, FaultPoints.Delete, FaultPoints.StateSaved, FaultPoints.Cleanup,
    ];

    /// <summary>Points hit exactly once per patch (the commit decision and the replay's state, cleanup steps).</summary>
    private static readonly string[] SingleHitPoints = [FaultPoints.JournalWritten, FaultPoints.StateSaved, FaultPoints.Cleanup];

    /// <summary>Hit twice: the scenario has two tombstones (orig.bin, old.bin).</summary>
    private const string TwoHitPoint = FaultPoints.Delete;

    /// <summary>
    /// Every distinct (point, k) that can occur, for k ∈ {1, 2, last hit}: single-hit points only have k = 1, and the
    /// two-hit point's "last" is its k = 2. The test asserts these counts, so a scenario change that breaks them fails
    /// loudly instead of skipping.
    /// </summary>
    public static TheoryData<string, int> Cases()
    {
        var data = new TheoryData<string, int>();
        foreach (var point in Points)
        {
            int[] ks = SingleHitPoints.Contains(point) ? [1] : point == TwoHitPoint ? [1, 2] : [1, 2, LastHit];
            foreach (var k in ks) data.Add(point, k);
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task CrashAt_ThenRerun_Converges_WithoutRedownloadingVerifiedChunks(string point, int k)
    {
        using var s = await EngineScenario.CreateAsync();

        // Count this point's hits in an identical v1 → v2 run on a separate install.
        var countRoot = Path.Combine(s.Fx.Tree.Root, "count");
        await s.InstallV1Async(countRoot);
        var counter = new CountingHook();
        await s.Engine(counter, serial: true).PatchAsync(countRoot, s.R2, null, CancellationToken.None);
        var hits = counter[point];
        if (SingleHitPoints.Contains(point)) Assert.Equal(1, hits);
        else if (point == TwoHitPoint) Assert.Equal(2, hits);
        else Assert.True(hits > 2, $"{point} fires only {hits} time(s); the matrix needs k = 1, 2 and a later last hit");
        if (k == LastHit) k = hits;

        // Serial with a checkpoint after every slot: crashes mid-staging leave verified slots behind.
        await s.InstallV1Async();
        await Assert.ThrowsAsync<SimulatedCrash>(() =>
            s.Engine(HookAt.Crash(point, k), serial: true).PatchAsync(s.Install, s.R2, null, CancellationToken.None));

        // (i) no mixed files
        s.AssertNoMixedFiles();

        // (ii) what an interrupted run left verified in staging
        var snapshot = await StagingArea.ReadSnapshotAsync(s.Install, s.R2, CancellationToken.None);
        if (point == FaultPoints.ChunkDelivered && k >= 2)
            Assert.True(snapshot.VerifiedBytes > 0, "a crash mid-download left nothing verified");

        // (iii) the rerun gives exactly v2
        var requests = s.BundleRequests(EngineScenario.V2);
        var rerun = await s.Engine().PatchAsync(s.Install, s.R2, null, CancellationToken.None);
        s.AssertTree(s.V2Files);

        // (iv) no chunk whose every placement was already verified is downloaded again
        foreach (var chunk in rerun.FetchedChunks)
        {
            var placements = Placements(s, chunk);
            Assert.False(placements.Count > 0 && placements.All(p => snapshot.IsSlotVerified(p.File, p.Slot)),
                $"chunk {chunk} was verified in staging but downloaded again");
        }

        // Resumed bytes are exactly what the snapshot had verified (nothing more trusted, nothing lost).
        if (Array.IndexOf(Points, point) < Array.IndexOf(Points, FaultPoints.JournalWritten))
            Assert.Equal(snapshot.VerifiedBytes, rerun.BytesResumed);

        // (v) after the commit decision, the rerun only finishes the commit
        if (Array.IndexOf(Points, point) >= Array.IndexOf(Points, FaultPoints.JournalWritten))
            Assert.Equal(requests, s.BundleRequests(EngineScenario.V2));
    }

    [Fact]
    public async Task ProcessKill_DuringDownload_ThenRerun_Converges()
    {
        using var s = await EngineScenario.CreateAsync();
        await s.InstallV1Async();
        await using var host = new LoopbackCdnHost(s.Fx.Cdn);

        var child = Path.Combine(AppContext.BaseDirectory, "ChunkFerry.Tests.CrashChild.dll");
        Assert.True(File.Exists(child), $"{child} was not built next to the tests");
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var arg in new[] { child, host.BaseUrl.ToString(), s.Install, EngineScenario.V2, "5" })
            start.ArgumentList.Add(arg);
        // Keep the deliberate FailFast out of Windows Error Reporting dialogs and dumps.
        start.Environment["DOTNET_DbgEnableMiniDump"] = "0";

        Process process;
        try
        {
            process = Process.Start(start) ?? throw new Win32Exception("Process.Start returned null.");
        }
        catch (Win32Exception ex)
        {
            Assert.Skip($"Cannot spawn a child process here: {ex.Message}");
            return;
        }

        using (process)
        {
            var stdout = process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
            var stderr = process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            timeout.CancelAfter(TimeSpan.FromMinutes(2));
            await process.WaitForExitAsync(timeout.Token);
            var output = await stdout + await stderr;

            Assert.Contains("FAILFAST " + FaultPoints.ChunkDelivered, output);
            Assert.DoesNotContain("COMPLETED", output);
            Assert.NotEqual(0, process.ExitCode);
        }

        // (i) killed mid-download: nothing committed, so every file is still wholly v1
        s.AssertNoMixedFiles();
        s.AssertTree(s.V1Files);

        // (iii) the rerun resumes and gives exactly v2
        var rerun = await s.Engine().PatchAsync(s.Install, s.R2, null, CancellationToken.None);
        s.AssertTree(s.V2Files);
        Assert.True(rerun.BytesResumed > 0, "the child's checkpointed slots were not resumed");
    }

    private static List<(int File, int Slot)> Placements(EngineScenario s, int chunk)
    {
        var list = new List<(int, int)>();
        var files = s.R2.Manifest.Files;
        for (int f = 0; f < files.Count; f++)
        {
            if (files[f].Strategy == UpdateStrategy.Delete) continue;
            var refs = s.R2.Chunks.GetFileChunks(f);
            for (int i = 0; i < refs.Length; i++)
                if (refs[i] == chunk) list.Add((f, i));
        }
        return list;
    }
}
