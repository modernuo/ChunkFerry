using System.Security.Cryptography;
using PatchSync.Common.Chunking;
using PatchSync.Common.Manifest;
using PatchSync.Common.Release;
using PatchSync.SDK.Engine;
using PatchSync.SDK.Formats;
using PatchSync.SDK.Index;
using PatchSync.SDK.Install;
using PatchSync.SDK.Planning;
using PatchSync.SDK.Release;
using PatchSync.SDK.Staging;
using PatchSync.Tests.Engine;
using PatchSync.Tests.Infrastructure;

namespace PatchSync.Tests.Planning;

/// <summary>
/// Plan decision (f): engine-maintained base hashes for <see cref="UpdateStrategy.UpdateIfNotModified"/> files, and
/// <see cref="InstallStateTransition"/>, the install state a commit records.
/// </summary>
public sealed class UpdateIfNotModifiedTests : IDisposable
{
    private const string Notes = "notes.txt";
    private static readonly CancellationToken None = CancellationToken.None;
    private static readonly IReadOnlyList<(string, UpdateStrategy)> NotesUinm = [(Notes, UpdateStrategy.UpdateIfNotModified)];

    private static readonly byte[] Target = "target contents"u8.ToArray();
    private static readonly byte[] BytesA = "contents A"u8.ToArray();
    private static readonly byte[] BytesB = "contents B"u8.ToArray();

    private readonly ReleaseFixture _fx = new();
    private string Install => Path.Combine(_fx.Tree.Root, "install");

    public UpdateIfNotModifiedTests() => Directory.CreateDirectory(Install);

    public void Dispose() => _fx.Dispose();

    private static string Sha(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data));

    private static byte[]? Bytes(string? token) => token switch
    {
        null => null,
        "T" => Target,
        "A" => BytesA,
        "B" => BytesB,
        _ => throw new ArgumentOutOfRangeException(nameof(token)),
    };

    private async Task<LoadedRelease> BuildAndLoadAsync(string version, IReadOnlyList<(string, UpdateStrategy)>? overrides = null)
    {
        await _fx.BuildAsync(version, strategyOverrides: overrides);
        return await ManifestLoader.LoadAsync(_fx.Storage, ReleaseFixture.Prefix(version), version,
            UnsignedManifestVerifier.Instance, None);
    }

    private void Put(string relative, byte[] data)
    {
        var full = Path.Combine(Install, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllBytes(full, data);
    }

    private async Task<PatchPlan> PlanAsync(LoadedRelease release, InstallState state, PlannerOptions? options = null)
    {
        var cache = ChunkCache.Load(Path.Combine(_fx.Tree.Root, "cc.bin"), release.Manifest.Chunking, out _);
        var local = await LocalChunkIndex.BuildAsync(Install,
            IndexScope.ComputeSources(release.Manifest, ManagedScope.Create(release.Manifest), state), release.Manifest.Chunking,
            new FastCDCChunker(), FormatRegistry.Empty, cache, 2, null, None);
        return PatchPlanner.Plan(release, local, StagingSnapshot.Empty, state, options ?? new PlannerOptions());
    }

    private static InstallState StateWithBase(string? baseHash) => new()
    {
        ManagedFiles = [Notes],
        OriginalHashes = baseHash is null
            ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [Notes] = baseHash },
    };

    private static LoadedRelease WithManifestBase(LoadedRelease release, string? baseHash) =>
        release with
        {
            Manifest = release.Manifest with
            {
                Files = release.Manifest.Files.Select(f => f.Path == Notes ? f with { BaseHash = baseHash } : f).ToList(),
            },
        };

    [Theory]
    // local, stateBase, manifestBaseHash → decision, warning code ("T" = target bytes; null local = file missing)
    [InlineData(null, null, null, FileDecision.Stage, null)]
    [InlineData(null, "B", "B", FileDecision.Stage, null)]
    [InlineData("T", null, null, FileDecision.UpToDate, null)]
    [InlineData("T", "B", null, FileDecision.UpToDate, null)]
    [InlineData("A", "A", null, FileDecision.Stage, null)]
    [InlineData("A", "B", null, FileDecision.SkipLocallyModified, null)]
    [InlineData("A", null, "A", FileDecision.Stage, null)]
    [InlineData("A", "B", "A", FileDecision.SkipLocallyModified, null)] // the engine's base wins over the manifest's
    [InlineData("A", null, "B", FileDecision.SkipLocallyModified, null)]
    [InlineData("A", null, null, FileDecision.SkipLocallyModified, PatchWarningCodes.NoBaseHash)]
    public async Task Decision_Table(string? local, string? stateBase, string? manifestBase, FileDecision expected, string? warningCode)
    {
        _fx.Tree.Add(Notes, Target);
        var release = WithManifestBase(await BuildAndLoadAsync("1.0.0", NotesUinm), Bytes(manifestBase) is { } m ? Sha(m) : null);
        if (Bytes(local) is { } bytes) Put(Notes, bytes);

        var plan = await PlanAsync(release, StateWithBase(Bytes(stateBase) is { } s ? Sha(s) : null));

        Assert.Equal(expected, plan.Decisions[Notes]);
        Assert.Equal(expected == FileDecision.Stage, plan.Staged.Any(f => f.File.Path == Notes));
        if (warningCode is null)
        {
            Assert.Empty(plan.Warnings);
        }
        else
        {
            var warning = Assert.Single(plan.Warnings);
            Assert.Equal(warningCode, warning.Code);
            Assert.Equal(Notes, warning.Path);
        }
    }

    [Theory]
    [InlineData("B")]
    [InlineData(null)]
    public async Task RestoreLocallyModified_StagesEditedFile(string? stateBase)
    {
        _fx.Tree.Add(Notes, Target);
        var release = await BuildAndLoadAsync("1.0.0", NotesUinm);
        Put(Notes, BytesA);

        var plan = await PlanAsync(release, StateWithBase(Bytes(stateBase) is { } s ? Sha(s) : null),
            new PlannerOptions { RestoreLocallyModified = true });

        Assert.Equal(FileDecision.Stage, plan.Decisions[Notes]);
        Assert.Empty(plan.Warnings);
    }

    [Fact]
    public async Task Next_RecordsTargetHashForCommittedAndUpToDate_KeepsBaseForSkipped()
    {
        _fx.Tree.Add("a.bin", BytesA);
        var built = await BuildAndLoadAsync("2.0.0");
        string H(char c) => new(c, 64);
        var release = built with
        {
            Manifest = built.Manifest with
            {
                Files =
                [
                    new ReleaseFile { Path = "staged.bin", Size = 1, Sha256 = H('1') },
                    new ReleaseFile { Path = "same.bin", Size = 1, Sha256 = H('2') },
                    new ReleaseFile { Path = "edited.ini", Size = 1, Sha256 = H('3'), Strategy = UpdateStrategy.UpdateIfNotModified },
                    new ReleaseFile { Path = "nobase.ini", Size = 1, Sha256 = H('4'), Strategy = UpdateStrategy.UpdateIfNotModified },
                    new ReleaseFile { Path = "player.cfg", Size = 1, Sha256 = H('5'), Strategy = UpdateStrategy.CreateOnly },
                ],
            },
        };
        var previous = new InstallState
        {
            Version = "1.0.0",
            ManagedFiles = ["staged.bin", "same.bin", "edited.ini", "nobase.ini", "player.cfg"],
            OriginalHashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["staged.bin"] = H('a'),
                ["edited.ini"] = H('b'),
                ["player.cfg"] = H('c'),
            },
        };
        var decisions = new Dictionary<string, FileDecision>(StringComparer.Ordinal)
        {
            ["staged.bin"] = FileDecision.Stage,
            ["same.bin"] = FileDecision.UpToDate,
            ["edited.ini"] = FileDecision.SkipLocallyModified,
            ["nobase.ini"] = FileDecision.SkipLocallyModified,
            ["player.cfg"] = FileDecision.SkipCreateOnly,
        };
        var now = new DateTime(2026, 12, 7, 1, 2, 3, DateTimeKind.Utc);

        var next = InstallStateTransition.Next(previous, release, decisions, now);

        Assert.Equal("2.0.0", next.Version);
        Assert.Equal(release.ManifestSha256, next.ManifestSha256);
        Assert.Equal(now, next.UpdatedUtc);
        Assert.Equal(H('1'), next.OriginalHashes["staged.bin"]);
        Assert.Equal(H('2'), next.OriginalHashes["same.bin"]);
        Assert.Equal(H('b'), next.OriginalHashes["edited.ini"]); // kept
        Assert.False(next.OriginalHashes.ContainsKey("nobase.ini")); // absent stays absent
        Assert.Equal(H('c'), next.OriginalHashes["player.cfg"]);
        Assert.Equal(H('1'), next.OriginalHashes["STAGED.BIN"]); // case-insensitive, like a loaded state
    }

    [Fact]
    public async Task Next_RemovesUnlistedAndDeletePaths()
    {
        _fx.Tree.Add("a.bin", BytesA);
        var built = await BuildAndLoadAsync("2.0.0");
        var empty = Sha([]);
        var release = built with
        {
            Manifest = built.Manifest with
            {
                Files =
                [
                    new ReleaseFile { Path = "kept.bin", Size = 1, Sha256 = new string('1', 64) },
                    new ReleaseFile { Path = "gone.bin", Size = 0, Sha256 = empty, Strategy = UpdateStrategy.Delete },
                ],
            },
        };
        var previous = new InstallState
        {
            ManagedFiles = ["kept.bin", "gone.bin", "unlisted.bin"],
            OriginalHashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["kept.bin"] = new('a', 64),
                ["gone.bin"] = new('b', 64),
                ["unlisted.bin"] = new('c', 64),
            },
        };
        var decisions = new Dictionary<string, FileDecision>(StringComparer.Ordinal)
        {
            ["kept.bin"] = FileDecision.UpToDate,
            ["gone.bin"] = FileDecision.Delete,
        };

        var next = InstallStateTransition.Next(previous, release, decisions, DateTime.UtcNow);

        Assert.Equal(new[] { "kept.bin" }, next.ManagedFiles);
        Assert.Equal(new[] { "kept.bin" }, next.OriginalHashes.Keys);
    }

    private PatchEngine Engine(IPatchFaultHook? hook = null) =>
        new(_fx.Storage, new PatchEngineOptions { FreeSpaceProbe = _ => long.MaxValue, FaultHook = hook });

    private string InstallPath(string relative) => Path.Combine(Install, relative);

    private async Task<string?> RecordedBaseAsync(string path) =>
        (await InstallState.LoadAsync(Install, None)).State.OriginalHashes.GetValueOrDefault(path);

    [Fact]
    public async Task EndToEnd_PlayerEdit_Kept_ThenRevert_Updated()
    {
        var v1 = "v1 notes\n"u8.ToArray();
        var v2 = "v2 notes\n"u8.ToArray();
        var v3 = "v3 notes\n"u8.ToArray();
        var edit = "player notes\n"u8.ToArray();
        _fx.Tree.Add("data.bin", TestTrees.Random(5_000, 1));
        _fx.Tree.Add(Notes, v1);
        var r1 = await BuildAndLoadAsync("1.0.0", NotesUinm);
        _fx.Tree.Add(Notes, v2);
        var r2 = await BuildAndLoadAsync("2.0.0", NotesUinm);
        _fx.Tree.Add(Notes, v3);
        var r3 = await BuildAndLoadAsync("3.0.0", NotesUinm);

        await Engine().PatchAsync(Install, r1, null, None);
        Assert.Equal(Sha(v1), await RecordedBaseAsync(Notes));

        File.WriteAllBytes(InstallPath(Notes), edit);
        var result = await Engine().PatchAsync(Install, r2, null, None);

        Assert.Equal(edit, File.ReadAllBytes(InstallPath(Notes)));
        Assert.Equal(FileDecision.SkipLocallyModified, result.Decisions[Notes]);
        Assert.Equal(1, result.Summary.FilesSkipped);
        Assert.Equal(Sha(v1), await RecordedBaseAsync(Notes)); // the base stays the v1 hash
        Assert.Equal("2.0.0", (await InstallState.LoadAsync(Install, None)).State.Version);

        File.WriteAllBytes(InstallPath(Notes), v1); // the player restores the v1 bytes
        result = await Engine().PatchAsync(Install, r3, null, None);

        Assert.Equal(v3, File.ReadAllBytes(InstallPath(Notes)));
        Assert.Equal(FileDecision.Stage, result.Decisions[Notes]);
        Assert.Equal(Sha(v3), await RecordedBaseAsync(Notes));
    }

    [Fact]
    public async Task EndToEnd_StrategySwitchedFromDelta_UsesEngineBase()
    {
        var v1 = "v1 notes\n"u8.ToArray();
        var v2 = "v2 notes\n"u8.ToArray();
        _fx.Tree.Add(Notes, v1);
        var r1 = await BuildAndLoadAsync("1.0.0"); // Delta
        _fx.Tree.Add(Notes, v2);
        var r2 = await BuildAndLoadAsync("2.0.0", NotesUinm);
        Assert.Null(r2.Manifest.Files.Single(f => f.Path == Notes).BaseHash);

        await Engine().PatchAsync(Install, r1, null, None);
        Assert.Equal(Sha(v1), await RecordedBaseAsync(Notes)); // recorded for every managed file, not only UpdateIfNotModified
        var result = await Engine().PatchAsync(Install, r2, null, None);

        Assert.Equal(v2, File.ReadAllBytes(InstallPath(Notes)));
        Assert.Equal(FileDecision.Stage, result.Decisions[Notes]);
        Assert.DoesNotContain(result.Warnings, w => w.Code == PatchWarningCodes.NoBaseHash);
        Assert.Equal(Sha(v2), await RecordedBaseAsync(Notes));
    }

    [Fact]
    public async Task EndToEnd_NoBase_KeptWithCodedWarning()
    {
        _fx.Tree.Add(Notes, "v1 notes\n"u8.ToArray());
        var r1 = await BuildAndLoadAsync("1.0.0", NotesUinm);
        Put(Notes, "player notes\n"u8.ToArray()); // present before the first install: provenance unknown

        var result = await Engine().PatchAsync(Install, r1, null, None);

        Assert.Equal("player notes\n"u8.ToArray(), File.ReadAllBytes(InstallPath(Notes)));
        var warning = Assert.Single(result.Warnings, w => w.Code == PatchWarningCodes.NoBaseHash);
        Assert.Equal(Notes, warning.Path);
        Assert.Null(await RecordedBaseAsync(Notes));
    }

    [Fact]
    public async Task Crash_AtStateSaved_NewBaseRecorded_RerunConverges()
    {
        var v1 = "v1 notes\n"u8.ToArray();
        var v2 = "v2 notes\n"u8.ToArray();
        _fx.Tree.Add("data.bin", TestTrees.Random(5_000, 1));
        _fx.Tree.Add(Notes, v1);
        var r1 = await BuildAndLoadAsync("1.0.0", NotesUinm);
        _fx.Tree.Add("data.bin", TestTrees.Random(5_000, 2));
        _fx.Tree.Add(Notes, v2);
        var r2 = await BuildAndLoadAsync("2.0.0", NotesUinm);
        await Engine().PatchAsync(Install, r1, null, None);

        await Assert.ThrowsAsync<SimulatedCrash>(() =>
            Engine(HookAt.Crash(FaultPoints.StateSaved, 1)).PatchAsync(Install, r2, null, None));

        // The state was saved before the crash: files and base are v2's, whichever way the rerun goes.
        Assert.Equal(v2, File.ReadAllBytes(InstallPath(Notes)));
        Assert.Equal(Sha(v2), await RecordedBaseAsync(Notes));

        var rerun = await Engine().PatchAsync(Install, r2, null, None);

        Assert.True(rerun.Success);
        Assert.Equal(v2, File.ReadAllBytes(InstallPath(Notes)));
        Assert.Equal(Sha(v2), await RecordedBaseAsync(Notes));
        Assert.Equal("2.0.0", (await InstallState.LoadAsync(Install, None)).State.Version);
    }

    [Theory]
    [InlineData(FaultPoints.FileVerified, 1)]
    [InlineData(FaultPoints.JournalWritten, 1)]
    [InlineData(FaultPoints.Move, 1)]
    [InlineData(FaultPoints.Move, 2)]
    public async Task Crash_BeforeStateSaved_KeepsOldBase_RecoveryRecordsNew(string point, int k)
    {
        var v1 = "v1 notes\n"u8.ToArray();
        var v2 = "v2 notes\n"u8.ToArray();
        _fx.Tree.Add("data.bin", TestTrees.Random(5_000, 1));
        _fx.Tree.Add(Notes, v1);
        var r1 = await BuildAndLoadAsync("1.0.0", NotesUinm);
        _fx.Tree.Add("data.bin", TestTrees.Random(5_000, 2));
        _fx.Tree.Add(Notes, v2);
        var r2 = await BuildAndLoadAsync("2.0.0", NotesUinm);
        await Engine().PatchAsync(Install, r1, null, None);

        await Assert.ThrowsAsync<SimulatedCrash>(() => Engine(HookAt.Crash(point, k)).PatchAsync(Install, r2, null, None));

        // Until the commit's state is saved, the recorded base is v1's, whichever bytes are on disk.
        Assert.Equal(Sha(v1), await RecordedBaseAsync(Notes));
        Assert.Equal("1.0.0", (await InstallState.LoadAsync(Install, None)).State.Version);

        await Engine().PatchAsync(Install, r2, null, None);

        Assert.Equal(v2, File.ReadAllBytes(InstallPath(Notes)));
        Assert.Equal(Sha(v2), await RecordedBaseAsync(Notes));
    }
}
