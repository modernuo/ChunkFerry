using System.Collections.Concurrent;
using ChunkFerry.Common.Manifest;
using ChunkFerry.SDK.Commit;
using ChunkFerry.SDK.Engine;
using ChunkFerry.SDK.Fetch;
using ChunkFerry.SDK.Install;
using ChunkFerry.SDK.Planning;
using ChunkFerry.SDK.Release;
using ChunkFerry.SDK.Staging;
using ChunkFerry.SDK.Storage;
using ChunkFerry.Tests.Infrastructure;

namespace ChunkFerry.Tests.Engine;

/// <summary>Calls <paramref name="onHit"/>(point, hit number) at every fault point.</summary>
internal sealed class ActionHook(Action<string, int> onHit) : IPatchFaultHook
{
    private readonly ConcurrentDictionary<string, int> _hits = new();

    public void At(string point) => onHit(point, _hits.AddOrUpdate(point, 1, (_, n) => n + 1));
}

public sealed class PatchEngineV2Tests
{
    private static readonly CancellationToken None = CancellationToken.None;

    [Fact]
    public async Task Patch_UpToDate_NoBundleRequests()
    {
        using var s = await EngineScenario.CreateAsync();
        await s.InstallV1Async();
        var before = s.Fx.Cdn.Requests.Count;

        var result = await s.Engine().PatchAsync(s.Install, s.R1, null, None);

        Assert.True(result.Success);
        Assert.Equal(before, s.Fx.Cdn.Requests.Count);
        Assert.Equal(0, result.FilesCommitted);
        Assert.Equal(0, result.BytesDownloaded);
        Assert.False(Directory.Exists(InstallLayout.StagingDir(s.Install)));
        s.AssertTree(s.V1Files);
    }

    [Fact]
    public async Task Patch_SecondInstance_ThrowsInstallLocked()
    {
        using var s = await EngineScenario.CreateAsync();
        await s.InstallV1Async();
        var requests = s.Fx.Cdn.Requests.Count;

        using (InstallLock.Acquire(s.Install))
            await Assert.ThrowsAsync<InstallLockedException>(() => s.Engine().PatchAsync(s.Install, s.R2, null, None));

        Assert.Equal(requests, s.Fx.Cdn.Requests.Count);
        Assert.False(Directory.Exists(InstallLayout.StagingDir(s.Install)));
        Assert.False(File.Exists(InstallLayout.JournalPath(s.Install)));
        s.AssertTree(s.V1Files);
    }

    [Fact]
    public async Task Patch_InsufficientSpace_ThrowsBeforeAnyBundleRequest()
    {
        using var s = await EngineScenario.CreateAsync();
        await s.InstallV1Async();

        var staged = (await s.Engine().PlanOnlyAsync(s.Install, s.R2, null, None)).StagingBytesRequired;
        var needed = staged + DiskSpace.SafetyMargin;

        // One byte short. RequiredBytes is measured before the .part files are allocated, so they count in full.
        var ex = await Assert.ThrowsAsync<InsufficientDiskSpaceException>(() =>
            s.Engine(freeSpace: _ => needed - 1).PatchAsync(s.Install, s.R2, null, None));

        Assert.Equal(needed, ex.Required);
        Assert.Equal(0, s.BundleRequests(EngineScenario.V2));
        Assert.Empty(Directory.GetFiles(InstallLayout.StagingDir(s.Install), "*.part"));
        s.AssertTree(s.V1Files);

        await s.Engine(freeSpace: _ => needed).PatchAsync(s.Install, s.R2, null, None);
        s.AssertTree(s.V2Files);
    }

    [Fact]
    public async Task Patch_TargetBlockedByUnmanagedDirectory_ThrowsBeforeAnyBundleRequest()
    {
        using var s = await EngineScenario.CreateAsync();
        await s.InstallV1Async();
        Directory.CreateDirectory(s.Full("new.bin")); // not managed, so the planner cannot see it
        File.WriteAllText(Path.Combine(s.Full("new.bin"), "player.txt"), "x"); // not empty, so it is not removed

        var ex = await Assert.ThrowsAsync<InstallPathConflictException>(() => s.Engine().PatchAsync(s.Install, s.R2, null, None));

        Assert.Equal("new.bin", ex.Path);
        Assert.Equal(0, s.BundleRequests(EngineScenario.V2));
        Assert.False(File.Exists(InstallLayout.JournalPath(s.Install)));
        Directory.Delete(s.Full("new.bin"), recursive: true);
        s.AssertTree(s.V1Files);
    }

    [Fact]
    public async Task Patch_LocalFileChangedDuringStaging_StillCorrect()
    {
        using var s = await EngineScenario.CreateAsync();
        await s.InstallV1Async();
        // orig.bin is the local source of moved/renamed.bin; the player rewrites it after the first local copy.
        int checkpoints = 0;
        var hook = new ActionHook((point, hit) =>
        {
            if (point == FaultPoints.Checkpoint) checkpoints = hit;
            if (point != FaultPoints.LocalCopied || hit != 1) return;
            using var fs = new FileStream(s.Full("orig.bin"), FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            fs.Write(TestTrees.Random((int)fs.Length, 99));
        });

        var result = await s.Engine(hook, maxConcurrency: 1).PatchAsync(s.Install, s.R2, null, None);

        // v2 no longer has orig.bin, but the player's edit is kept.
        s.AssertTree(new Dictionary<string, byte[]>(s.V2Files) { ["orig.bin"] = TestTrees.Random(s.V1Files["orig.bin"].Length, 99) });
        Assert.Contains(result.Warnings, w => w.Code == PatchWarningCodes.DroppedFileKept && w.Path == "orig.bin");
        var renamed = s.R2.Chunks.GetFileChunks(s.FileIndex(s.R2, EngineScenario.RenamedPath)).ToArray();
        Assert.NotEmpty(renamed.Intersect(result.FetchedChunks));
        // The demoted slots joined the main fetch (Replan); the file-level refetch safety net was not needed.
        Assert.Equal(1, checkpoints);
    }

    [Fact]
    public async Task Patch_StaleChunkCache_SameSizeAndMtime_StillCorrect()
    {
        using var s = await EngineScenario.CreateAsync();
        var time = new ManualTimeProvider(DateTimeOffset.UtcNow.AddHours(1));
        await s.InstallV1Async(time: time);
        // Same size, same mtime, different bytes: the cache entry for orig.bin is stale but looks valid.
        var orig = s.Full("orig.bin");
        var mtime = File.GetLastWriteTimeUtc(orig);
        File.WriteAllBytes(orig, TestTrees.Random(s.V1Files["orig.bin"].Length, 98));
        File.SetLastWriteTimeUtc(orig, mtime);

        long hashed = -1;
        var progress = new SyncProgress<PatchEngineProgress>(p =>
        {
            if (p.Phase == PatchEnginePhase.Indexing) Interlocked.Exchange(ref hashed, p.BytesHashed);
        });
        var result = await s.Engine(time: time).PatchAsync(s.Install, s.R2, progress, None);

        Assert.Equal(0, hashed); // the stale entry was trusted by the index...
        // ...but the local copy's re-hash caught it, and the edited file is not deleted
        s.AssertTree(new Dictionary<string, byte[]>(s.V2Files) { ["orig.bin"] = TestTrees.Random(s.V1Files["orig.bin"].Length, 98) });
        var renamed = s.R2.Chunks.GetFileChunks(s.FileIndex(s.R2, EngineScenario.RenamedPath)).ToArray();
        Assert.Subset(result.FetchedChunks.ToHashSet(), renamed.ToHashSet());
    }

    [Theory]
    [InlineData(UpdateStrategy.CreateOnly, false)]
    [InlineData(UpdateStrategy.UpdateIfNotModified, false)]
    [InlineData(UpdateStrategy.UpdateIfNotModified, true)]
    public async Task Patch_PlayerFileWrittenDuringTheDownload_IsKept(UpdateStrategy strategy, bool installed)
    {
        using var s = await EngineScenario.CreateAsync();
        (string, UpdateStrategy)[] overrides = [("orig.bin", UpdateStrategy.Delete), ("old.bin", UpdateStrategy.Delete), ("player.ini", strategy)];
        s.Fx.Tree.Add("player.ini", "first"u8.ToArray());
        await s.Fx.BuildAsync("3.0", strategyOverrides: overrides);
        s.Fx.Tree.Add("player.ini", "second"u8.ToArray());
        await s.Fx.BuildAsync("4.0", strategyOverrides: overrides);
        await s.Engine().PatchAsync(s.Install, installed ? await s.LoadAsync("3.0") : s.R1, null, None);
        var hook = new ActionHook((point, hit) =>
        {
            if (point == FaultPoints.FileVerified && hit == 1) File.WriteAllText(s.Full("player.ini"), "mine");
        });

        var release = await s.LoadAsync("4.0");
        var result = await s.Engine(hook).PatchAsync(s.Install, release, null, None);

        Assert.Equal("mine", File.ReadAllText(s.Full("player.ini")));
        Assert.Contains(result.Warnings, w => w.Path == "player.ini");
        // The next run neither trusts a wrong cache entry nor overwrites it.
        await s.Engine().PatchAsync(s.Install, release, null, None);
        Assert.Equal("mine", File.ReadAllText(s.Full("player.ini")));
    }

    [Theory]
    [InlineData(UpdateStrategy.CreateOnly, false)]
    [InlineData(UpdateStrategy.UpdateIfNotModified, false)]
    [InlineData(UpdateStrategy.UpdateIfNotModified, true)]
    public async Task Patch_PlayerFileWrittenAfterACrashDuringTheCommit_IsKept(UpdateStrategy strategy, bool installed)
    {
        using var s = await EngineScenario.CreateAsync();
        (string, UpdateStrategy)[] overrides = [("orig.bin", UpdateStrategy.Delete), ("old.bin", UpdateStrategy.Delete), ("player.ini", strategy)];
        s.Fx.Tree.Add("player.ini", "first"u8.ToArray());
        await s.Fx.BuildAsync("3.0", strategyOverrides: overrides);
        s.Fx.Tree.Add("player.ini", "second"u8.ToArray());
        await s.Fx.BuildAsync("4.0", strategyOverrides: overrides);
        await s.Engine().PatchAsync(s.Install, installed ? await s.LoadAsync("3.0") : s.R1, null, None);
        var release = await s.LoadAsync("4.0");
        await Assert.ThrowsAsync<SimulatedCrash>(() =>
            s.Engine(HookAt.Crash(FaultPoints.JournalWritten, 1)).PatchAsync(s.Install, release, null, None));
        File.WriteAllText(s.Full("player.ini"), "mine");

        var result = await s.Engine().PatchAsync(s.Install, release, null, None);

        Assert.Equal("mine", File.ReadAllText(s.Full("player.ini")));
        Assert.Contains(result.Warnings, w => w.Path == "player.ini" && w.Code == PatchWarningCodes.ChangedDuringUpdate);
        Assert.Equal("4.0", (await InstallState.LoadAsync(s.Install, None)).State.Version);
    }

    [Fact]
    public async Task Patch_Cancelled_BeforeJournal_NothingCommitted_ThenResumes()
    {
        using var s = await EngineScenario.CreateAsync();
        await s.InstallV1Async();
        using var cts = new CancellationTokenSource();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            s.Engine(new HookAt(FaultPoints.FileVerified, 1, cts.Cancel)).PatchAsync(s.Install, s.R2, null, cts.Token));

        s.AssertTree(s.V1Files);
        Assert.False(File.Exists(InstallLayout.JournalPath(s.Install)));
        Assert.NotEmpty(Directory.GetFiles(InstallLayout.StagingDir(s.Install), "*.part"));

        var requests = s.BundleRequests(EngineScenario.V2);
        var result = await s.Engine().PatchAsync(s.Install, s.R2, null, None);

        Assert.Equal(requests, s.BundleRequests(EngineScenario.V2)); // every slot was resumed
        Assert.Empty(result.FetchedChunks);
        Assert.Equal(result.Summary.StagingBytesRequired, result.BytesResumed);
        s.AssertTree(s.V2Files);
    }

    [Fact]
    public async Task Patch_CancelledAfterJournal_CommitCompletes()
    {
        using var s = await EngineScenario.CreateAsync();
        await s.InstallV1Async();
        using var cts = new CancellationTokenSource();

        var result = await s.Engine(new HookAt(FaultPoints.JournalWritten, 1, cts.Cancel)).PatchAsync(s.Install, s.R2, null, cts.Token);

        Assert.True(cts.IsCancellationRequested);
        Assert.True(result.Success);
        s.AssertTree(s.V2Files);
        Assert.False(File.Exists(InstallLayout.JournalPath(s.Install)));
        Assert.Equal(EngineScenario.V2, (await InstallState.LoadAsync(s.Install, None)).State.Version);
    }

    [Fact]
    public async Task Patch_UpdatesChunkCache_NextRunHashesNothing()
    {
        using var s = await EngineScenario.CreateAsync();
        // Ahead of the file mtimes, so the cache's racy-entry rule keeps the entries.
        var time = new ManualTimeProvider(DateTimeOffset.UtcNow.AddHours(1));
        await s.InstallV1Async(time: time);
        await s.Engine(time: time).PatchAsync(s.Install, s.R2, null, None);
        var requests = s.Fx.Cdn.Requests.Count;

        var indexing = new List<PatchEngineProgress>();
        var progress = new SyncProgress<PatchEngineProgress>(p =>
        {
            if (p.Phase == PatchEnginePhase.Indexing) lock (indexing) indexing.Add(p);
        });
        await s.Engine(time: time).PatchAsync(s.Install, s.R2, progress, None);

        Assert.Equal(requests, s.Fx.Cdn.Requests.Count);
        Assert.NotEmpty(indexing);
        // Every listed path is indexed, the tombstones included.
        Assert.Equal(s.R2.Manifest.Files.Count, indexing.Max(p => p.FilesComplete));
        Assert.All(indexing, p => Assert.Equal(0, p.BytesHashed));
    }

    [Fact]
    public async Task Patch_ChunkCacheHashDamaged_UnmodifiedFileIsStillUpdated()
    {
        using var fx = new ReleaseFixture();
        var install = Path.Combine(fx.Tree.Root, "install");
        var engine = new PatchEngine(fx.Storage, new PatchEngineOptions { Time = new ManualTimeProvider(DateTimeOffset.UtcNow.AddHours(1)) });
        async Task Patch(string version, byte[] content)
        {
            fx.Tree.Add("options.cfg", content);
            await fx.BuildAsync(version, strategyOverrides: [("options.cfg", UpdateStrategy.UpdateIfNotModified)]);
            await engine.PatchAsync(install, await ManifestLoader.LoadAsync(fx.Storage, ReleaseFixture.Prefix(version), version, UnsignedManifestVerifier.Instance, None), null, None);
        }
        var first = TestTrees.Random(100, 1);
        await Patch("1.0.0", first);
        await Patch("1.0.0", first); // the cache now lists the file
        var cache = File.ReadAllBytes(InstallLayout.ChunkCachePath(install));
        var hash = cache.AsSpan().IndexOf(System.Security.Cryptography.SHA256.HashData(first));
        Assert.True(hash > 0);
        cache[hash] ^= 0xFF;
        File.WriteAllBytes(InstallLayout.ChunkCachePath(install), cache);

        await Patch("2.0.0", TestTrees.Random(100, 2));

        Assert.Equal(TestTrees.Random(100, 2), File.ReadAllBytes(Path.Combine(install, "options.cfg")));
    }

    [Fact]
    public async Task Patch_DiskWriteFails_StagingKept_ResumeCompletes()
    {
        using var s = await EngineScenario.CreateAsync();
        await s.InstallV1Async();
        var hook = new HookAt(FaultPoints.Checkpoint, 1, () => throw new IOException("disk full"));

        var ex = await Assert.ThrowsAsync<IOException>(() => s.Engine(hook).PatchAsync(s.Install, s.R2, null, None));

        Assert.Equal("disk full", ex.Message);
        s.AssertTree(s.V1Files);
        Assert.False(File.Exists(InstallLayout.JournalPath(s.Install)));
        Assert.NotEmpty(Directory.GetFiles(InstallLayout.StagingDir(s.Install), "*.part"));

        await s.Engine().PatchAsync(s.Install, s.R2, null, None);
        s.AssertTree(s.V2Files);
    }

    [Fact]
    public async Task Patch_InterruptedThenNewerVersion_WipesStaleStaging()
    {
        using var s = await EngineScenario.CreateAsync(withV3: true);
        await s.InstallV1Async();
        await Assert.ThrowsAsync<SimulatedCrash>(() =>
            s.Engine(HookAt.Crash(FaultPoints.FileVerified, 1)).PatchAsync(s.Install, s.R2, null, None));
        Assert.NotEmpty(Directory.GetFiles(InstallLayout.StagingDir(s.Install), "*.part"));

        // The channel moved on to v3 before the resume: v2's staging must not leak into v3.
        var result = await s.Engine().PatchAsync(s.Install, s.R3, null, None);

        Assert.Equal(0, result.BytesResumed);
        s.AssertTree(s.V3Files);
        Assert.False(Directory.Exists(InstallLayout.StagingDir(s.Install)));
        Assert.Equal(EngineScenario.V3, (await InstallState.LoadAsync(s.Install, None)).State.Version);
    }

    [Fact]
    public async Task Patch_CorruptJournal_ReverifiesWithoutVersionShortcut()
    {
        using var s = await EngineScenario.CreateAsync();
        await s.InstallV1Async();
        // Crash mid-commit (some files moved), then the journal is lost to corruption.
        await Assert.ThrowsAsync<SimulatedCrash>(() =>
            s.Engine(HookAt.Crash(FaultPoints.Move, 2)).PatchAsync(s.Install, s.R2, null, None));
        File.WriteAllText(InstallLayout.JournalPath(s.Install), "{ not json");
        s.AssertNoMixedFiles();

        var result = await s.Engine().PatchAsync(s.Install, s.R2, null, None);

        Assert.Contains(result.Warnings, w => w.Path == ".chunkferry/journal.json");
        s.AssertTree(s.V2Files);
        var state = (await InstallState.LoadAsync(s.Install, None)).State;
        Assert.Equal(EngineScenario.V2, state.Version);
    }

    [Fact]
    public async Task Patch_CorruptJournal_AlreadyCommitted_StateRestored()
    {
        using var s = await EngineScenario.CreateAsync();
        await s.InstallV1Async();
        await s.Engine().PatchAsync(s.Install, s.R2, null, None);
        File.WriteAllText(InstallLayout.JournalPath(s.Install), "{ not json");
        var requests = s.BundleRequests(EngineScenario.V2);

        // The discard clears the state version; the engine re-verifies by index and plan, finds nothing to do,
        // and records the version again.
        var result = await s.Engine().PatchAsync(s.Install, s.R2, null, None);

        Assert.Contains(result.Warnings, w => w.Path == ".chunkferry/journal.json");
        Assert.Equal(requests, s.BundleRequests(EngineScenario.V2));
        Assert.Equal(EngineScenario.V2, (await InstallState.LoadAsync(s.Install, None)).State.Version);
        s.AssertTree(s.V2Files);
    }

    [Fact]
    public async Task Patch_PendingJournalBlocked_ThrowsPathConflict_JournalKept()
    {
        using var s = await EngineScenario.CreateAsync();
        await s.InstallV1Async();
        await Assert.ThrowsAsync<SimulatedCrash>(() =>
            s.Engine(HookAt.Crash(FaultPoints.JournalWritten, 1)).PatchAsync(s.Install, s.R2, null, None));
        Directory.CreateDirectory(s.Full("new.bin")); // something else created a directory at a move target
        File.WriteAllText(Path.Combine(s.Full("new.bin"), "player.txt"), "x"); // not empty, so it is not removed

        var ex = await Assert.ThrowsAsync<InstallPathConflictException>(() => s.Engine().PatchAsync(s.Install, s.R2, null, None));

        Assert.Equal("new.bin", ex.Path);
        Assert.True(File.Exists(InstallLayout.JournalPath(s.Install)));
        s.AssertNoMixedFiles();

        Directory.Delete(s.Full("new.bin"), recursive: true);
        await s.Engine().PatchAsync(s.Install, s.R2, null, None);
        s.AssertTree(s.V2Files);
    }

    private const UnixFileMode Executable = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
        | UnixFileMode.GroupRead | UnixFileMode.GroupExecute;

    [Fact]
    public async Task Patch_ReplacedFile_KeepsItsPermissions()
    {
        if (OperatingSystem.IsWindows()) { Assert.Skip("Unix file modes only."); return; }
        using var s = await EngineScenario.CreateAsync();
        await s.InstallV1Async();
        File.SetUnixFileMode(s.Full("mod.bin"), Executable);

        await s.Engine().PatchAsync(s.Install, s.R2, null, None);

        s.AssertTree(s.V2Files);
        Assert.Equal(Executable, File.GetUnixFileMode(s.Full("mod.bin")));
        Assert.Equal((UnixFileMode)0, File.GetUnixFileMode(s.Full("new.bin")) & UnixFileMode.UserExecute);
    }

    [Fact]
    public async Task Patch_CrashAfterJournal_ReplacedFileStillKeepsItsPermissions()
    {
        if (OperatingSystem.IsWindows()) { Assert.Skip("Unix file modes only."); return; }
        using var s = await EngineScenario.CreateAsync();
        await s.InstallV1Async();
        File.SetUnixFileMode(s.Full("mod.bin"), Executable);
        await Assert.ThrowsAsync<SimulatedCrash>(() =>
            s.Engine(HookAt.Crash(FaultPoints.JournalWritten, 1)).PatchAsync(s.Install, s.R2, null, None));

        await s.Engine().PatchAsync(s.Install, s.R2, null, None);

        s.AssertTree(s.V2Files);
        Assert.Equal(Executable, File.GetUnixFileMode(s.Full("mod.bin")));
    }

    [Fact]
    public async Task Patch_ReplacedFile_DropsSetuidAndStaysWritable()
    {
        if (OperatingSystem.IsWindows()) { Assert.Skip("Unix file modes only."); return; }
        using var s = await EngineScenario.CreateAsync();
        await s.InstallV1Async();
        File.SetUnixFileMode(s.Full("mod.bin"), UnixFileMode.SetUser | UnixFileMode.UserRead | UnixFileMode.UserExecute);

        await s.Engine().PatchAsync(s.Install, s.R2, null, None);

        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
            File.GetUnixFileMode(s.Full("mod.bin")));
    }

    /// <summary>Holds a file the way a running game does: open for reading, sharing reads only.</summary>
    private static FileStream HoldLikeGame(string path) => new(path, FileMode.Open, FileAccess.Read, FileShare.Read);

    [Fact]
    public async Task Patch_TargetFilesInUse_ThrowsBeforeJournal_NothingChanged_ThenResumes()
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("File sharing modes are enforced on Windows only.");
        using var s = await EngineScenario.CreateAsync();
        await s.InstallV1Async();

        InstallFilesInUseException ex;
        using (HoldLikeGame(s.Full("mod.bin"))) // replaced by the commit
        using (HoldLikeGame(s.Full("old.bin"))) // deleted by the commit
            ex = await Assert.ThrowsAsync<InstallFilesInUseException>(() => s.Engine().PatchAsync(s.Install, s.R2, null, None));

        Assert.Equal(["mod.bin", "old.bin"], ex.Paths.Order(StringComparer.Ordinal));
        Assert.False(File.Exists(InstallLayout.JournalPath(s.Install)));
        s.AssertTree(s.V1Files);
        Assert.NotEmpty(Directory.GetFiles(InstallLayout.StagingDir(s.Install), "*.part")); // kept for the resume
        Assert.Equal(EngineScenario.V1, (await InstallState.LoadAsync(s.Install, None)).State.Version);

        // The game closed: the rerun resumes from staging without downloading anything again.
        var requests = s.BundleRequests(EngineScenario.V2);
        var result = await s.Engine().PatchAsync(s.Install, s.R2, null, None);

        Assert.Equal(requests, s.BundleRequests(EngineScenario.V2));
        Assert.True(result.BytesResumed > 0);
        s.AssertTree(s.V2Files);
    }

    [Fact]
    public async Task Patch_PendingJournal_TargetInUse_ThrowsPendingCommit_JournalKept_ThenConverges()
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("File sharing modes are enforced on Windows only.");
        using var s = await EngineScenario.CreateAsync();
        await s.InstallV1Async();
        await Assert.ThrowsAsync<SimulatedCrash>(() =>
            s.Engine(HookAt.Crash(FaultPoints.JournalWritten, 1)).PatchAsync(s.Install, s.R2, null, None));

        // The game was started before the launcher reran: the pending commit cannot replace mod.bin.
        PendingCommitException ex;
        using (HoldLikeGame(s.Full("mod.bin")))
            ex = await Assert.ThrowsAsync<PendingCommitException>(() => s.Engine().PatchAsync(s.Install, s.R2, null, None));

        Assert.IsAssignableFrom<IOException>(ex);
        Assert.NotNull(ex.InnerException);
        Assert.True(File.Exists(InstallLayout.JournalPath(s.Install)));
        s.AssertNoMixedFiles();

        var result = await s.Engine().PatchAsync(s.Install, s.R2, null, None);

        Assert.True(result.Success);
        s.AssertTree(s.V2Files);
        Assert.False(File.Exists(InstallLayout.JournalPath(s.Install)));
        Assert.Equal(EngineScenario.V2, (await InstallState.LoadAsync(s.Install, None)).State.Version);
    }

    [Fact]
    public async Task Patch_ChunkCacheNotWritable_CommitCompletesWithWarning()
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("A read-only target blocks a replace on Windows only.");
        using var s = await EngineScenario.CreateAsync();
        await s.InstallV1Async();
        var cachePath = InstallLayout.ChunkCachePath(s.Install);
        Assert.True(File.Exists(cachePath));
        File.SetAttributes(cachePath, FileAttributes.ReadOnly);
        try
        {
            var result = await s.Engine().PatchAsync(s.Install, s.R2, null, None);

            Assert.True(result.Success);
            Assert.Contains(result.Warnings, w => w.Path == ".chunkferry/chunkcache.bin");
            Assert.False(File.Exists(InstallLayout.JournalPath(s.Install)));
            Assert.False(Directory.Exists(InstallLayout.StagingDir(s.Install)));
            s.AssertTree(s.V2Files);
            Assert.Equal(EngineScenario.V2, (await InstallState.LoadAsync(s.Install, None)).State.Version);
        }
        finally
        {
            if (File.Exists(cachePath)) File.SetAttributes(cachePath, FileAttributes.Normal);
        }
    }

    [Fact]
    public async Task Patch_StagedFileCorrupted_RefetchedOnce_ThenCommits()
    {
        using var s = await EngineScenario.CreateAsync();
        await s.InstallV1Async();
        var victim = s.FileIndex(s.R2, "mod.bin");
        var hook = new HookAt(FaultPoints.FileVerified, 1, () => CorruptPart(s, victim));

        var result = await s.Engine(hook).PatchAsync(s.Install, s.R2, null, None);

        s.AssertTree(s.V2Files);
        // Every chunk of the file was downloaded again, including the ones first copied from the local mod.bin.
        Assert.Subset(result.FetchedChunks.ToHashSet(), s.R2.Chunks.GetFileChunks(victim).ToArray().ToHashSet());
    }

    [Fact]
    public async Task Patch_StagedFileCorruptedTwice_ThrowsVerification_NothingCommitted()
    {
        using var s = await EngineScenario.CreateAsync();
        await s.InstallV1Async();
        var victim = s.FileIndex(s.R2, "mod.bin");
        var hook = new ActionHook((point, hit) =>
        {
            if ((point == FaultPoints.FileVerified && hit == 1) || (point == FaultPoints.Checkpoint && hit == 2))
                CorruptPart(s, victim);
        });

        var ex = await Assert.ThrowsAsync<PatchVerificationException>(() => s.Engine(hook).PatchAsync(s.Install, s.R2, null, None));

        Assert.Equal("mod.bin", ex.Path);
        s.AssertTree(s.V1Files);
        Assert.False(File.Exists(InstallLayout.JournalPath(s.Install)));
    }

    [Fact]
    public async Task Patch_UpdateIfNotModified_RecordsAndCarriesOriginalHashes()
    {
        using var fx = new ReleaseFixture();
        fx.Tree.Add("edited.ini", "a=1"u8.ToArray());
        fx.Tree.Add("pristine.ini", "b=1"u8.ToArray());
        fx.Tree.Add("data.bin", TestTrees.Random(5_000, 1));
        IReadOnlyList<(string, UpdateStrategy)> overrides = [("*.ini", UpdateStrategy.UpdateIfNotModified)];
        var v1 = await fx.BuildAsync("1.0.0", strategyOverrides: overrides);
        fx.Tree.Add("edited.ini", "a=2"u8.ToArray());
        fx.Tree.Add("pristine.ini", "b=2"u8.ToArray());
        var v2 = await fx.BuildAsync("2.0.0", strategyOverrides: overrides);
        string Sha(ReleaseBuildResult r, string path) => r.Manifest.Files.Single(f => f.Path == path).Sha256;

        var install = fx.Tree.Output("install");
        var engine = new PatchEngine(fx.Storage, new PatchEngineOptions { FreeSpaceProbe = _ => long.MaxValue });
        await engine.PatchAsync(install, await Load(fx, "1.0.0"), null, None);
        var state = (await InstallState.LoadAsync(install, None)).State;
        Assert.Equal(Sha(v1, "edited.ini"), state.OriginalHashes["edited.ini"]);
        Assert.Equal(Sha(v1, "pristine.ini"), state.OriginalHashes["pristine.ini"]);
        Assert.Equal(Sha(v1, "data.bin"), state.OriginalHashes["data.bin"]); // every managed file has a base

        File.WriteAllText(Path.Combine(install, "edited.ini"), "a=player");
        await engine.PatchAsync(install, await Load(fx, "2.0.0"), null, None);

        Assert.Equal("a=player", File.ReadAllText(Path.Combine(install, "edited.ini")));
        Assert.Equal("b=2", File.ReadAllText(Path.Combine(install, "pristine.ini")));
        state = (await InstallState.LoadAsync(install, None)).State;
        Assert.Equal(Sha(v1, "edited.ini"), state.OriginalHashes["edited.ini"]); // carried forward
        Assert.Equal(Sha(v2, "pristine.ini"), state.OriginalHashes["pristine.ini"]); // updated on commit
    }

    [Fact]
    public async Task PlanOnly_WireBytesAndRequests_EqualFollowingPatch_AndWritesNothing()
    {
        using var s = await EngineScenario.CreateAsync(CdnRangeMode.SingleRange);
        await s.InstallV1Async();

        var summary = await s.Engine().PlanOnlyAsync(s.Install, s.R2, null, None);

        Assert.False(Directory.Exists(InstallLayout.StagingDir(s.Install)));
        Assert.Equal(0, s.BundleRequests(EngineScenario.V2));
        var result = await s.Engine().PatchAsync(s.Install, s.R2, null, None);
        Assert.Equal(summary, result.Summary);
        Assert.Equal(summary.WireBytes, s.BundleBytes(EngineScenario.V2));
        Assert.Equal(summary.RequestCount, s.BundleRequests(EngineScenario.V2));
    }

    [Fact]
    public async Task Patch_ProgressCallbackThrows_AbortsLikeCrash_ThenResumes()
    {
        using var s = await EngineScenario.CreateAsync();
        await s.InstallV1Async();
        var progress = new SyncProgress<PatchEngineProgress>(p =>
        {
            if (p.Phase == PatchEnginePhase.Committing) throw new InvalidOperationException("ui crashed");
        });

        await Assert.ThrowsAsync<InvalidOperationException>(() => s.Engine().PatchAsync(s.Install, s.R2, progress, None));

        s.AssertTree(s.V1Files);
        Assert.False(File.Exists(InstallLayout.JournalPath(s.Install)));
        var requests = s.BundleRequests(EngineScenario.V2);
        await s.Engine().PatchAsync(s.Install, s.R2, null, None);
        Assert.Equal(requests, s.BundleRequests(EngineScenario.V2));
        s.AssertTree(s.V2Files);
    }

    [Fact]
    public async Task Patch_ReportsPhasesInOrder()
    {
        using var s = await EngineScenario.CreateAsync();
        await s.InstallV1Async();
        var phases = new List<PatchEnginePhase>();
        var progress = new SyncProgress<PatchEngineProgress>(p =>
        {
            lock (phases) if (phases.Count == 0 || phases[^1] != p.Phase) phases.Add(p.Phase);
        });

        await s.Engine().PatchAsync(s.Install, s.R2, progress, None);

        Assert.Equal(
        [
            PatchEnginePhase.Recovering, PatchEnginePhase.Indexing, PatchEnginePhase.Planning, PatchEnginePhase.Staging,
            PatchEnginePhase.Downloading, PatchEnginePhase.Verifying, PatchEnginePhase.Committing, PatchEnginePhase.Complete,
        ], phases);
    }

    [Fact]
    public async Task Patch_CompleteCallbackThrows_AfterCommit_SucceedsWithWarning()
    {
        using var s = await EngineScenario.CreateAsync();
        await s.InstallV1Async();
        var progress = new SyncProgress<PatchEngineProgress>(p =>
        {
            if (p.Phase == PatchEnginePhase.Complete) throw new InvalidOperationException("ui crashed");
        });

        var result = await s.Engine().PatchAsync(s.Install, s.R2, progress, None);

        Assert.True(result.Success);
        Assert.Contains(result.Warnings, w => w.Message.Contains("ui crashed", StringComparison.Ordinal));
        s.AssertTree(s.V2Files);

        // Same on the up-to-date path, and a cancellation thrown there is ignored.
        var cancelling = new SyncProgress<PatchEngineProgress>(p =>
        {
            if (p.Phase == PatchEnginePhase.Complete) throw new OperationCanceledException();
        });
        result = await s.Engine().PatchAsync(s.Install, s.R2, cancelling, None);
        Assert.True(result.Success);
        result = await s.Engine().PatchAsync(s.Install, s.R2, progress, None);
        Assert.True(result.Success);
        Assert.Contains(result.Warnings, w => w.Message.Contains("ui crashed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Patch_SinkThrowsMidDownload_RerunSkipsVerifiedChunks()
    {
        using var s = await EngineScenario.CreateAsync();
        await s.InstallV1Async();
        var hook = new HookAt(FaultPoints.ChunkDelivered, 20, () => throw new IOException("disk full"));

        await Assert.ThrowsAsync<IOException>(() => s.Engine(hook, serial: true).PatchAsync(s.Install, s.R2, null, None));

        s.AssertTree(s.V1Files);
        var snapshot = await StagingArea.ReadSnapshotAsync(s.Install, s.R2, None);
        var verifiedChunks = new HashSet<int>();
        var files = s.R2.Manifest.Files;
        for (int f = 0; f < files.Count; f++)
        {
            if (files[f].Strategy == UpdateStrategy.Delete) continue;
            var refs = s.R2.Chunks.GetFileChunks(f);
            for (int i = 0; i < refs.Length; i++)
                if (snapshot.IsSlotVerified(f, i)) verifiedChunks.Add(refs[i]);
        }
        var fullFetch = (await s.Engine().PlanOnlyAsync(s.Fx.Tree.Output("empty"), s.R2, null, None)).ChunksToFetch;

        var rerun = await s.Engine().PatchAsync(s.Install, s.R2, null, None);

        s.AssertTree(s.V2Files);
        Assert.True(rerun.BytesResumed > 0);
        // Some downloaded chunks were checkpointed before the failure (deep.bin and new.bin are wholly remote).
        var remoteOnly = new[] { "a/b/deep.bin", "new.bin" }
            .SelectMany(p => s.R2.Chunks.GetFileChunks(s.FileIndex(s.R2, p)).ToArray()).ToHashSet();
        Assert.NotEmpty(verifiedChunks.Intersect(remoteOnly));
        Assert.Empty(verifiedChunks.Intersect(rerun.FetchedChunks)); // v2 has no duplicate chunks across slots
        Assert.True(rerun.FetchedChunks.Count < fullFetch);
    }

    [Fact]
    public async Task Patch_CancelledMidDownload_CheckpointsDeliveredChunks_RerunResumes()
    {
        using var s = await EngineScenario.CreateAsync();
        var root = s.Fx.Tree.Output("fresh"); // from empty: every staged byte is downloaded
        using var cts = new CancellationTokenSource();
        // Production thresholds (16 MiB / 2 s): no size or timed checkpoint fires during this small download.
        var engine = new PatchEngine(s.Fx.Storage, new PatchEngineOptions
        {
            Fetch = new ChunkFetcherOptions { Retry = EngineScenario.NoDelayRetry },
            FreeSpaceProbe = _ => long.MaxValue,
            FaultHook = new HookAt(FaultPoints.ChunkDelivered, 3, cts.Cancel),
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => engine.PatchAsync(root, s.R2, null, cts.Token));

        var fullFetch = (await s.Engine().PlanOnlyAsync(s.Fx.Tree.Output("empty"), s.R2, null, None)).ChunksToFetch;
        var rerun = await s.Engine().PatchAsync(root, s.R2, null, None);
        Assert.True(rerun.BytesResumed > 0, "the chunks delivered before the cancel were not kept");
        Assert.True(rerun.FetchedChunks.Count < fullFetch);
        foreach (var (path, content) in s.V2Files)
            Assert.Equal(content, File.ReadAllBytes(s.Full(path, root)));
    }

    [Fact]
    public async Task Patch_CancelledMidDownload_CheckpointFails_StillThrowsTheCancellation()
    {
        using var s = await EngineScenario.CreateAsync();
        using var cts = new CancellationTokenSource();
        var hook = new CancelThenFailCheckpoint(cts);
        var engine = new PatchEngine(s.Fx.Storage, new PatchEngineOptions
        {
            Fetch = new ChunkFetcherOptions { Retry = EngineScenario.NoDelayRetry },
            FreeSpaceProbe = _ => long.MaxValue,
            FaultHook = hook,
        });

        var ex = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => engine.PatchAsync(s.Fx.Tree.Output("fresh"), s.R2, null, cts.Token));

        Assert.Equal(cts.Token, ex.CancellationToken);
        Assert.True(hook.CheckpointFailed, "the cancel checkpoint did not run");
    }

    /// <summary>Cancels at the third delivered chunk, then makes the next checkpoint throw.</summary>
    private sealed class CancelThenFailCheckpoint(CancellationTokenSource cts) : IPatchFaultHook
    {
        private int _delivered;

        public bool CheckpointFailed { get; private set; }

        public void At(string point)
        {
            if (point == FaultPoints.ChunkDelivered && Interlocked.Increment(ref _delivered) == 3) cts.Cancel();
            if (point == FaultPoints.Checkpoint && cts.IsCancellationRequested && !CheckpointFailed)
            {
                CheckpointFailed = true;
                throw new InvalidOperationException("checkpoint failed");
            }
        }
    }

    [Fact]
    public async Task Patch_MultiRangeFallback_SurfacesFetchWarning()
    {
        // An S3-like host that answers a multi-range request with the first range only, behind a provider that
        // claims multi-range support: the fetcher falls back to single ranges and says so.
        using var s = await EngineScenario.CreateAsync(CdnRangeMode.SingleRange);
        await s.InstallV1Async();
        using var http = new HttpClient(new FakeCdnHandler(s.Fx.Cdn)) { BaseAddress = new Uri("http://cdn.test/") };
        using var lying = new HttpStorageProvider(http, supportsMultiRange: true);

        var result = await s.Engine(storage: lying).PatchAsync(s.Install, s.R2, null, None);

        s.AssertTree(s.V2Files);
        Assert.Contains(result.Warnings, w => w.Message.StartsWith(FetchWarning.MultiRangeUnsupported + ":", StringComparison.Ordinal));
    }

    private static void CorruptPart(EngineScenario s, int fileIndex)
    {
        var part = Path.Combine(InstallLayout.StagingDir(s.Install), $"f{fileIndex:D6}.part");
        using var fs = new FileStream(part, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
        fs.Position = fs.Length / 2;
        var b = fs.ReadByte();
        fs.Position = fs.Length / 2;
        fs.WriteByte((byte)~b);
    }

    private static Task<LoadedRelease> Load(ReleaseFixture fx, string version) =>
        ManifestLoader.LoadAsync(fx.Storage, ReleaseFixture.Prefix(version), version, UnsignedManifestVerifier.Instance, None);

    [Fact]
    public async Task Patch_NothingToDownload_FlushesStagedDataBeforeTheJournal()
    {
        using var fx = new ReleaseFixture();
        var content = TestTrees.Random(50_000, 1);
        fx.Tree.Add("old/a.bin", content);
        await fx.BuildAsync("1.0.0");
        fx.Tree.Add("new/a.bin", content);
        await fx.BuildAsync("2.0.0", strategyOverrides: [("old/a.bin", UpdateStrategy.Delete)]);
        var install = fx.Tree.Output("install");
        var points = new List<string>();
        PatchEngine Engine(IPatchFaultHook? hook) => new(fx.Storage, new PatchEngineOptions
        {
            FreeSpaceProbe = _ => long.MaxValue,
            FaultHook = hook,
            StagingCheckpointInterval = TimeSpan.FromHours(1),
        });
        await Engine(null).PatchAsync(install, await Load(fx, "1.0.0"), null, None);

        var result = await Engine(new ActionHook((point, _) => { lock (points) points.Add(point); }))
            .PatchAsync(install, await Load(fx, "2.0.0"), null, None);

        Assert.Empty(result.FetchedChunks);
        Assert.Equal(content, File.ReadAllBytes(Path.Combine(install, "new", "a.bin")));
        var checkpoint = points.IndexOf(FaultPoints.Checkpoint);
        Assert.InRange(checkpoint, points.LastIndexOf(FaultPoints.LocalCopied) + 1, points.IndexOf(FaultPoints.JournalWritten) - 1);
    }
}
