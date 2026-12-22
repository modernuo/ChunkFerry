using PatchSync.Common.Manifest;
using PatchSync.Common.Release;
using PatchSync.Formats.Uop;
using PatchSync.SDK.Client;
using PatchSync.SDK.Commit;
using PatchSync.SDK.Engine;
using PatchSync.SDK.Fetch;
using PatchSync.SDK.Install;
using PatchSync.SDK.Planning;
using PatchSync.SDK.Release;
using PatchSync.Tests.Infrastructure;

namespace PatchSync.Tests.Engine;

/// <summary>
/// A path that changes between a file and a directory across releases (<c>a</c> ↔ <c>a/x</c>), stepped through every
/// release or skipping the one in between. Commit applies deletes first and prunes the directories they empty.
/// </summary>
public sealed class LayoutChangeTests : IDisposable
{
    private readonly ReleaseFixture _fx = new();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private string Install => Path.Combine(_fx.Tree.Root, "install");
    private string Full(string relative) => Path.Combine(Install, relative.Replace('/', Path.DirectorySeparatorChar));
    private string Source(string relative) => Path.Combine(_fx.Tree.Source, relative.Replace('/', Path.DirectorySeparatorChar));

    private static readonly byte[] Keep = TestTrees.Random(4_000, 1);
    private static readonly byte[] Content = TestTrees.Random(30_000, 2);

    public void Dispose() => _fx.Dispose();

    private static ManagedSet Managed(string mode) => mode == "rules" ? UopPresets.VanillaUo : ManagedSet.Exact;

    private PatchSyncClient Client() => new(_fx.Storage, new PatchClientOptions
    {
        RequireSignature = false,
        ManifestVerifier = UnsignedManifestVerifier.Instance,
        Retry = EngineScenario.NoDelayRetry,
        MaxConcurrency = 2,
    });

    private Task<LoadedRelease> Load(string version) =>
        ManifestLoader.LoadAsync(_fx.Storage, ReleaseFixture.Prefix(version), version, UnsignedManifestVerifier.Instance, Ct);

    private Task<PatchResult> Patch(string version, PatchEngine? engine = null) =>
        PatchWith(engine ?? Engine(), version);

    private async Task<PatchResult> PatchWith(PatchEngine engine, string version) =>
        await engine.PatchAsync(Install, await Load(version), null, Ct);

    private PatchEngine Engine(IPatchFaultHook? hook = null) => new(_fx.Storage, new PatchEngineOptions
    {
        MaxConcurrency = 2,
        Fetch = new ChunkFetcherOptions { Retry = EngineScenario.NoDelayRetry },
        FreeSpaceProbe = _ => long.MaxValue,
        FaultHook = hook,
    });

    /// <summary>v1 lists <paramref name="v1Path"/>, v2 drops it (tombstone), v3 lists <paramref name="v3Path"/>.</summary>
    private async Task BuildThreeAsync(string mode, string v1Path, string v3Path, byte[]? v3Content = null)
    {
        _fx.Tree.Add("keep.bin", Keep);
        _fx.Tree.Add(v1Path, Content);
        var v1 = await _fx.BuildAsync("1.0.0", managed: Managed(mode));
        File.Delete(Source(v1Path));
        if (v1Path.Contains('/')) Directory.Delete(Source(v1Path[..v1Path.IndexOf('/')]), recursive: true);
        var v2 = await _fx.BuildAsync("2.0.0", managed: Managed(mode), previous: v1.Manifest);
        Assert.Equal(UpdateStrategy.Delete, v2.Manifest.Files.Single(f => f.Path == v1Path).Strategy);
        _fx.Tree.Add(v3Path, v3Content ?? TestTrees.Random(20_000, 3));
        var v3 = await _fx.BuildAsync("3.0.0", managed: Managed(mode), previous: v2.Manifest);
        Assert.DoesNotContain(v3.Manifest.Files, f => f.Path == v1Path);
    }

    [Theory]
    [InlineData("exact")]
    [InlineData("rules")]
    public async Task FileToDirectory_SteppedReleases_Converges(string mode)
    {
        await BuildThreeAsync(mode, "a", "a/x");

        await Patch("1.0.0");
        Assert.True(File.Exists(Full("a")));
        await Patch("2.0.0");
        Assert.False(File.Exists(Full("a")));
        await Patch("3.0.0");

        Assert.Equal(File.ReadAllBytes(Source("a/x")), File.ReadAllBytes(Full("a/x")));
        Assert.Equal(Keep, File.ReadAllBytes(Full("keep.bin")));
    }

    [Theory]
    [InlineData("exact")]
    [InlineData("rules")]
    public async Task DirectoryToFile_SteppedReleases_Converges(string mode)
    {
        await BuildThreeAsync(mode, "a/b/x", "a");

        await Patch("1.0.0");
        await Patch("2.0.0");
        Assert.False(Directory.Exists(Full("a")), "the deletes prune the directories they empty");
        Assert.True(Directory.Exists(InstallLayout.StateDir(Install)));
        // An older client (or a crash) left an empty directory behind: the commit removes it before the move.
        Directory.CreateDirectory(Full("a"));
        await Patch("3.0.0");

        Assert.Equal(File.ReadAllBytes(Source("a")), File.ReadAllBytes(Full("a")));
        Assert.Equal(Keep, File.ReadAllBytes(Full("keep.bin")));
    }

    [Theory]
    [InlineData("exact")]
    [InlineData("rules")]
    public async Task VersionSkip_FileToDirectory_ManagedFileDeleted(string mode)
    {
        // a/x has a's content: in rules mode a (managed, still in scope) is indexed and its bytes are reused, then a
        // is deleted before the move. In exact mode a is out of scope, so it is not read, but still deleted.
        await BuildThreeAsync(mode, "a", "a/x", Content);
        await Patch("1.0.0");
        Assert.True(File.Exists(Full("a")));

        var result = await Patch("3.0.0"); // 2.0.0 skipped

        Assert.True(result.Success);
        Assert.Equal(1, result.FilesDeleted);
        Assert.Equal(Content, File.ReadAllBytes(Full("a/x")));
        Assert.Equal(Keep, File.ReadAllBytes(Full("keep.bin")));
        if (mode == "rules") Assert.Equal(Content.Length, result.BytesFromLocal);
        else Assert.Equal(0, result.BytesFromLocal);
        Assert.DoesNotContain("a", (await InstallState.LoadAsync(Install, Ct)).State.ManagedFiles);
    }

    [Theory]
    [InlineData("exact")]
    [InlineData("rules")]
    public async Task VersionSkip_DirectoryToFile_ManagedTreeDeleted(string mode)
    {
        // a/b/x has a's content: in rules mode it is indexed and reused, then deleted (and a/b, a pruned) before the move.
        await BuildThreeAsync(mode, "a/b/x", "a", Content);
        await Patch("1.0.0");
        Assert.True(File.Exists(Full("a/b/x")));

        var result = await Patch("3.0.0"); // 2.0.0 skipped

        Assert.Equal(1, result.FilesDeleted);
        Assert.Equal(Content, File.ReadAllBytes(Full("a")));
        Assert.Equal(Keep, File.ReadAllBytes(Full("keep.bin")));
        Assert.Equal(mode == "rules" ? Content.Length : 0, result.BytesFromLocal);
        Assert.DoesNotContain("a/b/x", (await InstallState.LoadAsync(Install, Ct)).State.ManagedFiles);
    }

    [Theory]
    [InlineData("exact")]
    [InlineData("rules")]
    public async Task VersionSkip_DirectoryToFile_PlayerFileInside_ConflictsNothingChanged(string mode)
    {
        await BuildThreeAsync(mode, "a/b/x", "a");
        await Patch("1.0.0");
        File.WriteAllText(Full("a/player.txt"), "player");

        var ex = await Assert.ThrowsAsync<InstallPathConflictException>(() => Patch("3.0.0"));

        Assert.Equal("a", ex.Path);
        Assert.Equal(Content, File.ReadAllBytes(Full("a/b/x")));
        Assert.Equal("player", File.ReadAllText(Full("a/player.txt")));
        Assert.False(File.Exists(InstallLayout.JournalPath(Install)));
        Assert.Equal("1.0.0", (await InstallState.LoadAsync(Install, Ct)).State.Version);
    }

    [Fact]
    public async Task VersionSkip_DirectoryToFile_LinkInside_ConflictsNothingChanged()
    {
        await BuildThreeAsync("exact", "a/b/x", "a");
        await Patch("1.0.0");
        var outside = Path.Combine(_fx.Tree.Root, "outside");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "secret.txt"), "secret");
        var link = Full("a/link");
        if (!TestLinks.TryDirectoryLink(link, outside)) Assert.Skip("Cannot create a directory link here (no privilege).");
        try
        {
            Assert.True(InstallPathGuard.IsLink(link));

            await Assert.ThrowsAsync<InstallPathConflictException>(() => Patch("3.0.0"));

            Assert.Equal(Content, File.ReadAllBytes(Full("a/b/x")));
            Assert.Equal("secret", File.ReadAllText(Path.Combine(outside, "secret.txt")));
            Assert.False(File.Exists(InstallLayout.JournalPath(Install)));
        }
        finally
        {
            TestLinks.RemoveLink(link);
        }
    }

    [Fact]
    public async Task VersionSkip_DirectoryToFile_CrashAfterDelete_RerunConverges()
    {
        await BuildThreeAsync("rules", "a/b/x", "a", Content);
        await Patch("1.0.0");

        await Assert.ThrowsAsync<SimulatedCrash>(() => Patch("3.0.0", Engine(HookAt.Crash(FaultPoints.Delete, 1))));
        Assert.False(File.Exists(Full("a/b/x")));
        Assert.True(File.Exists(InstallLayout.JournalPath(Install)));
        var bundleRequests = BundleRequests();

        await Patch("3.0.0");

        Assert.Equal(bundleRequests, BundleRequests()); // the rerun only finishes the journal

        Assert.Equal(Content, File.ReadAllBytes(Full("a")));
        Assert.False(File.Exists(InstallLayout.JournalPath(Install)));
        Assert.Equal("3.0.0", (await InstallState.LoadAsync(Install, Ct)).State.Version);
    }

    private int BundleRequests() => _fx.Cdn.Requests.Count(r => r.Path.Contains("/bundles/", StringComparison.Ordinal));

    /// <summary>Rewrites the install state's managed paths (simulates a recorded spelling that differs on disk).</summary>
    private async Task RecordManagedAsync(params string[] paths)
    {
        var (state, _) = await InstallState.LoadAsync(Install, Ct);
        await (state with { ManagedFiles = paths }).SaveAsync(Install, Ct);
    }

    [Theory]
    [InlineData("a/b/x", "a", "a/b/X")] // directory -> file: the file under a is not recorded with its on-disk name
    [InlineData("a", "a/x", "A")]       // file -> directory: the blocking file is not recorded with its on-disk name
    public async Task VersionSkip_RecordedCaseDiffersFromDisk_ConflictsNothingChanged(string v1Path, string v3Path, string recorded)
    {
        // Covered-ness compares on-disk names ordinally: a case variant (a player's file on a case-sensitive file
        // system, or a mismatch on a case-insensitive one) is never deleted; the conflict is reported before any change.
        await BuildThreeAsync("exact", v1Path, v3Path, Content);
        await Patch("1.0.0");
        await RecordManagedAsync("keep.bin", recorded);

        await Assert.ThrowsAsync<InstallPathConflictException>(() => Patch("3.0.0"));

        Assert.Equal(Content, File.ReadAllBytes(Full(v1Path)));
        Assert.False(File.Exists(InstallLayout.JournalPath(Install)));
        Assert.Equal("1.0.0", (await InstallState.LoadAsync(Install, Ct)).State.Version);
    }

    [Fact]
    public async Task VersionSkip_PlayerCaseVariantBesideManagedFile_ConflictsNothingChanged()
    {
        await BuildThreeAsync("exact", "a/b/x", "a", Content);
        await Patch("1.0.0");
        File.WriteAllText(Full("a/b/X"), "player");
        if (Directory.GetFiles(Full("a/b")).Length != 2)
            Assert.Skip("This file system is case-insensitive: a/b/X and a/b/x are the same file.");

        await Assert.ThrowsAsync<InstallPathConflictException>(() => Patch("3.0.0"));

        Assert.Equal(Content, File.ReadAllBytes(Full("a/b/x")));
        Assert.Equal("player", File.ReadAllText(Full("a/b/X")));
        Assert.False(File.Exists(InstallLayout.JournalPath(Install)));
    }

    [Fact]
    public async Task VersionSkip_UnmanagedBlockingFile_ConflictsNothingChanged()
    {
        _fx.Tree.Add("keep.bin", Keep);
        await _fx.BuildAsync("1.0.0");
        _fx.Tree.Add("a/x", Content);
        await _fx.BuildAsync("3.0.0");
        await Patch("1.0.0");
        File.WriteAllText(Full("a"), "player");

        var ex = await Assert.ThrowsAsync<InstallPathConflictException>(() => Patch("3.0.0"));

        Assert.Equal("a/x", ex.Path);
        Assert.Equal("a", ex.Existing);
        Assert.Equal("player", File.ReadAllText(Full("a")));
        Assert.False(File.Exists(InstallLayout.JournalPath(Install)));
        Assert.Equal("1.0.0", (await InstallState.LoadAsync(Install, Ct)).State.Version);
    }

    [Fact]
    public async Task VersionSkip_CrashAfterDelete_RerunConverges()
    {
        await BuildThreeAsync("rules", "a", "a/x", Content);
        await Patch("1.0.0");

        // Deletes run first: the crash leaves a deleted and a/x not yet moved; the journal finishes it.
        await Assert.ThrowsAsync<SimulatedCrash>(() => Patch("3.0.0", Engine(HookAt.Crash(FaultPoints.Delete, 1))));
        Assert.False(File.Exists(Full("a")));
        Assert.False(File.Exists(Full("a/x")));
        Assert.True(File.Exists(InstallLayout.JournalPath(Install)));
        var bundleRequests = BundleRequests();

        await Patch("3.0.0");

        Assert.Equal(bundleRequests, BundleRequests()); // the rerun only finishes the journal

        Assert.Equal(Content, File.ReadAllBytes(Full("a/x")));
        Assert.False(File.Exists(InstallLayout.JournalPath(Install)));
        Assert.Equal("3.0.0", (await InstallState.LoadAsync(Install, Ct)).State.Version);
    }

    [Fact]
    public async Task Replay_PrunesOnlyEmptyParents()
    {
        Directory.CreateDirectory(Full("a/b"));
        File.WriteAllText(Full("a/b/x.bin"), "x");
        File.WriteAllText(Full("a/player.txt"), "player");
        var journal = new CommitJournal(CommitJournal.CurrentSchema, "2.0", new string('2', 64), [], ["a/b/x.bin"],
            new InstallState { Version = "2.0", ManifestSha256 = new string('2', 64) }, ManagedSet.Exact);
        await CommitJournalStore.WriteAsync(Install, journal, Ct);

        await JournalReplayer.ReplayIfPresentAsync(Install, cache: null, new List<PatchWarning>());

        Assert.False(Directory.Exists(Full("a/b")));
        Assert.Equal("player", File.ReadAllText(Full("a/player.txt"))); // a is not empty: kept
        Assert.True(Directory.Exists(InstallLayout.StateDir(Install)));
    }
}
