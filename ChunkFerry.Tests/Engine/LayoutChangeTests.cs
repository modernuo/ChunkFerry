using ChunkFerry.Common.Manifest;
using ChunkFerry.Common.Release;
using ChunkFerry.Formats.Uop;
using ChunkFerry.SDK.Client;
using ChunkFerry.SDK.Commit;
using ChunkFerry.SDK.Engine;
using ChunkFerry.SDK.Fetch;
using ChunkFerry.SDK.Install;
using ChunkFerry.SDK.Planning;
using ChunkFerry.SDK.Release;
using ChunkFerry.Tests.Infrastructure;

namespace ChunkFerry.Tests.Engine;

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

    private ChunkFerryClient Client() => new(_fx.Storage, new PatchClientOptions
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
        // A crash left an empty directory behind: the commit removes it before the move.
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
        // a/x has a's content: a is indexed and its bytes are reused, then a is deleted before the move.
        await BuildThreeAsync(mode, "a", "a/x", Content);
        await Patch("1.0.0");
        Assert.True(File.Exists(Full("a")));

        var result = await Patch("3.0.0"); // 2.0.0 skipped

        Assert.True(result.Success);
        Assert.Equal(1, result.FilesDeleted);
        Assert.Equal(Content, File.ReadAllBytes(Full("a/x")));
        Assert.Equal(Keep, File.ReadAllBytes(Full("keep.bin")));
        Assert.Equal(Content.Length, result.BytesFromLocal);
        Assert.DoesNotContain("a", (await InstallState.LoadAsync(Install, Ct)).State.ManagedFiles);
    }

    [Theory]
    [InlineData("exact")]
    [InlineData("rules")]
    public async Task VersionSkip_DirectoryToFile_ManagedTreeDeleted(string mode)
    {
        // a/b/x has a's content: it is indexed and reused, then deleted (and a/b, a pruned) before the move.
        await BuildThreeAsync(mode, "a/b/x", "a", Content);
        await Patch("1.0.0");
        Assert.True(File.Exists(Full("a/b/x")));

        var result = await Patch("3.0.0"); // 2.0.0 skipped

        Assert.Equal(1, result.FilesDeleted);
        Assert.Equal(Content, File.ReadAllBytes(Full("a")));
        Assert.Equal(Keep, File.ReadAllBytes(Full("keep.bin")));
        Assert.Equal(Content.Length, result.BytesFromLocal);
        Assert.DoesNotContain("a/b/x", (await InstallState.LoadAsync(Install, Ct)).State.ManagedFiles);
    }

    [Theory]
    [InlineData("Data/a.bin", "data", true)]
    [InlineData("Assets/Data/a.bin", "assets/data", false)]
    public async Task VersionSkip_DirectoryToFile_DifferentCaseOnSameDirectory_Converges(string old, string target, bool channel)
    {
        await BuildThreeAsync("exact", old, target, Content);
        if (channel) await PatchFromChannel("1.0.0", 1);
        else await Patch("1.0.0");
        if (!Directory.Exists(Full(target))) Assert.Skip("The two names are distinct on this file system.");

        // A channel already plans the omitted file's deletion. A numbered release must discover the blocker.
        var result = channel ? await PatchFromChannel("3.0.0", 3) : await Patch("3.0.0");

        Assert.Equal(1, result.FilesDeleted);
        Assert.Equal(Content, File.ReadAllBytes(Full(target)));
        Assert.Equal(Keep, File.ReadAllBytes(Full("keep.bin")));
        Assert.DoesNotContain(old, (await InstallState.LoadAsync(Install, Ct)).State.ManagedFiles);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task VersionSkip_DirectoryToFile_ManyDistinctSubdirectories_Converges(bool channel)
    {
        _fx.Tree.Add("keep.bin", Keep);
        for (int i = 0; i < 40; i++) _fx.Tree.Add($"Data/{i}/sub/item", TestTrees.Random(256, i));
        var v1 = await _fx.BuildAsync("1.0.0");
        Directory.Delete(Source("Data"), recursive: true);
        var v2 = await _fx.BuildAsync("2.0.0", previous: v1.Manifest);
        _fx.Tree.Add("Data", Content);
        await _fx.BuildAsync("3.0.0", previous: v2.Manifest);
        if (channel) await PatchFromChannel("1.0.0", 1);
        else await Patch("1.0.0");

        var result = channel ? await PatchFromChannel("3.0.0", 3) : await Patch("3.0.0");

        Assert.Equal(40, result.FilesDeleted);
        Assert.Equal(Content, File.ReadAllBytes(Full("Data")));
        Assert.Equal(Keep, File.ReadAllBytes(Full("keep.bin")));
    }

    [Fact]
    public async Task VersionSkip_DirectoryToFile_ModifiedChild_ConflictsNothingChanged()
    {
        await BuildThreeAsync("exact", "Data/a.bin", "Data");
        await PatchFromChannel("1.0.0", 1);
        File.WriteAllText(Full("Data/a.bin"), "player");

        await Assert.ThrowsAsync<InstallPathConflictException>(() => PatchFromChannel("3.0.0", 3));

        Assert.Equal("player", File.ReadAllText(Full("Data/a.bin")));
        Assert.False(File.Exists(InstallLayout.JournalPath(Install)));
        Assert.Equal("1.0.0", (await InstallState.LoadAsync(Install, Ct)).State.Version);
    }

    [Fact]
    public async Task VersionSkip_DirectoryToFile_CaseSensitiveDisk_DistinctDirectoryBlocks()
    {
        NeedCaseSensitiveInstall();
        await BuildThreeAsync("exact", "Data/a.bin", "data");
        await PatchFromChannel("1.0.0", 1);
        Directory.CreateDirectory(Full("data"));
        File.WriteAllBytes(Full("data/a.bin"), Content); // same bytes and leaf name, different directory

        await Assert.ThrowsAsync<InstallPathConflictException>(() => PatchFromChannel("3.0.0", 3));

        Assert.Equal(["Data/a.bin", "data/a.bin", "keep.bin"], InstalledFiles());
        Assert.False(File.Exists(InstallLayout.JournalPath(Install)));
        Assert.Equal("1.0.0", (await InstallState.LoadAsync(Install, Ct)).State.Version);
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

    /// <summary>Makes the install folder case-sensitive (Windows can do that per folder), or skips the test.</summary>
    private void NeedCaseSensitiveInstall()
    {
        Directory.CreateDirectory(Install);
        if (OperatingSystem.IsWindows())
        {
            using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("fsutil",
                ["file", "setCaseSensitiveInfo", Install, "enable"]) { RedirectStandardOutput = true, RedirectStandardError = true });
            p!.StandardOutput.ReadToEnd();
            p.WaitForExit();
        }
        File.WriteAllText(Full("probe"), "");
        var sensitive = !File.Exists(Full("PROBE"));
        File.Delete(Full("probe"));
        if (!sensitive) Assert.Skip("This folder is case-insensitive.");
    }

    /// <summary>v1 lists <paramref name="before"/>, v2 lists the same file as <paramref name="after"/>, v3 neither.</summary>
    private async Task BuildRenameAsync(string mode, string before, string after, bool changed)
    {
        _fx.Tree.Add("keep.bin", Keep);
        _fx.Tree.Add(before, Content);
        var v1 = await _fx.BuildAsync("1.0.0", managed: Managed(mode));
        Remove(before);
        _fx.Tree.Add(after, changed ? TestTrees.Random(20_000, 3) : Content);
        var v2 = await _fx.BuildAsync("2.0.0", managed: Managed(mode), previous: v1.Manifest);
        Assert.Equal([after, "keep.bin"], v2.Manifest.Files.Select(f => f.Path).Order(StringComparer.Ordinal));
        Remove(after);
        await _fx.BuildAsync("3.0.0", managed: Managed(mode), previous: v2.Manifest);

        void Remove(string path)
        {
            File.Delete(Source(path));
            if (path.Contains('/')) Directory.Delete(Source(path[..path.IndexOf('/')]), recursive: true);
        }
    }

    private string[] InstalledFiles() => [.. Directory.EnumerateFiles(Install, "*", SearchOption.AllDirectories)
        .Select(f => Path.GetRelativePath(Install, f).Replace('\\', '/')).Where(f => !f.StartsWith(".chunkferry/", StringComparison.Ordinal))
        .Order(StringComparer.Ordinal)];

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RespelledFileThenFolder_CaseSensitiveDisk_PlayersFileInTheWay_IsNeverDeleted(bool playersFile)
    {
        NeedCaseSensitiveInstall();
        await BuildThreeAsync("exact", "a", "A/x");
        await PatchFromChannel("1.0.0", 1);
        if (playersFile) File.WriteAllText(Full("A"), "player");

        if (playersFile) await Assert.ThrowsAsync<InstallPathConflictException>(() => PatchFromChannel("3.0.0", 3));
        else await PatchFromChannel("3.0.0", 3);

        Assert.Equal(playersFile ? ["A", "a", "keep.bin"] : ["A/x", "keep.bin"], InstalledFiles());
        if (playersFile) Assert.Equal("player", File.ReadAllText(Full("A")));
    }

    private async Task<PatchResult> PatchFromChannel(string version, long sequence) =>
        await Engine().PatchAsync(Install, await Load(version) with { ChannelId = "prod", ChannelSequence = sequence }, null, Ct);

    [Theory]
    [InlineData("exact", "Art.bin", "art.bin", true)]
    [InlineData("exact", "Art.bin", "art.bin", false)]
    [InlineData("rules", "Data/Art.bin", "data/art.bin", true)]
    public async Task CaseRename_CaseSensitiveDisk_DeletesTheOldSpelling(string mode, string before, string after, bool changed)
    {
        NeedCaseSensitiveInstall();
        await BuildRenameAsync(mode, before, after, changed);
        await Patch("1.0.0");

        var result = await Patch("2.0.0");

        Assert.Equal([after, "keep.bin"], InstalledFiles());
        Assert.Equal(changed ? TestTrees.Random(20_000, 3) : Content, File.ReadAllBytes(Full(after)));
        Assert.Equal(1, result.FilesDeleted);
        Assert.Empty(result.Warnings);
        if (before.Contains('/')) Assert.DoesNotContain(Directory.GetDirectories(Install), d => Path.GetFileName(d) == "Data");
    }

    [Theory]
    [InlineData(FaultPoints.JournalWritten)]
    [InlineData(FaultPoints.Move)]
    [InlineData(FaultPoints.StateSaved)]
    public async Task CaseRename_CaseSensitiveDisk_CrashDuringTheCommit_Converges(string point)
    {
        NeedCaseSensitiveInstall();
        await BuildRenameAsync("exact", "Art.bin", "art.bin", changed: true);
        await Patch("1.0.0");
        await Assert.ThrowsAsync<SimulatedCrash>(() => Patch("2.0.0", Engine(HookAt.Crash(point, 1))));

        await Patch("2.0.0");

        Assert.Equal(["art.bin", "keep.bin"], InstalledFiles());
    }

    [Theory]
    [InlineData(null)]
    [InlineData(FaultPoints.StateSaved)]
    public async Task CaseRename_CaseSensitiveDisk_StagedFileDamagedAfterACrash_DeletesTheOldSpelling(string? secondCrash)
    {
        NeedCaseSensitiveInstall();
        await BuildRenameAsync("exact", "Art.bin", "art.bin", changed: true);
        await Patch("1.0.0");
        await Assert.ThrowsAsync<SimulatedCrash>(() => Patch("2.0.0", Engine(HookAt.Crash(FaultPoints.JournalWritten, 1))));
        File.WriteAllText(Directory.GetFiles(InstallLayout.StagingDir(Install), "*.part").Single(), "damaged");
        if (secondCrash is not null)
            await Assert.ThrowsAsync<SimulatedCrash>(() => Patch("2.0.0", Engine(HookAt.Crash(secondCrash, 1))));

        await Patch("2.0.0");

        Assert.Equal(["art.bin", "keep.bin"], InstalledFiles());
        Assert.Equal(TestTrees.Random(20_000, 3), File.ReadAllBytes(Full("art.bin")));
    }

    [Fact]
    public async Task CaseRename_CaseSensitiveDisk_BothPresentAndNothingToDownload_DeletesTheOldSpelling()
    {
        NeedCaseSensitiveInstall();
        await BuildRenameAsync("exact", "Art.bin", "art.bin", changed: false);
        await Patch("1.0.0");
        File.WriteAllBytes(Full("art.bin"), Content);

        await Patch("2.0.0");

        Assert.Equal(["art.bin", "keep.bin"], InstalledFiles());
    }

    [Fact]
    public async Task CaseRename_CaseSensitiveDisk_EditedOldSpelling_IsKept()
    {
        NeedCaseSensitiveInstall();
        await BuildRenameAsync("exact", "Art.bin", "art.bin", changed: true);
        await Patch("1.0.0");
        File.WriteAllText(Full("Art.bin"), "player");

        var result = await Patch("2.0.0");

        Assert.Equal("player", File.ReadAllText(Full("Art.bin")));
        Assert.Contains(result.Warnings, w => w.Path == "Art.bin" && w.Code == PatchWarningCodes.DroppedFileKept);
        Assert.Equal(TestTrees.Random(20_000, 3), File.ReadAllBytes(Full("art.bin")));
    }

    [Fact]
    public async Task CaseRename_CaseSensitiveDisk_ThenDropped_VersionSkip_DeletesTheOldSpelling()
    {
        NeedCaseSensitiveInstall();
        await BuildRenameAsync("exact", "Art.bin", "art.bin", changed: true);
        await Patch("1.0.0");

        await Patch("3.0.0");

        Assert.Equal(["keep.bin"], InstalledFiles());
    }

    [Theory]
    [InlineData("Art.bin", "art.bin", true)]
    [InlineData("Art.bin", "art.bin", false)]
    [InlineData("Data/Art.bin", "data/art.bin", true)]
    [InlineData("cafe\u0301.bin", "caf\u00E9.bin", true)]
    [InlineData("cafe\u0301.bin", "caf\u00E9.bin", false)]
    public async Task Rename_AnyDisk_LeavesOneFileWithTheNewContent(string before, string after, bool changed)
    {
        await BuildRenameAsync("exact", before, after, changed);
        await Patch("1.0.0");

        await Patch("2.0.0");

        Assert.Equal(2, InstalledFiles().Length);
        Assert.Equal(changed ? TestTrees.Random(20_000, 3) : Content, File.ReadAllBytes(Full(after)));
        Assert.Equal("2.0.0", (await InstallState.LoadAsync(Install, Ct)).State.Version);
        await Patch("3.0.0");
        Assert.Equal(["keep.bin"], InstalledFiles());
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
