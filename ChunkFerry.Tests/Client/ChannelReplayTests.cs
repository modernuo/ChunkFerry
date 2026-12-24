using ChunkFerry.SDK.Client;
using ChunkFerry.SDK.Install;
using ChunkFerry.SDK.Release;
using ChunkFerry.Tests.Engine;

namespace ChunkFerry.Tests.Client;

/// <summary>The per-install replay guard on <c>channel.json</c> sequences, and <see cref="ChunkFerryClient.GetInstalledAsync"/>.</summary>
public sealed class ChannelReplayTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // The fixture owns (and disposes) the storage, so the clients here are not disposed.
    private static ChunkFerryClient Client(EngineScenario s) =>
        new(s.Fx.Storage, new PatchClientOptions { RequireSignature = false, Retry = EngineScenario.NoDelayRetry, MaxConcurrency = 2 });

    private static async Task<LoadedRelease> ViaChannelAsync(EngineScenario s, ChunkFerryClient client, string version, long sequence,
        string channelId = "prod")
    {
        File.WriteAllText(Path.Combine(s.Fx.CdnRoot, "channel.json"),
            ChannelTests.Channel(version, ChannelTests.ManifestSha(s.Fx.VersionDirectory(version)), sequence, channelId));
        return await client.GetCurrentReleaseAsync(Ct);
    }

    private static void AssertFiles(EngineScenario s, IReadOnlyDictionary<string, byte[]> expected)
    {
        foreach (var (path, bytes) in expected)
            Assert.Equal(bytes, File.ReadAllBytes(s.Full(path)));
    }

    private static Dictionary<string, byte[]> Snapshot(string root) =>
        Directory.GetFiles(root, "*", SearchOption.AllDirectories)
            .Where(p => !p.EndsWith(Path.DirectorySeparatorChar + "lock", StringComparison.Ordinal))
            .ToDictionary(p => Path.GetRelativePath(root, p), File.ReadAllBytes);

    [Fact]
    public async Task Patch_LowerSequenceOfSameChannel_RefusedBeforeAnyFileIsTouched()
    {
        using var s = await EngineScenario.CreateAsync();
        var client = Client(s);
        await client.PatchAsync(s.Install, await ViaChannelAsync(s, client, EngineScenario.V2, 5), null, Ct);
        var replayed = await ViaChannelAsync(s, client, EngineScenario.V1, 4);
        var before = Snapshot(s.Install);
        var mtimes = before.Keys.ToDictionary(k => k, k => File.GetLastWriteTimeUtc(Path.Combine(s.Install, k)));

        var patch = await Assert.ThrowsAsync<StaleChannelException>(() => client.PatchAsync(s.Install, replayed, null, Ct));
        var repair = await Assert.ThrowsAsync<StaleChannelException>(() => client.RepairAsync(s.Install, replayed, ct: Ct));

        Assert.Equal(("prod", 4L, 5L), (patch.ChannelId, patch.Sequence, patch.InstalledSequence));
        Assert.Equal(4L, repair.Sequence);
        var after = Snapshot(s.Install);
        Assert.Equal(before.Keys.Order(), after.Keys.Order());
        foreach (var (path, bytes) in before)
        {
            Assert.Equal(bytes, after[path]);
            Assert.Equal(mtimes[path], File.GetLastWriteTimeUtc(Path.Combine(s.Install, path)));
        }
        Assert.False(Directory.Exists(InstallLayout.StagingDir(s.Install)));
        AssertFiles(s, s.V2Files);
    }

    [Fact]
    public async Task Patch_SameSequence_Allowed_ForRepatchAndRepair()
    {
        using var s = await EngineScenario.CreateAsync();
        var client = Client(s);
        var release = await ViaChannelAsync(s, client, EngineScenario.V2, 3);
        await client.PatchAsync(s.Install, release, null, Ct);
        File.Delete(s.Full("new.bin"));

        Assert.True((await client.PatchAsync(s.Install, release, null, Ct)).Success);
        Assert.True((await client.RepairAsync(s.Install, await ViaChannelAsync(s, client, EngineScenario.V2, 3), ct: Ct)).Patch.Success);
        AssertFiles(s, s.V2Files);
    }

    [Fact]
    public async Task Rollback_HigherSequenceNamingAnOlderVersion_Allowed()
    {
        using var s = await EngineScenario.CreateAsync();
        var client = Client(s);
        await client.PatchAsync(s.Install, await ViaChannelAsync(s, client, EngineScenario.V2, 5), null, Ct);

        await client.PatchAsync(s.Install, await ViaChannelAsync(s, client, EngineScenario.V1, 6), null, Ct);

        AssertFiles(s, s.V1Files);
        var installed = await client.GetInstalledAsync(s.Install, Ct);
        Assert.Equal((EngineScenario.V1, "prod", (long?)6), (installed!.Version, installed.ChannelId, installed.ChannelSequence));
    }

    [Fact]
    public async Task ExplicitVersion_Allowed_AndKeepsTheRecordedSequence()
    {
        using var s = await EngineScenario.CreateAsync();
        var client = Client(s);
        await client.PatchAsync(s.Install, await ViaChannelAsync(s, client, EngineScenario.V2, 5), null, Ct);

        await client.PatchAsync(s.Install, await client.GetReleaseAsync(EngineScenario.V1, ct: Ct), null, Ct);

        AssertFiles(s, s.V1Files);
        var installed = await client.GetInstalledAsync(s.Install, Ct);
        Assert.Equal((EngineScenario.V1, "prod", (long?)5), (installed!.Version, installed.ChannelId, installed.ChannelSequence));
        await Assert.ThrowsAsync<StaleChannelException>(async () =>
            await client.PatchAsync(s.Install, await ViaChannelAsync(s, client, EngineScenario.V2, 4), null, Ct));
    }

    [Fact]
    public async Task ChannelSwitch_LowerSequenceOfAnotherChannel_Allowed()
    {
        using var s = await EngineScenario.CreateAsync();
        var client = Client(s);
        await client.PatchAsync(s.Install, await ViaChannelAsync(s, client, EngineScenario.V2, 50), null, Ct);

        await client.PatchAsync(s.Install, await ViaChannelAsync(s, client, EngineScenario.V1, 1, "beta"), null, Ct);

        AssertFiles(s, s.V1Files);
        var installed = await client.GetInstalledAsync(s.Install, Ct);
        Assert.Equal(("beta", (long?)1), (installed!.ChannelId, installed.ChannelSequence));
    }

    [Fact]
    public async Task GetInstalled_ReportsAHalfAppliedUpdate()
    {
        using var s = await EngineScenario.CreateAsync();
        var client = Client(s);
        await client.PatchAsync(s.Install, await ViaChannelAsync(s, client, EngineScenario.V1, 1), null, Ct);
        Assert.False((await client.GetInstalledAsync(s.Install, Ct))!.HasPendingCommit);

        File.WriteAllText(InstallLayout.JournalPath(s.Install), "{}");

        Assert.True((await client.GetInstalledAsync(s.Install, Ct))!.HasPendingCommit);
    }

    [Fact]
    public async Task GetInstalled_NothingInstalled_OrUnreadableState_ReturnsNull()
    {
        using var s = await EngineScenario.CreateAsync();
        var client = Client(s);
        Assert.Null(await client.GetInstalledAsync(Path.Combine(s.Install, "missing"), Ct));
        Directory.CreateDirectory(s.Install);
        Assert.Null(await client.GetInstalledAsync(s.Install, Ct));

        Directory.CreateDirectory(InstallLayout.StateDir(s.Install));
        File.WriteAllText(InstallLayout.StatePath(s.Install), "{ not json");
        Assert.Null(await client.GetInstalledAsync(s.Install, Ct));
        File.WriteAllText(InstallLayout.StatePath(s.Install), """{"Format":1,"Version":"1.0.0","UpdatedUtc":"2026-01-01T00:00:00Z"}""");
        Assert.Null(await client.GetInstalledAsync(s.Install, Ct));
        Assert.False(Directory.Exists(InstallLayout.StagingDir(s.Install)));
    }

    [Fact]
    public async Task GetInstalled_AfterPatch_ReportsVersionChannelSequenceAndTime()
    {
        using var s = await EngineScenario.CreateAsync();
        var client = Client(s);
        var start = DateTime.UtcNow.AddSeconds(-1);
        await client.PatchAsync(s.Install, await ViaChannelAsync(s, client, EngineScenario.V2, 9), null, Ct);

        var installed = await client.GetInstalledAsync(s.Install, Ct);

        Assert.NotNull(installed);
        Assert.Equal((EngineScenario.V2, "prod", (long?)9), (installed.Version, installed.ChannelId, installed.ChannelSequence));
        Assert.Equal(DateTimeKind.Utc, installed.InstalledAtUtc.Kind);
        Assert.InRange(installed.InstalledAtUtc, start, DateTime.UtcNow.AddSeconds(1));
    }

    [Fact]
    public async Task GetInstalled_ExplicitVersionOnly_HasNoChannel()
    {
        using var s = await EngineScenario.CreateAsync();
        var client = Client(s);
        await client.PatchAsync(s.Install, s.R1, null, Ct);

        var installed = await client.GetInstalledAsync(s.Install, Ct);

        Assert.Equal((EngineScenario.V1, (string?)null, (long?)null), (installed!.Version, installed.ChannelId, installed.ChannelSequence));
    }
}
