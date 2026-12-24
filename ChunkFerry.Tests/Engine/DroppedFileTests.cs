using ChunkFerry.Common.Manifest;
using ChunkFerry.Common.Release;
using ChunkFerry.Formats.Uop;
using ChunkFerry.SDK.Client;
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
}
