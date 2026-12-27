using System.Text.Json.Nodes;
using ChunkFerry.Common.Manifest;
using ChunkFerry.Common.Release;
using ChunkFerry.Formats.Uop;
using ChunkFerry.SDK.Client;
using ChunkFerry.SDK.Engine;
using ChunkFerry.SDK.Index;
using ChunkFerry.SDK.Install;
using ChunkFerry.SDK.Release;
using ChunkFerry.Tests.Infrastructure;

namespace ChunkFerry.Tests.Engine;

/// <summary>
/// No manifest content can cause a read, write or delete outside the install root, or of a path
/// outside the managed set. Unmanaged sentinels are held open exclusively while the engine runs.
/// </summary>
public sealed class ContainmentTests : IDisposable
{
    private readonly ReleaseFixture _fx = new();
    private readonly List<string> _links = [];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private string Install => Path.Combine(_fx.Tree.Root, "install");
    private string Outside => Path.Combine(_fx.Tree.Root, "outside");
    private string Full(string relative) => Path.Combine(Install, relative.Replace('/', Path.DirectorySeparatorChar));

    public ContainmentTests()
    {
        Directory.CreateDirectory(Install);
        Directory.CreateDirectory(Outside);
    }

    public void Dispose()
    {
        foreach (var link in _links) TestLinks.RemoveLink(link);
        _fx.Dispose();
    }

    private ChunkFerryClient Client() => new(_fx.Storage, new PatchClientOptions
    {
        RequireSignature = false,
        ManifestVerifier = UnsignedManifestVerifier.Instance,
        Retry = EngineScenario.NoDelayRetry,
        MaxConcurrency = 2,
    });

    private Task<LoadedRelease> Load(ChunkFerryClient client, string version) =>
        client.GetReleaseAsync(version, ReleaseFixture.Prefix(version), Ct);

    private Task<ReleaseBuildResult> Build(string version, ManagedSet? managed = null, ReleaseManifest? previous = null,
        IReadOnlyList<(string, UpdateStrategy)>? overrides = null) =>
        _fx.BuildAsync(version, managed: managed ?? UopPresets.VanillaUo, previous: previous, strategyOverrides: overrides);

    /// <summary>Replaces <c>files[0]</c> of the published manifest (counts stay consistent with chunks.bin.zst).</summary>
    private void TamperFirstFile(string version, string path, UpdateStrategy strategy)
    {
        var manifestPath = Path.Combine(_fx.VersionDirectory(version), ReleaseLayout.ManifestFileName);
        var node = JsonNode.Parse(ManifestFile.ReadJson(manifestPath))!;
        var file = node["files"]![0]!;
        file["path"] = path;
        file["strategy"] = strategy.ToString();
        ManifestFile.WriteJson(manifestPath, node.ToJsonString());
    }

    private void Link(string link, string target, bool directory)
    {
        var made = directory ? TestLinks.TryDirectoryLink(link, target) : TestLinks.TryFileSymlink(link, target);
        if (!made) Assert.Skip($"Cannot create a {(directory ? "directory link" : "file symlink")} here (no privilege).");
        _links.Add(link);
        Assert.True(InstallPathGuard.IsLink(link), $"{link} was created but is not a link");
    }

    [Fact]
    public async Task IndexScope_ExcludesPreviouslyManagedNowOutOfScope()
    {
        _fx.Tree.Add("art.uop", TestTrees.Random(2_000, 1));
        var rules = (await Build("1.0.0")).Manifest;
        var exact = (await Build("2.0.0", ManagedSet.Exact)).Manifest;
        var state = new InstallState { ManagedFiles = ["art.uop", "uo.cfg", "Desktop/a/macros.txt", "old.bin"] };

        // Rules: uo.cfg and Desktop/** are now the player's; old.bin is still in scope (a managed name).
        Assert.Equal(["art.uop", "old.bin"], IndexScope.ComputeSources(rules, ManagedScope.Create(rules), state).Select(s => s.Path));
        // Exact: no rule gives a dropped file to the player, so all of them are read (to reuse them, and to delete unchanged ones).
        Assert.Equal(["Desktop/a/macros.txt", "art.uop", "old.bin", "uo.cfg"], IndexScope.ComputeSources(exact, ManagedScope.Create(exact), state).Select(s => s.Path));
    }

    [Fact]
    public async Task IndexScope_IncludesTombstonedPaths()
    {
        _fx.Tree.Add("art.uop", TestTrees.Random(2_000, 1));
        _fx.Tree.Add("gone.bin", TestTrees.Random(2_000, 2));
        var manifest = (await Build("1.0.0", overrides: [("gone.bin", UpdateStrategy.Delete)])).Manifest;
        Assert.Equal(UpdateStrategy.Delete, manifest.Files.Single(f => f.Path == "gone.bin").Strategy);

        // Fresh state: the tombstone is still read (rename reuse, and a present tombstoned file is found and deleted).
        Assert.Equal(["art.uop", "gone.bin"], IndexScope.ComputeSources(manifest, ManagedScope.Create(manifest), new InstallState()).Select(s => s.Path));
        // A previously managed spelling differing in case is the same path: the listed spelling wins, once.
        var state = new InstallState { ManagedFiles = ["GONE.BIN", "ART.UOP"] };
        Assert.Equal(["art.uop", "gone.bin"], IndexScope.ComputeSources(manifest, ManagedScope.Create(manifest), state).Select(s => s.Path));
    }

    [Fact]
    public async Task Patch_SentinelsLocked_SucceedsAndUnchanged()
    {
        _fx.Tree.Add("art.uop", TestTrees.Random(40_000, 1));
        _fx.Tree.Add("Data/map.mul", TestTrees.Random(20_000, 2));
        _fx.Tree.Add("gone.bin", TestTrees.Random(5_000, 3));
        var v1 = await Build("1.0.0");
        var art2 = TestTrees.Random(40_000, 1);
        TestTrees.Random(3_000, 4).CopyTo(art2, 10_000);
        _fx.Tree.Add("art.uop", art2);
        File.Delete(Path.Combine(_fx.Tree.Source, "gone.bin"));
        await Build("2.0.0", previous: v1.Manifest);

        var client = Client();
        await client.PatchAsync(Install, await Load(client, "1.0.0"), ct: Ct);
        var sentinels = SentinelTree.Create(Install, Outside);
        var r2 = await Load(client, "2.0.0");

        PatchResult result;
        using (sentinels.LockAll())
            result = await client.PatchAsync(Install, r2, ct: Ct);

        Assert.True(result.Success);
        Assert.Equal(1, result.FilesDeleted);
        Assert.False(File.Exists(Full("gone.bin")));
        Assert.Equal(art2, File.ReadAllBytes(Full("art.uop")));
        sentinels.AssertUnchanged();
    }

    [Fact]
    public async Task Patch_PreviouslyManagedFileNowExcluded_NeverOpened()
    {
        _fx.Tree.Add("art.uop", TestTrees.Random(20_000, 1));
        _fx.Tree.Add("uo.cfg", TestTrees.Random(500, 2));
        var v1 = await Build("1.0.0", ManagedSet.Exact); // lists uo.cfg
        _fx.Tree.Add("art.uop", TestTrees.Random(20_000, 3));
        await Build("2.0.0", previous: v1.Manifest);    // vanilla-uo: *.cfg excluded, so neither listed nor tombstoned

        var client = Client();
        await client.PatchAsync(Install, await Load(client, "1.0.0"), ct: Ct);
        Assert.Contains("uo.cfg", (await InstallState.LoadAsync(Install, Ct)).State.ManagedFiles);
        // Without the chunk cache every file the engine considers must be opened, so the lock below would be hit.
        File.Delete(InstallLayout.ChunkCachePath(Install));
        var cfg = Full("uo.cfg");
        var bytes = File.ReadAllBytes(cfg);
        var stamp = File.GetLastWriteTimeUtc(cfg);
        var r2 = await Load(client, "2.0.0");
        Assert.DoesNotContain(r2.Manifest.Files, f => f.Path == "uo.cfg");

        var indexed = 0;
        var progress = new SyncProgress<PatchProgress>(p =>
        {
            if (p.Phase == PatchPhase.Indexing) Interlocked.Exchange(ref indexed, Math.Max(Volatile.Read(ref indexed), p.FilesTotal));
        });
        PatchResult result;
        using (new FileStream(cfg, FileMode.Open, FileAccess.Read, FileShare.None))
            result = await client.PatchAsync(Install, r2, progress, Ct);

        Assert.True(result.Success);
        Assert.Equal(r2.Manifest.Files.Count, indexed); // uo.cfg was not even a candidate
        Assert.Equal(bytes, File.ReadAllBytes(cfg));
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(cfg));
        Assert.DoesNotContain("uo.cfg", (await InstallState.LoadAsync(Install, Ct)).State.ManagedFiles);
    }

    public static TheoryData<string, UpdateStrategy> HostilePaths()
    {
        var data = new TheoryData<string, UpdateStrategy>();
        foreach (var path in new[] { "../outside/secret.txt", "/etc/x", "C:/x", "C:x", "a/../../x", "uo.cfg:s", "CON", ".chunkferry/state.json" })
        foreach (var strategy in new[] { UpdateStrategy.Delta, UpdateStrategy.Delete })
            data.Add(path, strategy);
        return data;
    }

    [Theory]
    [MemberData(nameof(HostilePaths))]
    public async Task HostileManifest_RejectedBeforeAnyIo(string path, UpdateStrategy strategy)
    {
        _fx.Tree.Add("art.uop", TestTrees.Random(2_000, 1));
        _fx.Tree.Add("Data/map.mul", TestTrees.Random(2_000, 2));
        await Build("1.0.0");
        TamperFirstFile("1.0.0", path, strategy);
        var sentinels = SentinelTree.Create(Install, Outside);

        var ex = await Assert.ThrowsAnyAsync<Exception>(() => Load(Client(), "1.0.0"));

        Assert.True(ex is InvalidReleaseException or UnsafeManifestPathException, ex.ToString());
        Assert.False(Directory.Exists(InstallLayout.StateDir(Install)));
        Assert.DoesNotContain(_fx.Cdn.Requests, r => r.Path.EndsWith(ReleaseLayout.ChunkTableFileName, StringComparison.Ordinal));
        sentinels.AssertUnchanged();
    }

    [Theory]
    [InlineData("Desktop/Acct/Shard/Char/macros.txt", UpdateStrategy.Delete)]
    [InlineData("uo.cfg", UpdateStrategy.Delta)]
    public async Task Manifest_DeleteOfUnmanagedSentinel_Rejected(string path, UpdateStrategy strategy)
    {
        // Rules mode: a listed file (a Delete entry too) outside the rules is rejected by the real load path
        // (ManifestLoader → ReleaseValidator.Validate), before chunks.bin.zst is requested.
        _fx.Tree.Add("art.uop", TestTrees.Random(2_000, 1));
        _fx.Tree.Add("Data/map.mul", TestTrees.Random(2_000, 2));
        await Build("1.0.0");
        TamperFirstFile("1.0.0", path, strategy);
        var sentinels = SentinelTree.Create(Install, Outside);

        var ex = await Assert.ThrowsAsync<InvalidReleaseException>(() => Load(Client(), "1.0.0"));

        Assert.Contains("outside the managed rules", ex.Message);
        Assert.DoesNotContain(_fx.Cdn.Requests, r => r.Path.EndsWith(ReleaseLayout.ChunkTableFileName, StringComparison.Ordinal));
        sentinels.AssertUnchanged();
    }

    [Fact]
    public async Task Delete_EntryNamingDirectory_SkippedWithWarning()
    {
        _fx.Tree.Add("art.uop", TestTrees.Random(2_000, 1));
        _fx.Tree.Add("Desktop", TestTrees.Random(100, 2));         // a file in the source: in scope (Desktop/** needs a segment)
        _fx.Tree.Add("settings.json/x", TestTrees.Random(100, 3)); // in scope; on the player's disk settings.json is a file
        await Build("1.0.0", overrides: [("/Desktop", UpdateStrategy.Delete), ("settings.json/x", UpdateStrategy.Delete)]);
        var sentinels = SentinelTree.Create(Install, Outside); // Desktop/ is a directory, settings.json a file

        var client = Client();
        var release = await Load(client, "1.0.0");
        Assert.Equal(UpdateStrategy.Delete, release.Manifest.Files.Single(f => f.Path == "Desktop").Strategy);
        PatchResult result;
        using (sentinels.LockAll())
            result = await client.PatchAsync(Install, release, ct: Ct);

        Assert.True(result.Success);
        Assert.Equal(0, result.FilesDeleted);
        var warning = Assert.Single(result.Warnings, w => w.Code == PatchWarningCodes.DeleteTargetIsDirectory);
        Assert.Equal("Desktop", warning.Path);
        Assert.True(File.Exists(Full("art.uop")));
        sentinels.AssertUnchanged();
    }

    [Fact]
    public async Task DirectoryLinkInsideRoot_Refused()
    {
        _fx.Tree.Add("art.uop", TestTrees.Random(2_000, 1));
        _fx.Tree.Add("Data/x.bin", TestTrees.Random(2_000, 2));
        await Build("1.0.0");
        var sentinels = SentinelTree.Create(Install, Outside);
        Link(Full("Data"), Outside, directory: true);

        var client = Client();
        var release = await Load(client, "1.0.0");
        var ex = await Assert.ThrowsAsync<UnsafeInstallPathException>(() => client.PatchAsync(Install, release, ct: Ct));

        Assert.Equal("Data/x.bin", ex.RelativePath);
        Assert.Equal("Data", ex.LinkPath);
        Assert.False(File.Exists(InstallLayout.JournalPath(Install)));
        Assert.Equal([Path.Combine(Outside, "secret.txt")], Directory.GetFileSystemEntries(Outside));
        sentinels.AssertUnchanged();
    }

    [Fact]
    public async Task ManagedFileIsSymlink_ReplacedNotWrittenThrough()
    {
        var content = TestTrees.Random(3_000, 1);
        _fx.Tree.Add("a.bin", content);
        await Build("1.0.0");
        var sentinels = SentinelTree.Create(Install, Outside);
        Link(Full("a.bin"), sentinels.OutsidePaths[0], directory: false);

        var client = Client();
        var release = await Load(client, "1.0.0");
        PatchResult result;
        using (sentinels.LockAll())
            result = await client.PatchAsync(Install, release, ct: Ct);

        Assert.True(result.Success);
        Assert.False(InstallPathGuard.IsLink(Full("a.bin")));
        Assert.Equal(content, File.ReadAllBytes(Full("a.bin")));
        sentinels.AssertUnchanged();
    }

    [Fact]
    public async Task Verify_LinkedManagedFiles_ReportedMissingWithoutReading()
    {
        _fx.Tree.Add("a.bin", TestTrees.Random(3_000, 1));
        _fx.Tree.Add("Data/x.bin", TestTrees.Random(2_000, 2));
        await Build("1.0.0");
        var sentinels = SentinelTree.Create(Install, Outside);
        File.Copy(sentinels.OutsidePaths[0], Path.Combine(Outside, "x.bin"));
        Link(Full("Data"), Outside, directory: true);
        // A file symlink needs a privilege on Windows; without one a.bin is simply absent (the junction case still runs).
        if (TestLinks.TryFileSymlink(Full("a.bin"), sentinels.OutsidePaths[0]))
        {
            _links.Add(Full("a.bin"));
            Assert.True(InstallPathGuard.IsLink(Full("a.bin")));
        }

        var client = Client();
        var release = await Load(client, "1.0.0");
        VerifyResult result;
        using (sentinels.LockAll())
        using (new FileStream(Path.Combine(Outside, "x.bin"), FileMode.Open, FileAccess.Read, FileShare.None))
            result = await client.VerifyAsync(Install, release, ct: Ct);

        Assert.Empty(result.Passed);
        Assert.Equal(["Data/x.bin", "a.bin"], result.Failed.Select(f => f.Path).Order(StringComparer.Ordinal));
        Assert.All(result.Failed, f => Assert.Equal(FileStatusType.Missing, f.Status));
        sentinels.AssertUnchanged();
    }

    [Theory]
    [InlineData("lock")]
    [InlineData("state.json.tmp")]
    [InlineData("release.bin.tmp")]
    [InlineData("chunkcache.bin.tmp")]
    [InlineData("journal.json.tmp")]
    [InlineData("staging/staging.json.tmp")]
    [InlineData("staging/slots.log")]
    [InlineData("staging/f000000.part")]
    public async Task Patch_LinkedFileInStateDirectory_RefusedAndTargetUntouched(string name)
    {
        _fx.Tree.Add("art.uop", TestTrees.Random(20_000, 1));
        await Build("1.0.0");
        var client = Client();
        var release = await Load(client, "1.0.0");
        var target = Path.Combine(Outside, "victim.bin");
        var content = TestTrees.Random(3_000, 2);
        File.WriteAllBytes(target, content);
        Directory.CreateDirectory(InstallLayout.StagingDir(Install));
        // A marker for this release, so the staging directory is resumed and not wiped.
        File.WriteAllText(Path.Combine(InstallLayout.StagingDir(Install), "staging.json"),
            $$"""{"manifestSha256":"{{release.ManifestSha256}}","version":"1.0.0"}""");
        // Without the privilege for file symlinks (Windows) a junction of that name still checks the refusal.
        var link = Full(".chunkferry/" + name);
        if (TestLinks.TryFileSymlink(link, target)) _links.Add(link);
        else Link(link, Outside, directory: true);

        var ex = await Record.ExceptionAsync(() => client.PatchAsync(Install, release, null, Ct));

        Assert.Equal([target], Directory.GetFileSystemEntries(Outside));
        Assert.Equal(content, File.ReadAllBytes(target));
        Assert.Equal(".chunkferry/" + name, Assert.IsType<UnsafeInstallPathException>(ex).LinkPath);
        Assert.False(File.Exists(Full("art.uop")));
    }

    [Fact]
    public async Task Patch_LinkedStagingDirectory_RefusedAndTargetUntouched()
    {
        _fx.Tree.Add("art.uop", TestTrees.Random(20_000, 1));
        await Build("1.0.0");
        var client = Client();
        var release = await Load(client, "1.0.0");
        File.WriteAllText(Path.Combine(Outside, "staging.json"),
            $$"""{"manifestSha256":"{{release.ManifestSha256}}","version":"1.0.0"}""");
        Directory.CreateDirectory(InstallLayout.StateDir(Install));
        Link(InstallLayout.StagingDir(Install), Outside, directory: true);

        var ex = await Record.ExceptionAsync(() => client.PatchAsync(Install, release, null, Ct));

        Assert.Equal([Path.Combine(Outside, "staging.json")], Directory.GetFileSystemEntries(Outside));
        Assert.Equal(".chunkferry/staging", Assert.IsType<UnsafeInstallPathException>(ex).LinkPath);
        // The lock was released: once the link is gone the same patch runs.
        TestLinks.RemoveLink(InstallLayout.StagingDir(Install));
        await client.PatchAsync(Install, release, null, Ct);
        Assert.True(File.Exists(Full("art.uop")));
    }
}
