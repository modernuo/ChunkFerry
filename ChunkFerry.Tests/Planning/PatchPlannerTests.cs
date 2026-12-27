using System.Collections;
using System.Security.Cryptography;
using ChunkFerry.Common.Chunking;
using ChunkFerry.Common.Manifest;
using ChunkFerry.Common.Release;
using ChunkFerry.SDK.Engine;
using ChunkFerry.SDK.Fetch;
using ChunkFerry.SDK.Formats;
using ChunkFerry.SDK.Index;
using ChunkFerry.SDK.Install;
using ChunkFerry.SDK.Planning;
using ChunkFerry.SDK.Release;
using ChunkFerry.SDK.Staging;
using ChunkFerry.Tests.Infrastructure;

namespace ChunkFerry.Tests.Planning;

public sealed class PatchPlannerTests : IDisposable
{
    private readonly ReleaseFixture _fx = new();
    private readonly string _install;

    public PatchPlannerTests()
    {
        _install = Path.Combine(_fx.Tree.Root, "install");
        Directory.CreateDirectory(_install);
    }

    public void Dispose() => _fx.Dispose();

    private static readonly InstallState NoState = new();

    private static readonly ManagedSet AllRules = new() { Mode = ManagedMode.Rules, Rules = [new(ManagedRuleKind.Include, "**")] };

    private async Task<LoadedRelease> Release(string version = "1.0.0", IReadOnlyList<(string, UpdateStrategy)>? overrides = null,
        ManagedSet? managed = null)
    {
        await _fx.BuildAsync(version, strategyOverrides: overrides, managed: managed);
        return await ManifestLoader.LoadAsync(_fx.Storage, ReleaseFixture.Prefix(version), version,
            UnsignedManifestVerifier.Instance, CancellationToken.None);
    }

    private void Put(string relative, byte[] data)
    {
        var full = Path.Combine(_install, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllBytes(full, data);
        File.SetLastWriteTimeUtc(full, DateTime.UtcNow.AddMinutes(-5));
    }

    private Task<LocalChunkIndex> Index(LoadedRelease release, InstallState state)
    {
        var cache = ChunkCache.Load(Path.Combine(_fx.Tree.Root, "cc.bin"), release.Manifest.Chunking, out _);
        return LocalChunkIndex.BuildAsync(_install, IndexScope.ComputeSources(release.Manifest, ManagedScope.Create(release.Manifest), state), release.Manifest.Chunking,
            new FastCDCChunker(), FormatRegistry.Empty, cache, 2, null, CancellationToken.None);
    }

    private async Task<PatchPlan> Plan(LoadedRelease release, InstallState? state = null, StagingSnapshot? staged = null,
        PlannerOptions? options = null)
    {
        state ??= NoState;
        var local = await Index(release, state);
        return PatchPlanner.Plan(release, local, staged ?? StagingSnapshot.Empty, state, options ?? new PlannerOptions());
    }

    private static int FileIndex(LoadedRelease release, string path) =>
        release.Manifest.Files.Select((f, i) => (f, i)).Single(x => x.f.Path == path).i;

    private static string Sha(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data));

    private static LoadedRelease WithFormat(LoadedRelease release, string path, string format) =>
        release with
        {
            Manifest = release.Manifest with
            {
                Files = release.Manifest.Files.Select(f => f.Path == path ? f with { Format = format } : f).ToList(),
            },
        };

    [Fact]
    public async Task Plan_UnchangedTree_AllUpToDate_NoRequests()
    {
        var a = TestTrees.Random(20_000, 1);
        var b = TestTrees.Random(7_000, 2);
        _fx.Tree.Add("a.bin", a);
        _fx.Tree.Add("d/b.bin", b);
        var release = await Release();
        Put("a.bin", a);
        Put("d/b.bin", b);

        var plan = await Plan(release);

        Assert.All(plan.Decisions.Values, d => Assert.Equal(FileDecision.UpToDate, d));
        Assert.Empty(plan.Staged);
        Assert.Empty(plan.RemotePlacements);
        Assert.Equal(0, plan.Fetch.RequestCount);
        Assert.Equal(2, plan.Summary.FilesUpToDate);
        Assert.Equal(0, plan.Summary.RequestCount);
        Assert.Equal(0, plan.Summary.StagingBytesRequired);
    }

    [Fact]
    public async Task Plan_FreshInstall_AllRemote_ChunkCountEqualsUnique()
    {
        var dup = TestTrees.Random(9_000, 3);
        _fx.Tree.Add("a.bin", TestTrees.Random(20_000, 1));
        _fx.Tree.Add("dup1.bin", dup);
        _fx.Tree.Add("x/dup2.bin", dup);
        var release = await Release();

        var plan = await Plan(release, options: new PlannerOptions { Fetch = new FetchPlannerOptions { MultiRange = true } });

        Assert.All(plan.Decisions.Values, d => Assert.Equal(FileDecision.Stage, d));
        Assert.All(plan.Staged.SelectMany(f => f.Slots), s => Assert.Equal(SlotSource.Remote, s.Source));
        Assert.Equal(release.Chunks.Chunks.Count, plan.Summary.ChunksToFetch);
        Assert.Equal(release.Chunks.Chunks.Count, plan.RemotePlacements.Count);
        Assert.Equal(plan.Fetch.WireBytes, plan.Summary.WireBytes);
        Assert.Equal(plan.Fetch.RequestCount, plan.Summary.RequestCount);
        Assert.True(plan.Fetch.Options!.MultiRange);
        Assert.Equal(0, plan.Summary.BytesFromLocal);
    }

    /// <summary>The state of an install where this client put <paramref name="content"/> at <paramref name="path"/>.</summary>
    private static InstallState Installed(string path, byte[] content) => new()
    {
        Version = "1.0.0",
        ManagedFiles = [path],
        OriginalHashes = new Dictionary<string, string>
        {
            [path] = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(content)),
        },
    };

    [Fact]
    public async Task Plan_RenamedFile_AllLocal_ZeroFetch()
    {
        // Rename reuse goes through the tombstone: the old path is listed, so it is indexed.
        var content = TestTrees.Random(30_000, 4);
        _fx.Tree.Add("b/a2.bin", content);
        _fx.Tree.Add("a.bin", content);
        var release = await Release("2.0.0", [("a.bin", UpdateStrategy.Delete)]);
        Put("a.bin", content); // v1 location
        var state = Installed("a.bin", content);

        var plan = await Plan(release, state);

        Assert.Equal(FileDecision.Stage, plan.Decisions["b/a2.bin"]);
        Assert.Equal(FileDecision.Delete, plan.Decisions["a.bin"]);
        Assert.All(plan.Staged.Single().Slots, s => Assert.Equal(SlotSource.Local, s.Source));
        Assert.Equal(0, plan.Summary.ChunksToFetch);
        Assert.Equal(0, plan.Summary.RequestCount);
        Assert.Equal(content.Length, plan.Summary.BytesFromLocal);
    }

    [Fact]
    public async Task Plan_RenamedFile_NoTombstone_OldPathNotRead()
    {
        // Exact mode without a tombstone: a.bin is no longer in the managed set, so it is never read, even though the
        // previous install managed it. Everything is fetched.
        var content = TestTrees.Random(30_000, 4);
        _fx.Tree.Add("b/a2.bin", content);
        var release = await Release("2.0.0");
        Put("a.bin", content);
        var state = new InstallState { Version = "1.0.0", ManagedFiles = ["a.bin"] };

        var local = await Index(release, state);
        var plan = PatchPlanner.Plan(release, local, StagingSnapshot.Empty, state, new PlannerOptions());

        Assert.DoesNotContain(local.Files, f => f.Path == "a.bin");
        Assert.All(plan.Staged.Single().Slots, s => Assert.Equal(SlotSource.Remote, s.Source));
        Assert.Equal(0, plan.Summary.BytesFromLocal);
        Assert.Empty(plan.Deletes);
    }

    [Fact]
    public async Task Plan_ChunkUsedTwice_OnePlacementListOfTwo()
    {
        var dup = TestTrees.Random(9_000, 3);
        _fx.Tree.Add("dup1.bin", dup);
        _fx.Tree.Add("x/dup2.bin", dup);
        var release = await Release();

        var plan = await Plan(release);

        var i1 = FileIndex(release, "dup1.bin");
        var i2 = FileIndex(release, "x/dup2.bin");
        var chunks = release.Chunks.GetFileChunks(i1).ToArray();
        Assert.True(chunks.Length > 1);
        Assert.Equal(chunks.Length, plan.RemotePlacements.Count);
        for (int s = 0; s < chunks.Length; s++)
        {
            var placements = plan.RemotePlacements[chunks[s]];
            Assert.Equal(2, placements.Length);
            Assert.Contains(placements, p => p.FileIndex == i1 && p.SlotIndex == s);
            Assert.Contains(placements, p => p.FileIndex == i2 && p.SlotIndex == s);
            Assert.All(placements, p => Assert.Equal(plan.Staged.Single(f => f.FileIndex == p.FileIndex).Slots[s].TargetOffset, p.TargetOffset));
        }
        Assert.Equal(chunks.Length, plan.Summary.ChunksToFetch);
    }

    [Fact]
    public async Task Plan_StagedSlotsExcluded()
    {
        _fx.Tree.Add("a.bin", TestTrees.Random(20_000, 1));
        var release = await Release();
        var fi = FileIndex(release, "a.bin");
        var bits = new BitArray(release.Chunks.GetFileChunks(fi).Length);
        bits[0] = bits[1] = bits[2] = true;
        var snapshot = new StagingSnapshot(new Dictionary<int, BitArray> { [fi] = bits });

        var plan = await Plan(release, staged: snapshot);

        var slots = plan.Staged.Single().Slots;
        Assert.Equal([SlotSource.Staged, SlotSource.Staged, SlotSource.Staged], slots.Take(3).Select(s => s.Source));
        Assert.All(slots.Skip(3), s => Assert.Equal(SlotSource.Remote, s.Source));
        Assert.Equal(slots.Take(3).Sum(s => (long)s.Length), plan.Summary.BytesAlreadyStaged);
        Assert.Equal(slots.Length - 3, plan.Summary.ChunksToFetch);
        foreach (var s in slots.Take(3)) Assert.False(plan.RemotePlacements.ContainsKey(s.ChunkIndex));
    }

    [Fact]
    public async Task Plan_CreateOnlyExisting_Skipped()
    {
        _fx.Tree.Add("user.cfg", TestTrees.Random(3_000, 5));
        _fx.Tree.Add("fresh.cfg", TestTrees.Random(3_000, 6));
        var release = await Release(overrides: [("*.cfg", UpdateStrategy.CreateOnly)]);
        Put("user.cfg", TestTrees.Random(2_000, 50));

        var plan = await Plan(release);

        Assert.Equal(FileDecision.SkipCreateOnly, plan.Decisions["user.cfg"]);
        Assert.Equal(FileDecision.Stage, plan.Decisions["fresh.cfg"]);
        Assert.Equal(1, plan.Summary.FilesSkipped);
        Assert.Equal("fresh.cfg", plan.Staged.Single().File.Path);
    }

    [Fact]
    public async Task Plan_UpdateIfNotModified_LocalEdit_Skipped()
    {
        _fx.Tree.Add("opt.ini", TestTrees.Random(3_000, 7));
        var release = await Release("2.0.0", [("*.ini", UpdateStrategy.UpdateIfNotModified)]);
        var installed = TestTrees.Random(3_000, 70);
        Put("opt.ini", TestTrees.Random(3_000, 71)); // edited after install
        var state = new InstallState
        {
            ManagedFiles = ["opt.ini"],
            OriginalHashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["opt.ini"] = Sha(installed) },
        };

        var plan = await Plan(release, state);

        Assert.Equal(FileDecision.SkipLocallyModified, plan.Decisions["opt.ini"]);
        Assert.Empty(plan.Staged);
        Assert.Empty(plan.Warnings);
    }

    [Fact]
    public async Task Plan_UpdateIfNotModified_Unedited_Staged()
    {
        _fx.Tree.Add("opt.ini", TestTrees.Random(3_000, 7));
        var release = await Release("2.0.0", [("*.ini", UpdateStrategy.UpdateIfNotModified)]);
        var installed = TestTrees.Random(3_000, 70);
        Put("opt.ini", installed);
        var state = new InstallState
        {
            ManagedFiles = ["opt.ini"],
            OriginalHashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["opt.ini"] = Sha(installed) },
        };

        var plan = await Plan(release, state);

        Assert.Equal(FileDecision.Stage, plan.Decisions["opt.ini"]);
    }

    [Fact]
    public async Task Plan_UpdateIfNotModified_NoOriginalHash_Differs_SkippedWithWarning()
    {
        _fx.Tree.Add("opt.ini", TestTrees.Random(3_000, 7));
        var release = await Release(overrides: [("*.ini", UpdateStrategy.UpdateIfNotModified)]);
        Put("opt.ini", TestTrees.Random(3_000, 71));

        var plan = await Plan(release);

        Assert.Equal(FileDecision.SkipLocallyModified, plan.Decisions["opt.ini"]);
        Assert.Contains(plan.Warnings, w => w.Path == "opt.ini" && w.Code == PatchWarningCodes.NoBaseHash);
    }

    [Fact]
    public async Task Plan_UpdateIfNotModified_NoOriginalHash_AbsentOrEqual_NotSkipped()
    {
        var same = TestTrees.Random(3_000, 7);
        _fx.Tree.Add("same.ini", same);
        _fx.Tree.Add("absent.ini", TestTrees.Random(3_000, 8));
        var release = await Release(overrides: [("*.ini", UpdateStrategy.UpdateIfNotModified)]);
        Put("same.ini", same);

        var plan = await Plan(release);

        Assert.Equal(FileDecision.UpToDate, plan.Decisions["same.ini"]);
        Assert.Equal(FileDecision.Stage, plan.Decisions["absent.ini"]);
        Assert.Empty(plan.Warnings);
    }

    [Fact]
    public async Task Plan_DeleteExisting_ListedOnce()
    {
        _fx.Tree.Add("keep.bin", TestTrees.Random(4_000, 9));
        _fx.Tree.Add("old.bin", TestTrees.Random(4_000, 10));
        _fx.Tree.Add("gone.bin", TestTrees.Random(4_000, 11));
        var release = await Release("2.0.0", [("old.bin", UpdateStrategy.Delete), ("gone.bin", UpdateStrategy.Delete)]);
        var old = TestTrees.Random(4_000, 12);
        Put("old.bin", old);
        var state = Installed("old.bin", old);

        var plan = await Plan(release, state);

        Assert.Equal(["old.bin"], plan.Deletes);
        Assert.Equal(FileDecision.Delete, plan.Decisions["old.bin"]);
        Assert.Equal(FileDecision.UpToDate, plan.Decisions["gone.bin"]); // already absent
        Assert.Equal(1, plan.Summary.FilesToDelete);
        Assert.Equal("keep.bin", plan.Staged.Single().File.Path);
    }

    [Fact]
    public async Task Plan_DeleteTombstone_MatchesNoOtherRule()
    {
        // A tombstone has the SHA-256 of nothing: an existing empty file must still be deleted, not "up to date".
        _fx.Tree.Add("old.bin", TestTrees.Random(4_000, 10));
        var release = await Release("2.0.0", [("old.bin", UpdateStrategy.Delete)]);
        Put("old.bin", []);

        var plan = await Plan(release, Installed("old.bin", []));

        Assert.Equal(FileDecision.Delete, plan.Decisions["old.bin"]);
        Assert.Empty(plan.Staged);
    }

    [Fact]
    public async Task Plan_EmptyFile_StagedWithZeroSlots()
    {
        _fx.Tree.Add("empty.bin", []);
        var release = await Release();

        var plan = await Plan(release);

        Assert.Equal(UpdateStrategy.Delta, release.Manifest.Files.Single().Strategy); // a real file, not a tombstone
        Assert.Equal(FileDecision.Stage, plan.Decisions["empty.bin"]);
        var file = plan.Staged.Single();
        Assert.Empty(file.Slots);
        Assert.Equal(0, plan.Summary.ChunksToFetch);
        Assert.Equal(0, plan.Summary.RequestCount);
    }

    /// <summary>The three plain strategies are one policy: old manifests and owner choices with any of them update the same way.</summary>
    [Fact]
    public async Task Plan_PlainStrategies_GiveTheSamePlan()
    {
        var v1 = TestTrees.Random(60_000, 21);
        _fx.Tree.Add("a.bin", v1.Concat(TestTrees.Random(2_000, 22)).ToArray());
        var release = await Release();
        Put("a.bin", v1);
        var state = new InstallState { ManagedFiles = ["a.bin"] };

        var plans = new List<PatchPlan>();
        foreach (var strategy in new[] { UpdateStrategy.Delta, UpdateStrategy.HashCheck, UpdateStrategy.AlwaysCompressed })
        {
            var labelled = release with
            {
                Manifest = release.Manifest with { Files = [.. release.Manifest.Files.Select(f => f with { Strategy = strategy })] },
            };
            plans.Add(await Plan(labelled, state));
        }

        Assert.True(plans[0].Summary.BytesFromLocal > 0);
        Assert.All(plans, p => Assert.Equal(plans[0].Summary, p.Summary));
        Assert.All(plans, p => Assert.Equal(plans[0].Staged.Single().Slots, p.Staged.Single().Slots));
    }

    [Fact]
    public async Task Plan_UnknownFormat_UsesDefaultStrategy()
    {
        _fx.Tree.Add("a.uop", TestTrees.Random(10_000, 13));
        var release = WithFormat(await Release(), "a.uop", "unknown-format");

        var plan = await Plan(release);

        Assert.Equal(release.Chunks.GetFileChunks(0).Length, plan.Staged.Single().Slots.Length);
        Assert.Equal(release.Chunks.GetFileChunks(0).ToArray(), plan.Staged.Single().Slots.Select(s => s.ChunkIndex));
    }

    private sealed class RecordingStrategy : IFilePlanStrategy
    {
        public readonly List<(int FileIndex, string Path)> Calls = [];

        public FilePlan Plan(int fileIndex, ReleaseFile file, PlanContext context)
        {
            Calls.Add((fileIndex, file.Path));
            return ChunkListFilePlanStrategy.Instance.Plan(fileIndex, file, context);
        }
    }

    [Fact]
    public async Task Plan_RegisteredFormat_DispatchesToStrategy()
    {
        _fx.Tree.Add("a.uop", TestTrees.Random(10_000, 13));
        _fx.Tree.Add("plain.bin", TestTrees.Random(10_000, 14));
        var release = WithFormat(await Release(), "a.uop", "fake");
        var strategy = new RecordingStrategy();

        var plan = await Plan(release, options: new PlannerOptions
        {
            FormatStrategies = new Dictionary<string, IFilePlanStrategy> { ["fake"] = strategy },
        });

        Assert.Equal([(FileIndex(release, "a.uop"), "a.uop")], strategy.Calls);
        Assert.Equal(2, plan.Staged.Count);
    }

    private sealed class WrongIndexStrategy : IFilePlanStrategy
    {
        public FilePlan Plan(int fileIndex, ReleaseFile file, PlanContext context)
        {
            var plan = ChunkListFilePlanStrategy.Instance.Plan(fileIndex, file, context);
            return new FilePlan { FileIndex = fileIndex + 1, File = plan.File, Slots = plan.Slots };
        }
    }

    [Fact]
    public async Task Plan_StrategyReturnsWrongFileIndex_Throws()
    {
        _fx.Tree.Add("a.uop", TestTrees.Random(10_000, 13));
        var release = WithFormat(await Release(), "a.uop", "fake");

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => Plan(release, options: new PlannerOptions
        {
            FormatStrategies = new Dictionary<string, IFilePlanStrategy> { ["fake"] = new WrongIndexStrategy() },
        }));
        Assert.Contains("a.uop", ex.Message);
    }

    [Fact]
    public async Task Plan_SlotBothStagedAndLocal_StagedWins()
    {
        var v1 = TestTrees.Random(30_000, 15);
        _fx.Tree.Add("a.bin", v1.Concat(TestTrees.Random(2_000, 16)).ToArray());
        var release = await Release("2.0.0");
        Put("a.bin", v1); // every leading chunk also exists locally
        var state = new InstallState { ManagedFiles = ["a.bin"] };
        var fi = FileIndex(release, "a.bin");
        var bits = new BitArray(release.Chunks.GetFileChunks(fi).Length);
        bits[0] = bits[1] = true;

        var withoutStaging = await Plan(release, state);
        var plan = await Plan(release, state, new StagingSnapshot(new Dictionary<int, BitArray> { [fi] = bits }));

        Assert.Equal(SlotSource.Local, withoutStaging.Staged.Single().Slots[0].Source); // the precondition
        Assert.Equal(SlotSource.Local, withoutStaging.Staged.Single().Slots[1].Source);
        var slots = plan.Staged.Single().Slots;
        Assert.Equal(SlotSource.Staged, slots[0].Source);
        Assert.Equal(SlotSource.Staged, slots[1].Source);
        Assert.Equal(slots[0].Length + slots[1].Length, plan.Summary.BytesAlreadyStaged);
        Assert.Equal(withoutStaging.Summary.BytesFromLocal - plan.Summary.BytesAlreadyStaged, plan.Summary.BytesFromLocal);
    }

    [Fact]
    public async Task Replan_ArgumentGuards()
    {
        var v1 = TestTrees.Random(30_000, 15);
        _fx.Tree.Add("a.bin", v1.Concat(TestTrees.Random(2_000, 16)).ToArray());
        _fx.Tree.Add("same.bin", TestTrees.Random(3_000, 17));
        var release = await Release("2.0.0");
        Put("a.bin", v1);
        Put("same.bin", TestTrees.Random(3_000, 17)); // up to date, so not staged
        var plan = await Plan(release, new InstallState { ManagedFiles = ["a.bin"] });
        var fi = FileIndex(release, "a.bin");
        var slotCount = plan.Staged.Single().Slots.Length;

        Assert.Throws<ArgumentNullException>(() => PatchPlanner.Replan(null!, []));
        Assert.Throws<ArgumentNullException>(() => PatchPlanner.Replan(plan, null!));
        Assert.Throws<ArgumentException>(() => PatchPlanner.Replan(plan, [(FileIndex(release, "same.bin"), 0)]));
        Assert.Throws<ArgumentException>(() => PatchPlanner.Replan(plan, [(999, 0)]));
        Assert.Throws<ArgumentOutOfRangeException>(() => PatchPlanner.Replan(plan, [(fi, slotCount)]));
        Assert.Throws<ArgumentOutOfRangeException>(() => PatchPlanner.Replan(plan, [(fi, -1)]));
        Assert.Equal(plan.Summary, PatchPlanner.Replan(plan, []).Summary); // nothing demoted, same plan
    }

    [Fact]
    public async Task Replan_DemotedSlots_AddedToFetch()
    {
        var v1 = TestTrees.Random(30_000, 15);
        _fx.Tree.Add("a.bin", v1.Concat(TestTrees.Random(2_000, 16)).ToArray());
        var release = await Release("2.0.0");
        Put("a.bin", v1);

        var plan = await Plan(release, new InstallState { ManagedFiles = ["a.bin"] });
        var slots = plan.Staged.Single().Slots;
        var localSlots = Enumerable.Range(0, slots.Length).Where(i => slots[i].Source == SlotSource.Local).Take(2).ToArray();
        Assert.Equal(2, localSlots.Length);
        var fi = plan.Staged.Single().FileIndex;

        var replanned = PatchPlanner.Replan(plan, localSlots.Select(s => (fi, s)).ToArray());

        Assert.Equal(plan.Summary.ChunksToFetch + 2, replanned.Summary.ChunksToFetch);
        Assert.Equal(plan.Summary.BytesFromLocal - localSlots.Sum(s => (long)slots[s].Length), replanned.Summary.BytesFromLocal);
        foreach (var s in localSlots)
        {
            Assert.Equal(SlotSource.Remote, replanned.Staged.Single().Slots[s].Source);
            Assert.Contains(new Placement(fi, s, slots[s].TargetOffset), replanned.RemotePlacements[slots[s].ChunkIndex]);
            Assert.Equal(SlotSource.Local, plan.Staged.Single().Slots[s].Source); // original plan untouched
        }
        Assert.Same(plan.Fetch.Options, replanned.Fetch.Options);
    }

    [Fact]
    public async Task RefetchFile_FetchesOnlyThatFile_AllSlotsRemote()
    {
        var v1 = TestTrees.Random(30_000, 15);
        _fx.Tree.Add("a.bin", v1.Concat(TestTrees.Random(2_000, 16)).ToArray());
        _fx.Tree.Add("b.bin", TestTrees.Random(8_000, 17));
        var release = await Release("2.0.0");
        Put("a.bin", v1);

        var plan = await Plan(release, new InstallState { ManagedFiles = ["a.bin"] });
        var ai = FileIndex(release, "a.bin");

        var retry = PatchPlanner.RefetchFile(plan, ai);

        var file = retry.Staged.Single();
        Assert.Equal(ai, file.FileIndex);
        Assert.All(file.Slots, s => Assert.Equal(SlotSource.Remote, s.Source));
        Assert.All(retry.RemotePlacements.Values.SelectMany(p => p), p => Assert.Equal(ai, p.FileIndex));
        Assert.Equal(release.Chunks.GetFileChunks(ai).ToArray().Distinct().Count(), retry.Summary.ChunksToFetch);
        Assert.Empty(retry.Deletes);
    }

    [Fact]
    public async Task Plan_StagingBytesRequired_IsSumOfStagedSizes()
    {
        var same = TestTrees.Random(5_000, 18);
        _fx.Tree.Add("same.bin", same);
        _fx.Tree.Add("a.bin", TestTrees.Random(12_345, 19));
        _fx.Tree.Add("d/b.bin", TestTrees.Random(6_789, 20));
        var release = await Release();
        Put("same.bin", same);

        var plan = await Plan(release);

        Assert.Equal(12_345 + 6_789, plan.Summary.StagingBytesRequired);
        Assert.Equal(2, plan.Summary.FilesToUpdate);
    }

    [Fact]
    public async Task Plan_TargetDirectoryIsUnlistedManagedFile_NotAConflict()
    {
        // A previously managed file where a directory is needed is the engine's to delete (version skip), not a conflict.
        _fx.Tree.Add("data/x.bin", TestTrees.Random(2_000, 21));
        var release = await Release("2.0.0", managed: AllRules); // DATA stays in scope, so it is indexed
        Put("DATA", TestTrees.Random(1_000, 22)); // v1 file, case differs
        var state = new InstallState { ManagedFiles = ["DATA"] };
        var local = await Index(release, state);
        Assert.Contains(local.Files, f => f.Path == "DATA");

        var plan = PatchPlanner.Plan(release, local, StagingSnapshot.Empty, state, new PlannerOptions());
        Assert.Equal("data/x.bin", plan.Staged.Single().File.Path);

        var withDelete = PatchPlanner.WithBlockingParentDeletes(plan, ["DATA"]);
        Assert.Equal(["DATA"], withDelete.Deletes);
        Assert.Equal(1, withDelete.Summary.FilesToDelete);
        Assert.Same(withDelete, PatchPlanner.WithBlockingParentDeletes(withDelete, []));
    }

    [Fact]
    public async Task Plan_TargetDirectoryIsListedLiveFile_Throws()
    {
        // Only a hand-built manifest can list both (the validator rejects it); the planner still refuses.
        _fx.Tree.Add("data/x.bin", TestTrees.Random(2_000, 21));
        var built = await Release("2.0.0", managed: AllRules);
        var release = built with
        {
            Manifest = built.Manifest with
            {
                Files = [new ReleaseFile { Path = "DATA", Size = 1_000, Sha256 = new string('0', 64) }, .. built.Manifest.Files],
            },
        };
        Put("DATA", TestTrees.Random(1_000, 22));
        var state = new InstallState { ManagedFiles = ["DATA"] };
        var local = await Index(release, state);

        var ex = Assert.Throws<InstallPathConflictException>(() =>
            PatchPlanner.Plan(release, local, StagingSnapshot.Empty, state, new PlannerOptions()));
        Assert.Equal("data/x.bin", ex.Path);
        Assert.Equal("DATA", ex.Existing);
    }

    [Fact]
    public async Task Plan_TargetFileIsDirectoryOfUnlistedManagedFiles_NotAConflict()
    {
        // The engine may delete previously managed files in the way (version skip); the preflight reports the rest.
        _fx.Tree.Add("data", TestTrees.Random(2_000, 21));
        var release = await Release("2.0.0", managed: AllRules); // data/x.bin stays in scope, so it is indexed
        Put("data/x.bin", TestTrees.Random(1_000, 22)); // v1 layout
        var state = new InstallState { ManagedFiles = ["data/x.bin"] };
        var local = await Index(release, state);
        Assert.Contains(local.Files, f => f.Path == "data/x.bin");

        var plan = PatchPlanner.Plan(release, local, StagingSnapshot.Empty, state, new PlannerOptions());
        Assert.Equal("data", plan.Staged.Single().File.Path);
    }

    [Fact]
    public async Task Plan_TargetFileIsDirectoryOfListedLiveFile_Throws()
    {
        // Only a hand-built manifest can list both (the validator rejects it); the planner still refuses.
        _fx.Tree.Add("data", TestTrees.Random(2_000, 21));
        var built = await Release("2.0.0", managed: AllRules);
        var release = built with
        {
            Manifest = built.Manifest with
            {
                Files = [.. built.Manifest.Files, new ReleaseFile { Path = "data/x.bin", Size = 1_000, Sha256 = new string('0', 64) }],
            },
        };
        Put("data/x.bin", TestTrees.Random(1_000, 22));
        var local = await Index(release, NoState);

        var ex = Assert.Throws<InstallPathConflictException>(() =>
            PatchPlanner.Plan(release, local, StagingSnapshot.Empty, NoState, new PlannerOptions()));
        Assert.Equal("data", ex.Path);
    }
}
