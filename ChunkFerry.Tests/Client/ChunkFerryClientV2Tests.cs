using System.Net;
using ChunkFerry.Common.Manifest;
using ChunkFerry.Common.Release;
using ChunkFerry.SDK.Client;
using ChunkFerry.SDK.Install;
using ChunkFerry.SDK.Release;
using ChunkFerry.Tests.Engine;
using ChunkFerry.Tests.Infrastructure;

namespace ChunkFerry.Tests.Client;

public sealed class ChunkFerryClientV2Tests
{
    // The fixture owns (and disposes) the storage, so the clients here are not disposed.
    private static ChunkFerryClient Client(EngineScenario s) =>
        new(s.Fx.Storage, new PatchClientOptions { RequireSignature = false, Retry = EngineScenario.NoDelayRetry, MaxConcurrency = 2 });

    [Fact]
    public async Task GetRelease_RetriesTransientFailures()
    {
        using var s = await EngineScenario.CreateAsync();
        var manifest = ReleaseFixture.Prefix(EngineScenario.V2) + ReleaseLayout.ManifestFileName;
        int failures = 0;
        s.Fx.Cdn.Faults = (r, _) => r.Path == manifest && Interlocked.Increment(ref failures) <= 2
            ? new CdnFault.Status(HttpStatusCode.ServiceUnavailable)
            : null;

        var release = await Client(s).GetReleaseAsync(EngineScenario.V2, ct: TestContext.Current.CancellationToken);

        Assert.Equal(s.R2.ManifestSha256, release.ManifestSha256);
        Assert.Equal(3, failures);
    }

    [Fact]
    public async Task GetRelease_WrongVersionAtPrefix_NotRetried()
    {
        using var s = await EngineScenario.CreateAsync();
        var before = s.Fx.Cdn.Requests.Count;

        // v1's manifest served where v2 was asked for (a stale cache or a rollback).
        await Assert.ThrowsAsync<InvalidReleaseException>(() =>
            Client(s).GetReleaseAsync(EngineScenario.V2, ReleaseFixture.Prefix(EngineScenario.V1), TestContext.Current.CancellationToken));

        Assert.Equal(before + 1, s.Fx.Cdn.Requests.Count);
    }

    [Fact]
    public async Task Patch_ThenVerify_ReportsProgressAndDetectsDamage()
    {
        using var s = await EngineScenario.CreateAsync();
        await s.InstallV1Async();
        var client = Client(s);
        var release = await client.GetReleaseAsync(EngineScenario.V2, ct: TestContext.Current.CancellationToken);
        var reports = new List<PatchProgress>();

        var result = await client.PatchAsync(s.Install, release,
            new SyncProgress<PatchProgress>(p => { lock (reports) reports.Add(p); }), TestContext.Current.CancellationToken);

        Assert.True(result.Success);
        s.AssertTree(s.V2Files);
        var last = reports[^1];
        Assert.Equal(PatchPhase.Complete, last.Phase);
        Assert.Equal(last.BytesTotal, last.BytesComplete);
        Assert.Equal(result.BytesFromLocal, last.BytesCopied);
        Assert.Contains(reports, p => p.Phase == PatchPhase.Downloading && p.BytesDownloaded > 0);

        var verify = await client.VerifyAsync(s.Install, release, ct: TestContext.Current.CancellationToken);
        Assert.True(verify.Success);
        Assert.Equal(s.V2Files.Count, verify.Passed.Count);

        File.Delete(s.Full("new.bin"));
        File.WriteAllBytes(s.Full("keep.bin"), [1, 2, 3]);
        // A stale chunk cache must not hide the damage: verify always hashes in full.
        verify = await client.VerifyAsync(s.Install, release, ct: TestContext.Current.CancellationToken);
        Assert.False(verify.Success);
        Assert.Equal(
            [("keep.bin", FileStatusType.NeedsUpdate), ("new.bin", FileStatusType.Missing)],
            verify.Failed.Select(f => (f.Path, f.Status)).Order());
        Assert.False(Directory.Exists(InstallLayout.StagingDir(s.Install)));
    }

    [Fact]
    public async Task Verify_PlayerModifiableFiles_ReportedAsAllowed_MissingCreateOnlyFails()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fx = new ReleaseFixture();
        fx.Tree.Add("user.cfg", "volume=5"u8.ToArray());
        fx.Tree.Add("options.ini", "lang=en"u8.ToArray());
        fx.Tree.Add("data.bin", TestTrees.Random(5_000, 1));
        await fx.BuildAsync("1.0.0", strategyOverrides:
            [("user.cfg", UpdateStrategy.CreateOnly), ("options.ini", UpdateStrategy.UpdateIfNotModified)]);
        var client = new ChunkFerryClient(fx.Storage, new PatchClientOptions { RequireSignature = false, Retry = EngineScenario.NoDelayRetry, MaxConcurrency = 2 });
        var release = await client.GetReleaseAsync("1.0.0", ReleaseFixture.Prefix("1.0.0"), ct);
        var install = fx.Tree.Output("install");
        await client.PatchAsync(install, release, ct: ct);
        File.WriteAllText(Path.Combine(install, "user.cfg"), "volume=9");
        File.WriteAllText(Path.Combine(install, "options.ini"), "lang=de");

        var verify = await client.VerifyAsync(install, release, ct: ct);

        Assert.True(verify.Success);
        Assert.Empty(verify.Failed);
        Assert.Equal(["data.bin"], verify.Passed.Select(f => f.Path));
        Assert.Equal(
            [("options.ini", FileStatusType.ModifiedAllowed), ("user.cfg", FileStatusType.ModifiedAllowed)],
            verify.Allowed.Select(f => (f.Path, f.Status)).Order());
        Assert.Equal(3, verify.TotalFiles);

        // A missing CreateOnly file is a failure: the patch would create it.
        File.Delete(Path.Combine(install, "user.cfg"));
        verify = await client.VerifyAsync(install, release, ct: ct);

        Assert.False(verify.Success);
        Assert.Equal([("user.cfg", FileStatusType.Missing)], verify.Failed.Select(f => (f.Path, f.Status)));
        Assert.Equal(["options.ini"], verify.Allowed.Select(f => f.Path));
    }

    [Fact]
    public async Task Scan_And_Repair_MissingRoot_ThrowDirectoryNotFound_CreateNothing()
    {
        var ct = TestContext.Current.CancellationToken;
        using var s = await EngineScenario.CreateAsync();
        var missing = Path.Combine(s.Fx.Tree.Root, "no-such-install");

        await Assert.ThrowsAsync<DirectoryNotFoundException>(() => Client(s).ScanAsync(missing, s.R2, ct: ct));
        await Assert.ThrowsAsync<DirectoryNotFoundException>(() =>
            Client(s).RepairAsync(missing, s.R2, ct: ct));

        Assert.False(Directory.Exists(missing));
    }

    [Fact]
    public async Task Patch_MissingRoot_CreatesFreshInstall()
    {
        var ct = TestContext.Current.CancellationToken;
        using var s = await EngineScenario.CreateAsync();
        var fresh = Path.Combine(s.Fx.Tree.Root, "fresh", "install");

        await Client(s).PatchAsync(fresh, s.R1, ct: ct);

        Assert.Equal(s.V1Files["keep.bin"], File.ReadAllBytes(Path.Combine(fresh, "keep.bin")));
    }
}
