using ChunkFerry.Common.Manifest;
using ChunkFerry.Common.Release;
using ChunkFerry.SDK.Engine;
using ChunkFerry.SDK.Install;
using ChunkFerry.SDK.Release;
using ChunkFerry.Tests.Infrastructure;

namespace ChunkFerry.Tests.Engine;

/// <summary>Another program (a virus scanner) removes a verified file from the staging folder just before it is installed.</summary>
public sealed class LostStagedFileTests : IDisposable
{
    private const string Game = "game.exe";
    private static readonly byte[] Old = TestTrees.Random(20_000, 1), New = TestTrees.Random(20_000, 2);

    private readonly ReleaseFixture _fx = new();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private string Install => Path.Combine(_fx.Tree.Root, "install");
    private string GamePath => Path.Combine(Install, Game);

    public void Dispose() => _fx.Dispose();

    private async Task<LoadedRelease> BuildAsync(string version, byte[] data, UpdateStrategy strategy)
    {
        _fx.Tree.Add(Game, data);
        await _fx.BuildAsync(version, strategyOverrides: [(Game, strategy)]);
        return await ManifestLoader.LoadAsync(_fx.Storage, ReleaseFixture.Prefix(version), version, UnsignedManifestVerifier.Instance, Ct);
    }

    // An hour ahead: cache entries written now are trusted by the next run.
    private PatchEngine Engine(IPatchFaultHook? hook = null) => new(_fx.Storage, new PatchEngineOptions
    {
        FreeSpaceProbe = _ => long.MaxValue,
        FaultHook = hook,
        Time = new ManualTimeProvider(DateTimeOffset.UtcNow.AddHours(1)),
    });

    [Theory]
    [InlineData(UpdateStrategy.Delta)]
    [InlineData(UpdateStrategy.UpdateIfNotModified)]
    public async Task TheOldFileIsNotTakenForTheNewOne_AndTheNextUpdateInstallsIt(UpdateStrategy strategy)
    {
        var first = await BuildAsync("1.0.0", Old, strategy);
        var second = await BuildAsync("2.0.0", New, strategy);
        await Engine().PatchAsync(Install, first, null, Ct);
        var removed = 0;
        var scanner = new HookAt(FaultPoints.JournalWritten, 1, () =>
        {
            foreach (var part in Directory.GetFiles(InstallLayout.StagingDir(Install), "*.part", SearchOption.AllDirectories))
            {
                File.Delete(part);
                removed++;
            }
        });

        var complete = false;
        var progress = new SyncProgress<PatchEngineProgress>(p =>
        {
            if (p.Phase == PatchEnginePhase.Complete) complete = true;
        });
        var error = await Assert.ThrowsAsync<PatchIncompleteException>(() => Engine(scanner).PatchAsync(Install, second, progress, Ct));

        Assert.Equal(1, removed);
        Assert.Equal([Game], error.Paths);
        Assert.False(complete);
        Assert.Equal(Old, File.ReadAllBytes(GamePath));
        Assert.Null((await InstallState.LoadAsync(Install, Ct)).State.Version);

        await Engine().PatchAsync(Install, second, null, Ct);
        Assert.Equal(New, File.ReadAllBytes(GamePath));
        Assert.Equal("2.0.0", (await InstallState.LoadAsync(Install, Ct)).State.Version);
    }

    [Fact]
    public async Task Repair_LosesOneOfTwoFiles_ReportsFailureAndRetriesOnlyTheMissingFile()
    {
        Directory.CreateDirectory(Install);
        _fx.Tree.Add("art.bin", Old);
        var release = await BuildAsync("1.0.0", New, UpdateStrategy.Delta);
        var scanner = new HookAt(FaultPoints.JournalWritten, 1, () =>
        {
            var parts = Directory.GetFiles(InstallLayout.StagingDir(Install), "*.part", SearchOption.AllDirectories);
            File.Delete(parts.Single(p => File.ReadAllBytes(p).SequenceEqual(New)));
        });

        var error = await Assert.ThrowsAsync<PatchIncompleteException>(() => Engine(scanner).RepairAsync(Install, release, null, null, Ct));

        Assert.Equal([Game], error.Paths);
        Assert.Equal(Old, File.ReadAllBytes(Path.Combine(Install, "art.bin")));
        Assert.False(File.Exists(GamePath));
        Assert.Null((await InstallState.LoadAsync(Install, Ct)).State.Version);
        var retry = await Engine().RepairAsync(Install, release, null, null, Ct);
        Assert.Equal([Game], retry.Repaired);
        Assert.Equal(New, File.ReadAllBytes(GamePath));
    }

    [Theory]
    [InlineData("state.json.tmp")]
    [InlineData("release.bin.tmp")]
    [InlineData("chunkcache.bin.tmp")]
    public async Task ALeftoverTemporaryFileThatIsAHardLink_IsNotWrittenThrough(string name)
    {
        var first = await BuildAsync("1.0.0", Old, UpdateStrategy.Delta);
        var second = await BuildAsync("2.0.0", New, UpdateStrategy.Delta);
        await Engine().PatchAsync(Install, first, null, Ct);
        var outside = Path.Combine(_fx.Tree.Root, "outside.txt");
        File.WriteAllText(outside, "not ours");
        File.CreateHardLink(Path.Combine(InstallLayout.StateDir(Install), name), outside);

        await Engine().PatchAsync(Install, second, null, Ct);

        Assert.Equal("not ours", File.ReadAllText(outside));
        Assert.Equal(New, File.ReadAllBytes(GamePath));
    }
}
