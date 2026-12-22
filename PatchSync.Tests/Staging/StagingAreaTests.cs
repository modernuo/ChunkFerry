using System.Buffers.Binary;
using PatchSync.Common.Chunking;
using PatchSync.Common.Manifest;
using PatchSync.Common.Release;
using FaultPoints = PatchSync.SDK.Engine.FaultPoints;
using IPatchFaultHook = PatchSync.SDK.Engine.IPatchFaultHook;
using PatchSync.SDK.Formats;
using PatchSync.SDK.Index;
using PatchSync.SDK.Install;
using PatchSync.SDK.Planning;
using PatchSync.SDK.Release;
using PatchSync.SDK.Staging;
using PatchSync.Tests.Infrastructure;

namespace PatchSync.Tests.Staging;

public sealed class StagingAreaTests : IDisposable
{
    private readonly ReleaseFixture _fx = new();
    private readonly string _install;

    public StagingAreaTests()
    {
        _install = Path.Combine(_fx.Tree.Root, "install");
        Directory.CreateDirectory(_install);
    }

    public void Dispose() => _fx.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string StagingDir => InstallLayout.StagingDir(_install);

    private async Task<LoadedRelease> Release(string version = "1.0.0", IReadOnlyList<(string, UpdateStrategy)>? overrides = null)
    {
        await _fx.BuildAsync(version, strategyOverrides: overrides);
        return await ManifestLoader.LoadAsync(_fx.Storage, ReleaseFixture.Prefix(version), version,
            UnsignedManifestVerifier.Instance, Ct);
    }

    private async Task<(PatchPlan Plan, LocalChunkIndex Local)> Plan(LoadedRelease release, InstallState? state = null)
    {
        state ??= new InstallState();
        var cache = ChunkCache.Load(Path.Combine(_fx.Tree.Root, "cc.bin"), release.Manifest.Chunking, out _);
        var local = await LocalChunkIndex.BuildAsync(_install, IndexScope.ComputeSources(release.Manifest, ManagedScope.Create(release.Manifest), state),
            release.Manifest.Chunking, new FastCDCChunker(), FormatRegistry.Empty, cache, 2, null, Ct);
        return (PatchPlanner.Plan(release, local, StagingSnapshot.Empty, state, new PlannerOptions()), local);
    }

    private static int FileIndex(LoadedRelease release, string path) =>
        release.Manifest.Files.Select((f, i) => (f, i)).Single(x => x.f.Path == path).i;

    /// <summary>The bytes of slot <paramref name="slot"/> of <paramref name="file"/> in its source content.</summary>
    private static ReadOnlyMemory<byte> SlotBytes(FilePlan file, int slot, byte[] content) =>
        content.AsMemory((int)file.Slots[slot].TargetOffset, file.Slots[slot].Length);

    private static Task WriteSlot(StagingArea area, FilePlan file, int slot, byte[] content) =>
        area.WriteSlotAsync(file.FileIndex, slot, file.Slots[slot].TargetOffset, SlotBytes(file, slot, content), Ct).AsTask();

    /// <summary>Reads a file the staging area may hold open for writing (its handles share read/write/delete).</summary>
    private static byte[] ReadShared(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var data = new byte[fs.Length];
        fs.ReadExactly(data);
        return data;
    }

    private sealed class CountingHook : IPatchFaultHook
    {
        public List<string> Hits { get; } = [];
        public Action<string>? OnHit { get; set; }

        public void At(string point)
        {
            lock (Hits) Hits.Add(point);
            OnHit?.Invoke(point);
        }
    }

    [Fact]
    public async Task Resume_KeepsOnlySlotsWhoseBytesVerify()
    {
        var content = TestTrees.Random(20_000, 1);
        _fx.Tree.Add("a.bin", content);
        var release = await Release();
        var (plan, _) = await Plan(release);
        var file = plan.Staged.Single();
        Assert.True(file.Slots.Length >= 4);

        await using (var area = await StagingArea.OpenAsync(_install, release, Ct))
        {
            Assert.Equal(0, (await area.VerifyExistingAsync(Ct)).VerifiedBytes);
            await area.PrepareAsync(plan, Ct);
            for (int s = 0; s < 4; s++) await WriteSlot(area, file, s, content);
            await area.CheckpointAsync(Ct);
        }

        var partPath = Path.Combine(StagingDir, $"f{file.FileIndex:D6}.part");
        using (var fs = new FileStream(partPath, FileMode.Open, FileAccess.ReadWrite))
        {
            fs.Position = file.Slots[2].TargetOffset + 3;
            var b = fs.ReadByte();
            fs.Position--;
            fs.WriteByte((byte)(b ^ 0xFF));
        }

        await using (var area = await StagingArea.OpenAsync(_install, release, Ct))
        {
            var snapshot = await area.VerifyExistingAsync(Ct);
            Assert.True(snapshot.IsSlotVerified(file.FileIndex, 0));
            Assert.True(snapshot.IsSlotVerified(file.FileIndex, 1));
            Assert.False(snapshot.IsSlotVerified(file.FileIndex, 2));
            Assert.True(snapshot.IsSlotVerified(file.FileIndex, 3));
            Assert.False(snapshot.IsSlotVerified(file.FileIndex, 4));
            Assert.Equal(file.Slots[0].Length + file.Slots[1].Length + file.Slots[3].Length, snapshot.VerifiedBytes);
        }

        // The log was compacted to the verified records, and a second open still agrees.
        Assert.Equal(3 * 8, new FileInfo(Path.Combine(StagingDir, "slots.log")).Length);
        await using (var area = await StagingArea.OpenAsync(_install, release, Ct))
        {
            var snapshot = await area.VerifyExistingAsync(Ct);
            Assert.False(snapshot.IsSlotVerified(file.FileIndex, 2));
            Assert.True(snapshot.IsSlotVerified(file.FileIndex, 3));
        }
    }

    [Fact]
    public async Task Resume_IgnoresTornLogTail()
    {
        var content = TestTrees.Random(20_000, 1);
        _fx.Tree.Add("a.bin", content);
        var release = await Release();
        var (plan, _) = await Plan(release);
        var file = plan.Staged.Single();

        await using (var area = await StagingArea.OpenAsync(_install, release, Ct))
        {
            await area.VerifyExistingAsync(Ct);
            await area.PrepareAsync(plan, Ct);
            await WriteSlot(area, file, 0, content);
            await WriteSlot(area, file, 1, content);
            await area.CheckpointAsync(Ct);
        }

        var logPath = Path.Combine(StagingDir, "slots.log");
        using (var fs = new FileStream(logPath, FileMode.Append))
        {
            var bogus = new byte[8]; // a whole record for a file that does not exist: ignored
            BinaryPrimitives.WriteUInt32LittleEndian(bogus, 9999);
            fs.Write(bogus);
            fs.Write([1, 2, 3, 4, 5]); // torn tail
        }

        await using (var area = await StagingArea.OpenAsync(_install, release, Ct))
        {
            var snapshot = await area.VerifyExistingAsync(Ct);
            Assert.True(snapshot.IsSlotVerified(file.FileIndex, 0));
            Assert.True(snapshot.IsSlotVerified(file.FileIndex, 1));
            Assert.False(snapshot.IsSlotVerified(file.FileIndex, 2));

            // Appending after a torn tail stays record-aligned.
            await area.PrepareAsync(plan, Ct);
            await WriteSlot(area, file, 2, content);
            await area.CheckpointAsync(Ct);
        }

        await using (var area = await StagingArea.OpenAsync(_install, release, Ct))
        {
            var snapshot = await area.VerifyExistingAsync(Ct);
            for (int s = 0; s < 3; s++) Assert.True(snapshot.IsSlotVerified(file.FileIndex, s));
        }
    }

    [Fact]
    public async Task Resume_TornTailWithoutVerify_AppendStaysAligned()
    {
        var content = TestTrees.Random(20_000, 1);
        _fx.Tree.Add("a.bin", content);
        var release = await Release();
        var (plan, _) = await Plan(release);
        var file = plan.Staged.Single();

        await using (var area = await StagingArea.OpenAsync(_install, release, Ct))
        {
            await area.PrepareAsync(plan, Ct);
            await WriteSlot(area, file, 0, content);
            await area.CheckpointAsync(Ct);
        }
        using (var fs = new FileStream(Path.Combine(StagingDir, "slots.log"), FileMode.Append))
            fs.Write([9, 9, 9]);

        await using (var area = await StagingArea.OpenAsync(_install, release, Ct))
        {
            await WriteSlot(area, file, 1, content);
            await area.CheckpointAsync(Ct);
        }

        var snapshot = await StagingArea.ReadSnapshotAsync(_install, release, Ct);
        Assert.True(snapshot.IsSlotVerified(file.FileIndex, 0));
        Assert.True(snapshot.IsSlotVerified(file.FileIndex, 1));
    }

    [Fact]
    public async Task Resume_SlotsAfterLastCheckpoint_NotClaimed()
    {
        var content = TestTrees.Random(20_000, 1);
        _fx.Tree.Add("a.bin", content);
        var release = await Release();
        var (plan, _) = await Plan(release);
        var file = plan.Staged.Single();

        await using (var area = await StagingArea.OpenAsync(_install, release, Ct))
        {
            await area.VerifyExistingAsync(Ct);
            await area.PrepareAsync(plan, Ct);
            await WriteSlot(area, file, 0, content);
            await WriteSlot(area, file, 1, content);
            await area.CheckpointAsync(Ct);
            await WriteSlot(area, file, 2, content);
            await WriteSlot(area, file, 3, content);
            // no checkpoint: a crash here loses the claims (the bytes are on disk but unclaimed)
        }

        await using (var area = await StagingArea.OpenAsync(_install, release, Ct))
        {
            var snapshot = await area.VerifyExistingAsync(Ct);
            Assert.True(snapshot.IsSlotVerified(file.FileIndex, 0));
            Assert.True(snapshot.IsSlotVerified(file.FileIndex, 1));
            Assert.False(snapshot.IsSlotVerified(file.FileIndex, 2));
            Assert.False(snapshot.IsSlotVerified(file.FileIndex, 3));
        }
    }

    [Fact]
    public async Task Open_DifferentManifest_WipesStaging()
    {
        var content = TestTrees.Random(20_000, 1);
        _fx.Tree.Add("a.bin", content);
        var release = await Release();
        var (plan, _) = await Plan(release);
        var file = plan.Staged.Single();

        await using (var area = await StagingArea.OpenAsync(_install, release, Ct))
        {
            await area.PrepareAsync(plan, Ct);
            await WriteSlot(area, file, 0, content);
            await area.CheckpointAsync(Ct);
        }
        var stray = Path.Combine(StagingDir, "junk.tmp");
        File.WriteAllText(stray, "x");

        var other = release with { ManifestSha256 = new string('a', 64) };
        await using (var area = await StagingArea.OpenAsync(_install, other, Ct))
        {
            var snapshot = await area.VerifyExistingAsync(Ct);
            Assert.False(snapshot.IsSlotVerified(file.FileIndex, 0));
            Assert.Equal(0, snapshot.VerifiedBytes);
        }

        Assert.False(File.Exists(Path.Combine(StagingDir, $"f{file.FileIndex:D6}.part")));
        Assert.False(File.Exists(stray));
        Assert.Contains(new string('a', 64), File.ReadAllText(Path.Combine(StagingDir, "staging.json")));
    }

    [Fact]
    public async Task Open_CorruptStagingJson_Wipes()
    {
        var content = TestTrees.Random(20_000, 1);
        _fx.Tree.Add("a.bin", content);
        var release = await Release();
        var (plan, _) = await Plan(release);
        var file = plan.Staged.Single();

        await using (var area = await StagingArea.OpenAsync(_install, release, Ct))
        {
            await area.PrepareAsync(plan, Ct);
            await WriteSlot(area, file, 0, content);
            await area.CheckpointAsync(Ct);
        }
        File.WriteAllText(Path.Combine(StagingDir, "staging.json"), "{ not json");

        await using (var area = await StagingArea.OpenAsync(_install, release, Ct))
        {
            var snapshot = await area.VerifyExistingAsync(Ct);
            Assert.False(snapshot.IsSlotVerified(file.FileIndex, 0));
        }
        Assert.False(File.Exists(Path.Combine(StagingDir, $"f{file.FileIndex:D6}.part")));
        Assert.Contains(release.ManifestSha256, File.ReadAllText(Path.Combine(StagingDir, "staging.json")));
    }

    [Fact]
    public async Task Open_MissingStagingJson_Wipes()
    {
        var release = await ReleaseWithOneFile();
        Directory.CreateDirectory(StagingDir);
        var stray = Path.Combine(StagingDir, "f000000.part");
        File.WriteAllText(stray, "old");

        await using (await StagingArea.OpenAsync(_install, release, Ct)) { }

        Assert.False(File.Exists(stray));
        Assert.True(File.Exists(Path.Combine(StagingDir, "staging.json")));
    }

    private async Task<LoadedRelease> ReleaseWithOneFile()
    {
        _fx.Tree.Add("a.bin", TestTrees.Random(5_000, 7));
        return await Release();
    }

    [Fact]
    public async Task ReadSnapshot_IsReadOnly_AndMatchesVerify()
    {
        var content = TestTrees.Random(20_000, 1);
        _fx.Tree.Add("a.bin", content);
        var release = await Release();
        var (plan, _) = await Plan(release);
        var file = plan.Staged.Single();

        // Nothing there: empty, and nothing is created.
        Assert.Equal(0, (await StagingArea.ReadSnapshotAsync(_install, release, Ct)).VerifiedBytes);
        Assert.False(Directory.Exists(InstallLayout.StateDir(_install)));

        await using (var area = await StagingArea.OpenAsync(_install, release, Ct))
        {
            await area.PrepareAsync(plan, Ct);
            await WriteSlot(area, file, 0, content);
            await WriteSlot(area, file, 1, content);
            await area.CheckpointAsync(Ct);
        }
        var before = Directory.GetFiles(StagingDir).ToDictionary(p => p, File.ReadAllBytes);

        var snapshot = await StagingArea.ReadSnapshotAsync(_install, release, Ct);
        Assert.True(snapshot.IsSlotVerified(file.FileIndex, 0));
        Assert.True(snapshot.IsSlotVerified(file.FileIndex, 1));
        Assert.False(snapshot.IsSlotVerified(file.FileIndex, 2));

        // A scan of another version sees nothing and does not wipe the interrupted run's staging.
        var other = release with { ManifestSha256 = new string('b', 64) };
        Assert.Equal(0, (await StagingArea.ReadSnapshotAsync(_install, other, Ct)).VerifiedBytes);

        var after = Directory.GetFiles(StagingDir).ToDictionary(p => p, File.ReadAllBytes);
        Assert.Equal(before.Keys.Order(), after.Keys.Order());
        foreach (var (path, bytes) in before) Assert.Equal(bytes, after[path]);
    }

    [Theory]
    [InlineData("staging.json")]
    [InlineData("part")]
    public async Task ReadSnapshot_UnreadableStaging_IsEmpty(string held)
    {
        var content = TestTrees.Random(20_000, 1);
        _fx.Tree.Add("a.bin", content);
        var release = await Release();
        var (plan, _) = await Plan(release);
        var file = plan.Staged.Single();
        await using (var area = await StagingArea.OpenAsync(_install, release, Ct))
        {
            await area.PrepareAsync(plan, Ct);
            await WriteSlot(area, file, 0, content);
            await area.CheckpointAsync(Ct);
        }

        var path = held == "part" ? Path.Combine(StagingDir, $"f{file.FileIndex:D6}.part") : Path.Combine(StagingDir, held);
        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            if (!OperatingSystem.IsWindows()) Assert.Skip("FileShare.None is advisory on Unix.");
            Assert.Equal(0, (await StagingArea.ReadSnapshotAsync(_install, release, Ct)).VerifiedBytes);
        }
        Assert.True((await StagingArea.ReadSnapshotAsync(_install, release, Ct)).IsSlotVerified(file.FileIndex, 0));
    }

    [Fact]
    public async Task Prepare_RemovesPartFilesNotInPlan()
    {
        _fx.Tree.Add("a.bin", TestTrees.Random(20_000, 1));
        _fx.Tree.Add("d/b.bin", TestTrees.Random(3_000, 2));
        var release = await Release();
        var (plan, _) = await Plan(release);

        await using var area = await StagingArea.OpenAsync(_install, release, Ct);
        var stray = Path.Combine(StagingDir, "f000099.part");
        File.WriteAllText(stray, "stale");
        var shrink = area.GetStagedPath(plan.Staged[0].FileIndex);
        File.WriteAllBytes(shrink, new byte[plan.Staged[0].File.Size + 100]);

        await area.PrepareAsync(plan, Ct);

        Assert.False(File.Exists(stray));
        foreach (var f in plan.Staged)
            Assert.Equal(f.File.Size, new FileInfo(area.GetStagedPath(f.FileIndex)).Length);
        Assert.Equal(plan.Staged.Count, Directory.GetFiles(StagingDir, "*.part").Length);
    }

    [Fact]
    public async Task StagedPaths_AreNamedByIndex()
    {
        var release = await ReleaseWithOneFile();
        await using var area = await StagingArea.OpenAsync(_install, release, Ct);
        Assert.Equal(".patchsync/staging/f000012.part", area.GetStagedRelativePath(12));
        Assert.Equal(Path.Combine(Path.GetFullPath(StagingDir), "f000012.part"), area.GetStagedPath(12));
    }

    [Fact]
    public async Task Sink_WritesChunkToAllPlacements()
    {
        var block = TestTrees.Random(5_000, 3);
        var dup1 = block.Concat(block).Concat(block).Concat(block).ToArray();
        var dup2 = block.Concat(block).ToArray();
        _fx.Tree.Add("dup1.bin", dup1);
        _fx.Tree.Add("dup2.bin", dup2);
        var release = await Release();
        var (plan, _) = await Plan(release);
        var contents = new Dictionary<int, byte[]>
        {
            [FileIndex(release, "dup1.bin")] = dup1,
            [FileIndex(release, "dup2.bin")] = dup2,
        };

        var (chunk, placements) = plan.RemotePlacements
            .First(p => p.Value.Length >= 3 && p.Value.Select(x => x.FileIndex).Distinct().Count() == 2);
        var first = placements[0];
        var data = contents[first.FileIndex].AsMemory((int)first.TargetOffset, release.Chunks.Chunks[chunk].Length).ToArray();

        var hook = new CountingHook();
        await using (var area = await StagingArea.OpenAsync(_install, release, hook, Ct))
        {
            await area.PrepareAsync(plan, Ct);
            var sink = new StagingSink(area, plan);
            await sink.OnChunkAsync(chunk, data, Ct);
            await area.CheckpointAsync(Ct);

            foreach (var p in placements)
            {
                var part = ReadShared(area.GetStagedPath(p.FileIndex));
                Assert.Equal(data, part.AsSpan((int)p.TargetOffset, data.Length).ToArray());
            }
        }
        Assert.Equal(1, hook.Hits.Count(h => h == FaultPoints.ChunkDelivered));
        Assert.Equal(1, hook.Hits.Count(h => h == FaultPoints.Checkpoint));

        var snapshot = await StagingArea.ReadSnapshotAsync(_install, release, Ct);
        foreach (var p in placements) Assert.True(snapshot.IsSlotVerified(p.FileIndex, p.SlotIndex));
        Assert.Equal((long)data.Length * placements.Length, snapshot.VerifiedBytes);
    }

    [Fact]
    public async Task Sink_ConcurrentDelivery_AllSlotsClaimed()
    {
        var content = TestTrees.Random(60_000, 11);
        _fx.Tree.Add("a.bin", content);
        var release = await Release();
        var (plan, _) = await Plan(release);
        var file = plan.Staged.Single();

        await using (var area = await StagingArea.OpenAsync(_install, release, Ct))
        {
            await area.PrepareAsync(plan, Ct);
            var sink = new StagingSink(area, plan);
            await Parallel.ForEachAsync(plan.RemotePlacements, new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = Ct },
                async (kv, ct) =>
                {
                    var p = kv.Value[0];
                    var buffer = SlotBytes(file, p.SlotIndex, content).ToArray();
                    await sink.OnChunkAsync(kv.Key, buffer, ct);
                    Array.Clear(buffer); // the sink must be done with the data when it returns
                });
            await area.CheckpointAsync(Ct);
            Assert.True(await area.VerifyFileAsync(file, Ct));
        }

        var snapshot = await StagingArea.ReadSnapshotAsync(_install, release, Ct);
        Assert.Equal(content.Length, snapshot.VerifiedBytes);
    }

    [Fact]
    public async Task Sink_UnknownChunk_Throws()
    {
        var release = await ReleaseWithOneFile();
        var (plan, _) = await Plan(release);
        await using var area = await StagingArea.OpenAsync(_install, release, Ct);
        await area.PrepareAsync(plan, Ct);
        var sink = new StagingSink(area, plan);
        await Assert.ThrowsAsync<InvalidOperationException>(() => sink.OnChunkAsync(12345, new byte[10], Ct).AsTask());
    }

    [Fact]
    public async Task WriteSlot_WrongOffsetOrLength_Throws()
    {
        var content = TestTrees.Random(20_000, 1);
        _fx.Tree.Add("a.bin", content);
        var release = await Release();
        var (plan, _) = await Plan(release);
        var file = plan.Staged.Single();
        await using var area = await StagingArea.OpenAsync(_install, release, Ct);
        await area.PrepareAsync(plan, Ct);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            area.WriteSlotAsync(file.FileIndex, 1, file.Slots[1].TargetOffset + 1, SlotBytes(file, 1, content), Ct).AsTask());
        await Assert.ThrowsAsync<ArgumentException>(() =>
            area.WriteSlotAsync(file.FileIndex, 1, file.Slots[1].TargetOffset, SlotBytes(file, 1, content)[1..], Ct).AsTask());
        await Assert.ThrowsAnyAsync<ArgumentException>(() =>
            area.WriteSlotAsync(file.FileIndex, file.Slots.Length, 0, SlotBytes(file, 0, content), Ct).AsTask());
    }

    private async Task<(LoadedRelease Release, PatchPlan Plan, LocalChunkIndex Local, byte[] Content)> RenameScenario()
    {
        var content = TestTrees.Random(30_000, 4);
        _fx.Tree.Add("b/a2.bin", content);
        _fx.Tree.Add("a.bin", content);
        // a.bin is tombstoned (plan decision e), so the index may read it (decision d).
        var release = await Release("2.0.0", [("a.bin", UpdateStrategy.Delete)]);
        var old = Path.Combine(_install, "a.bin");
        File.WriteAllBytes(old, content);
        File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddMinutes(-5));
        var (plan, local) = await Plan(release, new InstallState { Version = "1.0.0", ManagedFiles = ["a.bin"] });
        Assert.All(plan.Staged.Single().Slots, s => Assert.Equal(SlotSource.Local, s.Source));
        return (release, plan, local, content);
    }

    [Fact]
    public async Task CopyLocal_AllMatch_WritesFile_NoDemotions()
    {
        var (release, plan, local, _) = await RenameScenario();
        var file = plan.Staged.Single();
        var hook = new CountingHook();

        await using (var area = await StagingArea.OpenAsync(_install, release, hook, Ct))
        {
            await area.PrepareAsync(plan, Ct);
            var demoted = await area.CopyLocalSlotsAsync(plan, local, 4, Ct);
            Assert.Empty(demoted);
            await area.CheckpointAsync(Ct);
            Assert.True(await area.VerifyFileAsync(file, Ct));
        }
        Assert.Equal(file.Slots.Length, hook.Hits.Count(h => h == FaultPoints.LocalCopied));

        var snapshot = await StagingArea.ReadSnapshotAsync(_install, release, Ct);
        Assert.Equal(file.File.Size, snapshot.VerifiedBytes);
    }

    [Fact]
    public async Task CopyLocal_SourceChangedAfterIndex_DemotesSlot()
    {
        var (release, plan, local, content) = await RenameScenario();
        var file = plan.Staged.Single();
        // The player edits the file after indexing (size and mtime preserved, so a cache would not notice).
        var path = Path.Combine(_install, "a.bin");
        var mtime = File.GetLastWriteTimeUtc(path);
        var edited = (byte[])content.Clone();
        edited[file.Slots[1].TargetOffset + 5] ^= 0x5A;
        File.WriteAllBytes(path, edited);
        File.SetLastWriteTimeUtc(path, mtime);

        await using var area = await StagingArea.OpenAsync(_install, release, Ct);
        await area.PrepareAsync(plan, Ct);
        var demoted = await area.CopyLocalSlotsAsync(plan, local, 4, Ct);

        Assert.Equal([(file.FileIndex, 1)], demoted);
        await area.CheckpointAsync(Ct);
        var snapshot = await StagingArea.ReadSnapshotAsync(_install, release, Ct);
        Assert.False(snapshot.IsSlotVerified(file.FileIndex, 1));
        Assert.Equal(file.File.Size - file.Slots[1].Length, snapshot.VerifiedBytes);

        // Fetching the demoted slot completes the file.
        var replanned = PatchPlanner.Replan(plan, demoted);
        var chunk = file.Slots[1].ChunkIndex;
        await new StagingSink(area, replanned).OnChunkAsync(chunk, SlotBytes(file, 1, content), Ct);
        Assert.True(await area.VerifyFileAsync(file, Ct));
    }

    [Fact]
    public async Task CopyLocal_SourceDeleted_DemotesSlot()
    {
        var (release, plan, local, _) = await RenameScenario();
        var file = plan.Staged.Single();
        File.Delete(Path.Combine(_install, "a.bin"));

        await using var area = await StagingArea.OpenAsync(_install, release, Ct);
        await area.PrepareAsync(plan, Ct);
        var demoted = await area.CopyLocalSlotsAsync(plan, local, 4, Ct);

        Assert.Equal(Enumerable.Range(0, file.Slots.Length).Select(s => (file.FileIndex, s)), demoted);
    }

    [Fact]
    public async Task CopyLocal_SourceChangedDuringCopy_DemotesLaterSlots()
    {
        var (release, plan, local, content) = await RenameScenario();
        var file = plan.Staged.Single();
        var path = Path.Combine(_install, "a.bin");
        var hook = new CountingHook();
        int fired = 0;
        hook.OnHit = point =>
        {
            if (point != FaultPoints.LocalCopied || Interlocked.Exchange(ref fired, 1) == 1) return;
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            fs.Write(new byte[content.Length]); // zero the whole source
        };

        await using var area = await StagingArea.OpenAsync(_install, release, hook, Ct);
        await area.PrepareAsync(plan, Ct);
        var demoted = await area.CopyLocalSlotsAsync(plan, local, 1, Ct);

        Assert.Equal(file.Slots.Length - 1, demoted.Count);
        Assert.DoesNotContain((file.FileIndex, 0), demoted);
    }

    [Fact]
    public async Task CopyLocal_Cancelled_Throws_DoesNotDemote()
    {
        var (release, plan, local, _) = await RenameScenario();
        await using var area = await StagingArea.OpenAsync(_install, release, Ct);
        await area.PrepareAsync(plan, Ct);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => area.CopyLocalSlotsAsync(plan, local, 2, cts.Token));
    }

    [Fact]
    public async Task VerifyFile_DetectsMismatch()
    {
        var content = TestTrees.Random(20_000, 1);
        _fx.Tree.Add("a.bin", content);
        var release = await Release();
        var (plan, _) = await Plan(release);
        var file = plan.Staged.Single();

        await using var area = await StagingArea.OpenAsync(_install, release, Ct);
        await area.PrepareAsync(plan, Ct);
        Assert.False(await area.VerifyFileAsync(file, Ct)); // zero-filled
        for (int s = 0; s < file.Slots.Length; s++) await WriteSlot(area, file, s, content);
        Assert.True(await area.VerifyFileAsync(file, Ct));

        var tampered = (byte[])content.Clone();
        tampered[100] ^= 1;
        await area.WriteSlotAsync(file.FileIndex, 0, 0, SlotBytes(file, 0, tampered), Ct);
        Assert.False(await area.VerifyFileAsync(file, Ct));
    }

    [Fact]
    public async Task InvalidateFile_DropsClaims()
    {
        var content = TestTrees.Random(20_000, 1);
        _fx.Tree.Add("a.bin", content);
        var release = await Release();
        var (plan, _) = await Plan(release);
        var file = plan.Staged.Single();

        await using (var area = await StagingArea.OpenAsync(_install, release, Ct))
        {
            await area.PrepareAsync(plan, Ct);
            for (int s = 0; s < file.Slots.Length; s++) await WriteSlot(area, file, s, content);
            await area.CheckpointAsync(Ct);
            await WriteSlot(area, file, 0, content); // pending, not yet checkpointed
            area.InvalidateFile(file.FileIndex);
            await area.CheckpointAsync(Ct);
            Assert.Equal(file.File.Size, new FileInfo(area.GetStagedPath(file.FileIndex)).Length);
        }

        var snapshot = await StagingArea.ReadSnapshotAsync(_install, release, Ct);
        Assert.Equal(0, snapshot.VerifiedBytes);
    }

    [Fact]
    public async Task InvalidateFile_ZeroFillsInPlace()
    {
        var content = TestTrees.Random(20_000, 1);
        _fx.Tree.Add("a.bin", content);
        var release = await Release();
        var (plan, _) = await Plan(release);
        var file = plan.Staged.Single();

        await using var area = await StagingArea.OpenAsync(_install, release, Ct);
        await area.PrepareAsync(plan, Ct);
        for (int s = 0; s < file.Slots.Length; s++) await WriteSlot(area, file, s, content);
        await area.CheckpointAsync(Ct);

        // A reader holding the .part sees the zero-filling: the same file is truncated and extended, never replaced
        // (on Windows, delete + CreateNew under such a handle fails; on Unix the reader would keep the old inode).
        using var reader = new FileStream(area.GetStagedPath(file.FileIndex), FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        area.InvalidateFile(file.FileIndex);

        Assert.Equal(file.File.Size, reader.Length);
        var bytes = new byte[reader.Length];
        reader.Position = 0;
        reader.ReadExactly(bytes);
        Assert.All(bytes, b => Assert.Equal(0, b));
    }

    [Fact]
    public async Task Checkpoint_HookThrows_LaterCheckpointsStillAppend()
    {
        var content = TestTrees.Random(20_000, 1);
        _fx.Tree.Add("a.bin", content);
        var release = await Release();
        var (plan, _) = await Plan(release);
        var file = plan.Staged.Single();
        var hook = new CountingHook();
        int thrown = 0;
        hook.OnHit = p =>
        {
            if (p == FaultPoints.Checkpoint && Interlocked.Exchange(ref thrown, 1) == 0) throw new IOException("disk full");
        };

        await using (var area = await StagingArea.OpenAsync(_install, release, hook, Ct))
        {
            await area.PrepareAsync(plan, Ct);
            await WriteSlot(area, file, 0, content);
            await Assert.ThrowsAsync<IOException>(() => area.CheckpointAsync(Ct));
            await WriteSlot(area, file, 1, content);
            await area.CheckpointAsync(Ct);
        }

        var snapshot = await StagingArea.ReadSnapshotAsync(_install, release, Ct);
        Assert.True(snapshot.IsSlotVerified(file.FileIndex, 0));
        Assert.True(snapshot.IsSlotVerified(file.FileIndex, 1));
    }

    [Fact]
    public async Task DeleteAll_RemovesStagingDirectory()
    {
        var release = await ReleaseWithOneFile();
        var (plan, _) = await Plan(release);
        var area = await StagingArea.OpenAsync(_install, release, Ct);
        await area.PrepareAsync(plan, Ct);
        await area.DeleteAllAsync();
        await area.DisposeAsync();
        Assert.False(Directory.Exists(StagingDir));
    }

    [Fact]
    public async Task HandleCache_NeverEvictsLeasedHandle()
    {
        var dir = Path.Combine(_fx.Tree.Root, "handles");
        Directory.CreateDirectory(dir);
        var paths = Enumerable.Range(0, 4).Select(i => Path.Combine(dir, $"h{i}")).ToArray();
        foreach (var p in paths) File.WriteAllBytes(p, new byte[16]);

        using var cache = new StagedHandleCache(capacity: 2);
        var leases = new StagedHandleCache.Lease[3];
        await Parallel.ForAsync(0, 3, Ct, (i, _) =>
        {
            leases[i] = cache.Rent(paths[i]);
            return ValueTask.CompletedTask;
        });
        Assert.Equal(3, cache.OpenCount); // over capacity: nothing idle to evict

        for (int i = 0; i < 3; i++)
            await RandomAccess.WriteAsync(leases[i].Handle, new byte[] { (byte)(i + 1) }, 0, Ct);
        using (var fourth = cache.Rent(paths[3]))
            await RandomAccess.WriteAsync(fourth.Handle, new byte[] { 4 }, 0, Ct);
        for (int i = 0; i < 3; i++)
            Assert.False(leases[i].Handle.IsClosed);

        foreach (var l in leases) l.Dispose();
        Assert.True(cache.OpenCount <= 2);
        for (int i = 0; i < 4; i++) Assert.Equal(i + 1, ReadShared(paths[i])[0]);

        // Renting an open path shares the handle.
        using var a = cache.Rent(paths[0]);
        using var b = cache.Rent(paths[0]);
        Assert.Same(a.Handle, b.Handle);
    }
}
