using ChunkFerry.Common.Manifest;
using ChunkFerry.Common.Release;
using ChunkFerry.Formats.Uop;
using ChunkFerry.SDK.Client;
using ChunkFerry.SDK.Commit;
using ChunkFerry.SDK.Engine;
using ChunkFerry.SDK.Install;
using ChunkFerry.SDK.Planning;
using ChunkFerry.SDK.Release;
using ChunkFerry.Tests.Infrastructure;

namespace ChunkFerry.Tests.Engine;

/// <summary>
/// A file a release drops is deleted only while it is exactly what this client installed. Anything else at that path is
/// the player's: an edited file, a file added later, or a file in a folder the client did not install.
/// </summary>
public sealed class DroppedFileTests : IDisposable
{
    private const string Old = "old.mul";
    private static readonly byte[] Shipped = TestTrees.Random(5_000, 1);
    private static readonly byte[] Players = "the player's own bytes"u8.ToArray();

    private readonly ReleaseFixture _fx = new();
    private readonly ChunkFerryClient _client;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private string Install => Path.Combine(_fx.Tree.Root, "install");
    private string Full(string relative) => Path.Combine(Install, relative.Replace('/', Path.DirectorySeparatorChar));

    public DroppedFileTests()
    {
        Directory.CreateDirectory(Install);
        _client = new ChunkFerryClient(_fx.Storage, new PatchClientOptions
        {
            RequireSignature = false,
            ManifestVerifier = UnsignedManifestVerifier.Instance,
            Retry = EngineScenario.NoDelayRetry,
        });
    }

    public void Dispose() => _fx.Dispose();

    /// <summary>1.0.0 ships old.mul; 2.0.0 and 3.0.0 do not, and carry its Delete entry.</summary>
    private async Task BuildAsync(UpdateStrategy? strategy = null)
    {
        _fx.Tree.Add("keep.bin", TestTrees.Random(9_000, 2));
        _fx.Tree.Add(Old, Shipped);
        var v1 = await _fx.BuildAsync("1.0.0", managed: UopPresets.VanillaUo,
            strategyOverrides: strategy is { } s ? [(Old, s)] : null);
        File.Delete(Path.Combine(_fx.Tree.Source, Old));
        var v2 = await _fx.BuildAsync("2.0.0", managed: UopPresets.VanillaUo, previous: v1.Manifest);
        var v3 = await _fx.BuildAsync("3.0.0", managed: UopPresets.VanillaUo, previous: v2.Manifest);
        Assert.Equal(UpdateStrategy.Delete, v3.Manifest.Files.Single(f => f.Path == Old).Strategy);
    }

    private Task<LoadedRelease> Load(string version) => _client.GetReleaseAsync(version, ReleaseFixture.Prefix(version), Ct);
    private async Task<PatchResult> Patch(string version) => await _client.PatchAsync(Install, await Load(version), ct: Ct);

    [Theory]
    [InlineData(null)]
    [InlineData(UpdateStrategy.CreateOnly)]
    [InlineData(UpdateStrategy.UpdateIfNotModified)]
    public async Task Unchanged_IsDeleted(UpdateStrategy? strategy)
    {
        await BuildAsync(strategy);
        await Patch("1.0.0");

        var result = await Patch("3.0.0"); // 2.0.0 skipped

        Assert.Equal(1, result.FilesDeleted);
        Assert.False(File.Exists(Full(Old)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(UpdateStrategy.CreateOnly)]
    [InlineData(UpdateStrategy.UpdateIfNotModified)]
    public async Task EditedByPlayer_IsKept_NowAndLater(UpdateStrategy? strategy)
    {
        await BuildAsync(strategy);
        await Patch("1.0.0");
        File.WriteAllBytes(Full(Old), Players);

        var result = await Patch("2.0.0");

        Assert.Equal(0, result.FilesDeleted);
        Assert.Equal(FileDecision.SkipLocallyModified, result.Decisions[Old]);
        Assert.Equal(PatchWarningCodes.DroppedFileKept, Assert.Single(result.Warnings, w => w.Path == Old).Code);
        Assert.Equal(Players, File.ReadAllBytes(Full(Old)));
        await Patch("3.0.0");
        Assert.Equal(Players, File.ReadAllBytes(Full(Old)));
    }

    [Fact]
    public async Task AddedByPlayerAfterTheDelete_IsKept_EvenWithTheShippedBytes()
    {
        await BuildAsync();
        await Patch("1.0.0");
        await Patch("2.0.0");
        Assert.False(File.Exists(Full(Old)));
        File.WriteAllBytes(Full(Old), Shipped);

        var result = await Patch("3.0.0");

        Assert.Equal(0, result.FilesDeleted);
        Assert.Equal(Shipped, File.ReadAllBytes(Full(Old)));
    }

    [Fact]
    public async Task FolderTheClientDidNotInstall_NothingDeleted()
    {
        await BuildAsync();
        File.WriteAllBytes(Full(Old), Shipped);

        var result = await Patch("3.0.0");

        Assert.Equal(0, result.FilesDeleted);
        Assert.True(File.Exists(Full(Old)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Repair_NeverDeletesAnEditedFile(bool restoreModified)
    {
        await BuildAsync();
        await Patch("1.0.0");
        File.WriteAllBytes(Full(Old), Players);

        var result = await _client.RepairAsync(Install, await Load("3.0.0"), new RepairOptions { RestoreModified = restoreModified }, null, Ct);

        Assert.Empty(result.Deleted);
        Assert.Equal(Players, File.ReadAllBytes(Full(Old)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EditedFileBlockingANewFolder_IsAConflict_NotDeleted(bool exact)
    {
        var managed = exact ? ManagedSet.Exact : UopPresets.VanillaUo;
        _fx.Tree.Add("keep.bin", TestTrees.Random(9_000, 2));
        _fx.Tree.Add("a", Shipped);
        await _fx.BuildAsync("1.0.0", managed: managed);
        File.Delete(Path.Combine(_fx.Tree.Source, "a"));
        _fx.Tree.Add("a/x", TestTrees.Random(3_000, 3));
        await _fx.BuildAsync("3.0.0", managed: managed); // no previous manifest: as after a skipped release
        await Patch("1.0.0");
        File.WriteAllBytes(Full("a"), Players);

        await Assert.ThrowsAsync<InstallPathConflictException>(() => Patch("3.0.0"));

        Assert.Equal(Players, File.ReadAllBytes(Full("a")));
    }

    /// <summary>Releases 1, 2, 3... with these files besides keep.bin, each built on the one before.</summary>
    private async Task BuildChainAsync(ManagedSet managed, params string[][] releases)
    {
        _fx.Tree.Add("keep.bin", TestTrees.Random(9_000, 2));
        ReleaseManifest? previous = null;
        for (var i = 0; i < releases.Length; i++)
        {
            foreach (var path in releases[i]) _fx.Tree.Add(path, Shipped);
            previous = (await _fx.BuildAsync($"{i + 1}.0.0", managed: managed, previous: previous)).Manifest;
            foreach (var path in releases[i])
            {
                File.Delete(Path.Combine(_fx.Tree.Source, path));
                if (path.Contains('/')) Directory.Delete(Path.Combine(_fx.Tree.Source, path[..path.IndexOf('/')]), recursive: true);
            }
        }
    }

    private async Task<PatchResult> PatchFromChannel(int release, string channel = "prod") => await _client.PatchAsync(Install,
        await Load($"{release}.0.0") with { ChannelId = channel, ChannelSequence = release }, ct: Ct);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FileThatBecameAFolderLongAgo_SkippedReleases_IsDeleted(bool exact)
    {
        // Release 3 cannot list both a (Delete) and a/x, so no later release mentions a.
        await BuildChainAsync(exact ? ManagedSet.Exact : UopPresets.VanillaUo, ["a"], [], ["a/x"], [], ["a/y"]);
        Assert.DoesNotContain((await Load("4.0.0")).Manifest.Files, f => f.Path == "a");
        await PatchFromChannel(1);

        var result = await PatchFromChannel(4);

        Assert.Equal((1, FileDecision.Delete), (result.FilesDeleted, result.Decisions["a"]));
        Assert.False(File.Exists(Full("a")));
        await PatchFromChannel(5);
        Assert.Equal(Shipped, File.ReadAllBytes(Full("a/y")));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task LockedDroppedFile_RetryAfterUnlockStillChecksOwnership(bool tombstone, bool edited)
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("File sharing modes are enforced on Windows only.");
        await BuildChainAsync(ManagedSet.Exact, ["a"], [], ["a/x"], []);
        await PatchFromChannel(1);
        var target = tombstone ? 2 : 4;
        if (edited) File.WriteAllBytes(Full("a"), Players);
        File.Delete(InstallLayout.ChunkCachePath(Install));
        using (File.Open(Full("a"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var error = await Assert.ThrowsAsync<InstallFilesInUseException>(() => PatchFromChannel(target));
            Assert.Equal(["a"], error.Paths);
            var (state, _) = await InstallState.LoadAsync(Install, Ct);
            Assert.Equal("1.0.0", state.Version);
            Assert.Contains("a", state.OriginalHashes.Keys);
        }

        var retry = await PatchFromChannel(target);
        Assert.Equal(edited ? 0 : 1, retry.FilesDeleted);
        if (edited) Assert.Equal(Players, File.ReadAllBytes(Full("a")));
        else Assert.False(File.Exists(Full("a")));
    }

    [Fact]
    public async Task UnlistedFile_EditedByPlayer_IsKeptWithAWarning()
    {
        await BuildChainAsync(ManagedSet.Exact, ["a"], [], ["a/x"], []);
        await PatchFromChannel(1);
        File.WriteAllBytes(Full("a"), Players);

        var result = await PatchFromChannel(4);

        Assert.Equal((0, 1), (result.FilesDeleted, result.Summary.FilesSkipped));
        Assert.Equal(PatchWarningCodes.DroppedFileKept, Assert.Single(result.Warnings, w => w.Path == "a").Code);
        Assert.Equal(Players, File.ReadAllBytes(Full("a")));
    }

    [Theory]
    [InlineData("beta")]
    [InlineData(null)]
    public async Task UnlistedFile_ReleaseNotFromTheInstalledChannel_IsKept(string? channel)
    {
        // Two products in one folder: neither lists the other's files.
        await BuildChainAsync(ManagedSet.Exact, ["a"], [], ["a/x"], []);
        if (channel is null) await Patch("1.0.0"); else await PatchFromChannel(1);

        var result = channel is null ? await Patch("4.0.0") : await PatchFromChannel(4, channel);

        Assert.Equal(0, result.FilesDeleted);
        Assert.Equal(Shipped, File.ReadAllBytes(Full("a")));
    }

    [Fact]
    public async Task UnlistedFile_NowExcludedByTheRules_IsKept()
    {
        _fx.Tree.Add("keep.bin", TestTrees.Random(9_000, 2));
        _fx.Tree.Add("mods/a", Shipped);
        await _fx.BuildAsync("1.0.0", managed: ManagedSet.Exact);
        await _fx.BuildAsync("2.0.0", managed: new ManagedSet { Mode = ManagedMode.Rules, Rules =
            [new ManagedRule(ManagedRuleKind.Include, "**"), new ManagedRule(ManagedRuleKind.Exclude, "mods/**")] });
        Assert.DoesNotContain((await Load("2.0.0")).Manifest.Files, f => f.Path == "mods/a");
        await PatchFromChannel(1);

        var result = await PatchFromChannel(2);

        Assert.Equal(0, result.FilesDeleted);
        Assert.Equal(Shipped, File.ReadAllBytes(Full("mods/a")));
    }

    [Fact]
    public async Task FileRespelledThenAFolder_SkippedReleases_IsReplaced()
    {
        await BuildChainAsync(ManagedSet.Exact, ["a"], ["A"], [], ["A/x"]);
        await PatchFromChannel(1);

        var result = await PatchFromChannel(4);

        Assert.Equal(1, result.FilesDeleted);
        Assert.False(File.Exists(Full("a")));
        Assert.Equal(Shipped, File.ReadAllBytes(Full("A/x")));
    }

    [Theory]
    [InlineData("a", "a/x")]
    [InlineData("a/x", "a")]
    public async Task UnlistedFileInTheWay_ChangedWithTheSameSizeAndDate_IsAConflictBeforeTheDownload(string old, string now)
    {
        await BuildChainAsync(ManagedSet.Exact, [old], [], [now]);
        _fx.Tree.Add(now, TestTrees.Random(3_000, 3));
        await _fx.BuildAsync("4.0.0", managed: ManagedSet.Exact, previous: (await Load("3.0.0")).Manifest);
        await PatchFromChannel(1);
        var date = DateTime.UtcNow.AddDays(-1); // old enough for the hash cache to trust it
        File.SetLastWriteTimeUtc(Full(old), date);
        await PatchFromChannel(1);
        File.WriteAllBytes(Full(old), [.. Shipped.Reverse()]);
        File.SetLastWriteTimeUtc(Full(old), date);
        var requests = _fx.Cdn.Requests.Count;

        await Assert.ThrowsAsync<InstallPathConflictException>(() => PatchFromChannel(4));

        Assert.DoesNotContain(_fx.Cdn.Requests.Skip(requests), r => r.Path.Contains("/bundles/"));
        Assert.Equal([.. Shipped.Reverse()], File.ReadAllBytes(Full(old)));
    }

    [Theory]
    [InlineData(FaultPoints.JournalWritten)]
    [InlineData(FaultPoints.Delete)]
    [InlineData(FaultPoints.StateSaved)]
    public async Task UnlistedFile_CrashDuringTheCommit_IsDeletedByTheNextRun(string point)
    {
        await BuildChainAsync(ManagedSet.Exact, ["a"], [], ["a/x"], []);
        await PatchFromChannel(1);
        var release = await Load("4.0.0") with { ChannelId = "prod", ChannelSequence = 4 };
        var engine = new PatchEngine(_fx.Storage, new PatchEngineOptions { FreeSpaceProbe = _ => long.MaxValue, FaultHook = HookAt.Crash(point, 1) });
        await Assert.ThrowsAsync<SimulatedCrash>(() => engine.PatchAsync(Install, release, null, Ct));

        await PatchFromChannel(4);

        Assert.False(File.Exists(Full("a")));
        Assert.False(File.Exists(InstallLayout.JournalPath(Install)));
    }
}
