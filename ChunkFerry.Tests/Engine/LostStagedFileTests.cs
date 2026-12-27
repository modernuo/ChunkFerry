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

        var result = await Engine(scanner).PatchAsync(Install, second, null, Ct);

        Assert.Equal(1, removed);
        Assert.Contains(result.Warnings, w => w.Path == Game);
        Assert.Equal(0, result.FilesCommitted);
        Assert.Equal(Old, File.ReadAllBytes(GamePath));
        Assert.Null((await InstallState.LoadAsync(Install, Ct)).State.Version);

        await Engine().PatchAsync(Install, second, null, Ct);
        Assert.Equal(New, File.ReadAllBytes(GamePath));
        Assert.Equal("2.0.0", (await InstallState.LoadAsync(Install, Ct)).State.Version);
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
