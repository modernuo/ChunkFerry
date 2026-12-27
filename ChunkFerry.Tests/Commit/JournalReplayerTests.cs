using System.Text;
using System.Text.Json;
using ChunkFerry.Common.Hashing;
using ChunkFerry.Common.Release;
using ChunkFerry.SDK.Commit;
using ChunkFerry.SDK.Engine;
using ChunkFerry.SDK.Index;
using ChunkFerry.SDK.Install;
using ChunkFerry.SDK.Planning;

namespace ChunkFerry.Tests.Commit;

public class JournalReplayerTests : IDisposable
{
    private static readonly ChunkingParameters Chunking = new("fastcdc-v1", 16384, 65536, 262144, 2);
    private static readonly string Hash = new('a', 64);

    // Moves (staged index -> target) and deletes of the standard scenario.
    private static readonly (int Index, string To)[] Moves =
        [(0, "data/a.bin"), (1, "b.bin"), (2, "new/dir/c.bin"), (3, "d.bin")];
    private static readonly string[] Deletes = ["gone.bin", "old/rm.bin", "never-existed.bin"];

    private readonly string _base = Path.Combine(Path.GetTempPath(), "cf-journal-" + Guid.NewGuid().ToString("N"));
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private string Root => Path.Combine(_base, "install");
    private string Sentinel => Path.Combine(_base, "evil");

    public JournalReplayerTests() => Directory.CreateDirectory(Root);

    public void Dispose()
    {
        try
        {
            foreach (var f in Directory.EnumerateFiles(_base, "*", SearchOption.AllDirectories))
                File.SetAttributes(f, FileAttributes.Normal);
            Directory.Delete(_base, true);
        }
        catch (IOException) { }
    }

    private sealed class SimulatedCrash : Exception;

    private sealed class CrashAt(string point, int k) : IPatchFaultHook
    {
        private int _hits;
        public void At(string p)
        {
            if (p == point && ++_hits == k) throw new SimulatedCrash();
        }
    }

    private static string Old(string path) => "old:" + path;
    private static string New(string path) => "new:" + path;
    private static string HashOf(string text) => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private string Full(string relative) => Path.Combine(Root, relative.Replace('/', Path.DirectorySeparatorChar));
    private string Part(int index) => Path.Combine(InstallLayout.StagingDir(Root), $"f{index:D6}.part");

    private void Write(string relative, string content)
    {
        var path = Full(relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private string? ReadOrNull(string relative) => File.Exists(Full(relative)) ? File.ReadAllText(Full(relative)) : null;

    private static InstallState NewState() => new()
    {
        Version = "2.0",
        ManifestSha256 = new string('2', 64),
        ManagedFiles = [.. Moves.Select(m => m.To)],
        OriginalHashes = new Dictionary<string, string> { ["Data/A.bin"] = Hash },
    };

    private static CommitJournal NewJournal() => new(
        CommitJournal.CurrentSchema, "2.0", new string('2', 64),
        [.. Moves.Select(m => new JournalMove($".chunkferry/staging/f{m.Index:D6}.part", m.To, HashOf(New(m.To))))],
        Deletes, NewState(), ManagedSet.Exact);

    /// <summary>Old install (v1 state), the staged files and an unmanaged user file; returns the journal (not written).</summary>
    private async Task<CommitJournal> ArrangeAsync()
    {
        Write("data/a.bin", Old("data/a.bin"));
        Write("b.bin", Old("b.bin"));
        Write("gone.bin", Old("gone.bin"));
        Write("old/rm.bin", Old("old/rm.bin"));
        Write("user.cfg", "user");
        await new InstallState { Version = "1.0", ManagedFiles = ["data/a.bin", "b.bin", "gone.bin", "old/rm.bin"] }
            .SaveAsync(Root, Ct);

        Directory.CreateDirectory(InstallLayout.StagingDir(Root));
        foreach (var (index, to) in Moves) File.WriteAllText(Part(index), New(to));
        File.WriteAllText(Path.Combine(InstallLayout.StagingDir(Root), "slots.log"), "x");
        return NewJournal();
    }

    private async Task<CommitJournal> ArrangeWrittenAsync()
    {
        var journal = await ArrangeAsync();
        await CommitJournalStore.WriteAsync(Root, journal, Ct);
        return journal;
    }

    /// <summary>Every target holds either its old or its new content, never anything else.</summary>
    private void AssertNoMixedFiles()
    {
        foreach (var (_, to) in Moves)
        {
            var content = ReadOrNull(to);
            Assert.True(content is null || content == New(to) || content == Old(to), $"{to}: {content}");
        }
    }

    private async Task AssertFullyNewAsync()
    {
        foreach (var (_, to) in Moves) Assert.Equal(New(to), ReadOrNull(to));
        foreach (var d in Deletes) Assert.False(File.Exists(Full(d)), d);
        Assert.Equal("user", ReadOrNull("user.cfg"));
        Assert.False(Directory.Exists(InstallLayout.StagingDir(Root)));
        Assert.False(File.Exists(InstallLayout.JournalPath(Root)));
        var (state, warning) = await InstallState.LoadAsync(Root, Ct);
        Assert.Null(warning);
        Assert.Equal("2.0", state.Version);
        Assert.Equal(NewState().ManagedFiles, state.ManagedFiles);
    }

    [Fact]
    public async Task Replay_AppliesMovesAndDeletes_ThenRemovesJournal()
    {
        await ArrangeWrittenAsync();
        var cachePath = InstallLayout.ChunkCachePath(Root);
        var cache = ChunkCache.Load(cachePath, Chunking, out _);
        var old = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc).Ticks;
        foreach (var path in new[] { "b.bin", "gone.bin", "user.cfg" })
            cache.Set(new CachedFile(path, 4, old, Hash256.Empty, [new CachedChunk(Hash256.Empty, 4)], old + TimeSpan.TicksPerHour));
        var warnings = new List<PatchWarning>();

        var result = await JournalReplayer.ReplayIfPresentAsync(Root, cache, warnings);

        Assert.NotNull(result);
        Assert.Equal(4, result.Moved);
        Assert.Equal(0, result.AlreadyApplied);
        Assert.Equal(2, result.Deleted);
        Assert.Empty(result.Inconsistent);
        Assert.Empty(warnings);
        await AssertFullyNewAsync();

        var saved = ChunkCache.Load(cachePath, Chunking, out var cacheWarning);
        Assert.Null(cacheWarning);
        Assert.False(saved.TryGet("b.bin", 4, old, "", out _));
        Assert.False(saved.TryGet("gone.bin", 4, old, "", out _));
        Assert.True(saved.TryGet("user.cfg", 4, old, "", out _));
    }

    [Fact]
    public async Task ReplayIfPresent_NoJournal_ReturnsNull_TouchesNothing()
    {
        await ArrangeAsync();
        var warnings = new List<PatchWarning>();

        Assert.Null(await JournalReplayer.ReplayIfPresentAsync(Root, null, warnings));

        Assert.Empty(warnings);
        Assert.True(File.Exists(Part(0)));
        Assert.Equal(Old("b.bin"), ReadOrNull("b.bin"));
        Assert.Equal("1.0", (await InstallState.LoadAsync(Root, Ct)).State.Version);
    }

    [Fact]
    public async Task Replay_Twice_IsIdempotent()
    {
        var journal = await ArrangeWrittenAsync();

        await Assert.ThrowsAsync<SimulatedCrash>(() =>
            JournalReplayer.ReplayAsync(Root, journal, null, new CrashAt(FaultPoints.Move, 2)));
        Assert.True(File.Exists(InstallLayout.JournalPath(Root)));
        AssertNoMixedFiles();

        var result = await JournalReplayer.ReplayIfPresentAsync(Root, null, new List<PatchWarning>());

        Assert.NotNull(result);
        Assert.Equal(2, result.AlreadyApplied);
        Assert.Equal(2, result.Moved);
        Assert.Empty(result.Inconsistent);
        await AssertFullyNewAsync();
    }

    public static TheoryData<string, int> CrashPoints()
    {
        var data = new TheoryData<string, int> { { FaultPoints.JournalWritten, 0 } }; // crash before any replay
        for (var k = 1; k <= Moves.Length; k++) data.Add(FaultPoints.Move, k);
        for (var k = 1; k <= Deletes.Length; k++) data.Add(FaultPoints.Delete, k);
        data.Add(FaultPoints.StateSaved, 1);
        data.Add(FaultPoints.Cleanup, 1);
        return data;
    }

    [Theory]
    [MemberData(nameof(CrashPoints))]
    public async Task Replay_CrashAtEveryPoint_ThenReplay_Converges(string point, int k)
    {
        var journal = await ArrangeWrittenAsync();
        if (k > 0)
        {
            await Assert.ThrowsAsync<SimulatedCrash>(() =>
                JournalReplayer.ReplayAsync(Root, journal, null, new CrashAt(point, k)));
            Assert.True(File.Exists(InstallLayout.JournalPath(Root)));
        }
        AssertNoMixedFiles();

        var warnings = new List<PatchWarning>();
        var result = await JournalReplayer.ReplayIfPresentAsync(Root, null, warnings);

        Assert.NotNull(result);
        Assert.Equal(Moves.Length, result.Moved + result.AlreadyApplied);
        Assert.Empty(result.Inconsistent);
        Assert.Empty(warnings);
        await AssertFullyNewAsync();
        Assert.Null(await JournalReplayer.ReplayIfPresentAsync(Root, null, warnings));
    }

    [Fact]
    public async Task Replay_FromAndToMissing_ReportsInconsistent_ClearsStateVersion()
    {
        await ArrangeWrittenAsync();
        File.Delete(Part(3)); // d.bin is new, so neither side exists
        var warnings = new List<PatchWarning>();

        var result = await JournalReplayer.ReplayIfPresentAsync(Root, null, warnings);

        Assert.NotNull(result);
        Assert.Equal(["d.bin"], result.Inconsistent);
        Assert.Equal(3, result.Moved);
        Assert.Equal("d.bin", Assert.Single(warnings).Path);
        var (state, _) = await InstallState.LoadAsync(Root, Ct);
        Assert.Null(state.Version);
        Assert.Equal(NewState().ManagedFiles, state.ManagedFiles);
        Assert.Equal(New("b.bin"), ReadOrNull("b.bin"));
        Assert.False(File.Exists(InstallLayout.JournalPath(Root)));
        Assert.False(Directory.Exists(InstallLayout.StagingDir(Root)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Recovery_DamagedOrMissingStagedFile_KeepsTheOldFile_AndIsNotComplete(bool missing)
    {
        await ArrangeWrittenAsync();
        if (missing) File.Delete(Part(1)); else File.WriteAllText(Part(1), "damaged");
        var warnings = new List<PatchWarning>();

        var result = await JournalReplayer.ReplayIfPresentAsync(Root, null, warnings);

        Assert.Equal(["b.bin"], result!.Inconsistent);
        Assert.Equal(Old("b.bin"), ReadOrNull("b.bin"));
        Assert.Equal(New("data/a.bin"), ReadOrNull("data/a.bin"));
        Assert.Equal("b.bin", Assert.Single(warnings).Path);
        Assert.Null((await InstallState.LoadAsync(Root, Ct)).State.Version);
    }

    /// <summary>The standard journal, with b.bin (existing) and d.bin (new) as files the player may edit.</summary>
    private static CommitJournal Protect(CommitJournal journal) => journal with
    {
        Moves = [.. journal.Moves.Select(m => m.To switch
        {
            "b.bin" => m with { Replaces = HashOf(Old("b.bin")) },
            "d.bin" => m with { Replaces = JournalMove.Absent },
            _ => m,
        })],
        State = journal.State with
        {
            OriginalHashes = journal.Moves.ToDictionary(m => m.To, m => m.Sha256, StringComparer.OrdinalIgnoreCase),
        },
    };

    [Theory]
    [MemberData(nameof(CrashPoints))]
    public async Task Recovery_KeepsPlayerFilesChangedAfterTheCrash(string point, int k)
    {
        var journal = Protect(await ArrangeAsync());
        await CommitJournalStore.WriteAsync(Root, journal, Ct);
        if (k > 0)
            await Assert.ThrowsAsync<SimulatedCrash>(() => JournalReplayer.ReplayAsync(Root, journal, null, new CrashAt(point, k)));
        Write("b.bin", "player b");
        Write("d.bin", "player d");
        var warnings = new List<PatchWarning>();

        // The recovery itself is interrupted once more.
        await Assert.ThrowsAsync<SimulatedCrash>(() =>
            JournalReplayer.ReplayIfPresentAsync(Root, null, new List<PatchWarning>(), new CrashAt(FaultPoints.StateSaved, 1)));
        var result = await JournalReplayer.ReplayIfPresentAsync(Root, null, warnings);

        Assert.Empty(result!.Inconsistent);
        Assert.Equal("player b", ReadOrNull("b.bin"));
        Assert.Equal("player d", ReadOrNull("d.bin"));
        Assert.Equal(New("data/a.bin"), ReadOrNull("data/a.bin"));
        Assert.Equal(["b.bin", "d.bin"], warnings.Select(w => w.Path));
        Assert.All(warnings, w => Assert.Equal(PatchWarningCodes.ChangedDuringUpdate, w.Code));
        var (state, _) = await InstallState.LoadAsync(Root, Ct);
        Assert.Equal("2.0", state.Version);
        Assert.False(File.Exists(InstallLayout.JournalPath(Root)));
    }

    [Theory]
    [MemberData(nameof(CrashPoints))]
    public async Task Recovery_ReplacesProtectedFilesThePlayerDidNotTouch(string point, int k)
    {
        var journal = Protect(await ArrangeAsync());
        await CommitJournalStore.WriteAsync(Root, journal, Ct);
        if (k > 0)
            await Assert.ThrowsAsync<SimulatedCrash>(() => JournalReplayer.ReplayAsync(Root, journal, null, new CrashAt(point, k)));
        var warnings = new List<PatchWarning>();

        await JournalReplayer.ReplayIfPresentAsync(Root, null, warnings);

        Assert.Empty(warnings);
        await AssertFullyNewAsync();
    }

    [Fact]
    public async Task Recovery_KeptFile_KeepsItsPreviousBaseHash()
    {
        var journal = Protect(await ArrangeAsync());
        var (v1, _) = await InstallState.LoadAsync(Root, Ct);
        await (v1 with { OriginalHashes = new Dictionary<string, string> { ["b.bin"] = Hash } }).SaveAsync(Root, Ct);
        await CommitJournalStore.WriteAsync(Root, journal, Ct);
        Write("b.bin", "player b");
        Write("d.bin", "player d");

        await JournalReplayer.ReplayIfPresentAsync(Root, null, new List<PatchWarning>());

        var (state, _) = await InstallState.LoadAsync(Root, Ct);
        Assert.Equal(Hash, state.OriginalHashes["b.bin"]);
        Assert.False(state.OriginalHashes.ContainsKey("d.bin"));
    }

    [Fact]
    public async Task Recovery_AfterTheStateWasSaved_KeepsAFileCreatedAtADeletedPath()
    {
        var journal = await ArrangeAsync();
        journal = journal with { State = journal.State with { UpdatedUtc = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc) } };
        await CommitJournalStore.WriteAsync(Root, journal, Ct);
        await Assert.ThrowsAsync<SimulatedCrash>(() =>
            JournalReplayer.ReplayAsync(Root, journal, null, new CrashAt(FaultPoints.StateSaved, 1)));
        Write("gone.bin", "player");

        await JournalReplayer.ReplayIfPresentAsync(Root, null, new List<PatchWarning>());

        Assert.Equal("player", ReadOrNull("gone.bin"));
    }

    [Fact]
    public async Task Journal_WritesReplacesOnlyWhenSet()
    {
        await CommitJournalStore.WriteAsync(Root, Protect(await ArrangeAsync()), Ct);

        using var json = JsonDocument.Parse(await File.ReadAllBytesAsync(InstallLayout.JournalPath(Root), Ct));
        var moves = json.RootElement.GetProperty("Moves").EnumerateArray().ToList();
        Assert.Equal(1, json.RootElement.GetProperty("Schema").GetInt32()); // older clients must still replay it
        Assert.False(moves[0].TryGetProperty("Replaces", out _));
        Assert.Equal("absent", moves[3].GetProperty("Replaces").GetString());
    }

    [Fact]
    public async Task Replay_InconsistentMove_RecordsNoBaseHashForIt()
    {
        var journal = await ArrangeAsync();
        var hashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["data/a.bin"] = Hash, ["d.bin"] = Hash };
        await CommitJournalStore.WriteAsync(Root, journal with { State = journal.State with { OriginalHashes = hashes } }, Ct);
        File.Delete(Part(3)); // d.bin is never committed

        await JournalReplayer.ReplayIfPresentAsync(Root, null, new List<PatchWarning>());

        var (state, _) = await InstallState.LoadAsync(Root, Ct);
        Assert.Equal(Hash, state.OriginalHashes["data/a.bin"]);
        Assert.False(state.OriginalHashes.ContainsKey("d.bin"));
    }

    public static TheoryData<string> HostileJournals() =>
    [
        "to:../evil",
        "to:.chunkferry/state.json",
        "to:" + Path.GetFullPath(Path.GetTempPath()).Replace('\\', '/') + "evil",
        "from:data/x",
        "from:../evil",
        "from:.chunkferry/staging/../../../evil",
        "from:.chunkferry/staging/f000000.part\n",
        "from:.chunkferry/staging/f١٢٣٤٥٦.part", // Arabic-Indic digits match \d
        "from:.chunkferry/staging/staging.json",
        "delete:../evil",
        "delete:.chunkferry/journal.json",
        "dup-target",
        "move-and-delete",
        "state:../evil",
        "sha:xyz",
        "replaces:xyz",
        "old-name:../evil",
    ];

    private static CommitJournal Hostile(CommitJournal journal, string kind)
    {
        var (what, value) = kind.IndexOf(':') is var i and >= 0 ? (kind[..i], kind[(i + 1)..]) : (kind, "");
        var first = journal.Moves[0];
        return what switch
        {
            "to" => journal with { Moves = [first with { To = value }, .. journal.Moves.Skip(1)] },
            "from" => journal with { Moves = [first with { From = value }, .. journal.Moves.Skip(1)] },
            "delete" => journal with { Deletes = [.. journal.Deletes, value] },
            "dup-target" => journal with { Moves = [.. journal.Moves, journal.Moves[1] with { From = ".chunkferry/staging/f000009.part", To = "B.BIN" }] },
            "move-and-delete" => journal with { Deletes = [.. journal.Deletes, "DATA/A.BIN"] },
            "state" => journal with { State = journal.State with { ManagedFiles = [value] } },
            "sha" => journal with { Moves = [first with { Sha256 = value }, .. journal.Moves.Skip(1)] },
            "old-name" => journal with { OldNames = [value] },
            "replaces" => journal with { Moves = [first with { Replaces = value }, .. journal.Moves.Skip(1)] },
            _ => throw new ArgumentException(kind),
        };
    }

    [Theory]
    [MemberData(nameof(HostileJournals))]
    public async Task Replay_HostilePath_TreatedAsCorrupt_TouchesNothing(string kind)
    {
        File.WriteAllText(Sentinel, "sentinel");
        var journal = Hostile(await ArrangeAsync(), kind);
        await Assert.ThrowsAsync<ArgumentException>(() => CommitJournalStore.WriteAsync(Root, journal, Ct));
        await Assert.ThrowsAsync<InvalidDataException>(() => JournalReplayer.ReplayAsync(Root, journal, null, null));
        Assert.True(File.Exists(Part(0)));

        await File.WriteAllBytesAsync(InstallLayout.JournalPath(Root),
            JsonSerializer.SerializeToUtf8Bytes(journal, CommitJournalJsonContext.Default.CommitJournal), Ct);
        var warnings = new List<PatchWarning>();

        Assert.Null(await JournalReplayer.ReplayIfPresentAsync(Root, null, warnings));

        Assert.Equal(".chunkferry/journal.json", Assert.Single(warnings).Path);
        Assert.Equal("sentinel", File.ReadAllText(Sentinel));
        Assert.Equal(Old("data/a.bin"), ReadOrNull("data/a.bin"));
        Assert.Equal(Old("b.bin"), ReadOrNull("b.bin"));
        Assert.Equal(Old("gone.bin"), ReadOrNull("gone.bin"));
        Assert.Null(ReadOrNull("d.bin"));
        Assert.False(File.Exists(InstallLayout.JournalPath(Root)));
        Assert.False(Directory.Exists(InstallLayout.StagingDir(Root)));
        var (state, _) = await InstallState.LoadAsync(Root, Ct);
        Assert.Null(state.Version);
        Assert.Contains("gone.bin", state.ManagedFiles); // the old state, only its version cleared
    }

    [Fact]
    public async Task TryRead_TruncatedJson_ReturnsNullWithWarning()
    {
        await ArrangeWrittenAsync();
        var path = InstallLayout.JournalPath(Root);
        var bytes = await File.ReadAllBytesAsync(path, Ct);
        await File.WriteAllBytesAsync(path, bytes[..(bytes.Length / 2)], Ct);

        Assert.Null(CommitJournalStore.TryRead(Root, out var warning));
        Assert.NotNull(warning);
    }

    [Theory]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("{\"Schema\":2,\"Version\":\"v\",\"ManifestSha256\":\"m\",\"Moves\":[],\"Deletes\":[],\"State\":{}}")]
    [InlineData("{\"Schema\":1,\"Version\":\"v\",\"ManifestSha256\":\"m\",\"Moves\":[null],\"Deletes\":[],\"State\":{}}")]
    [InlineData("{\"Schema\":1,\"Version\":\"v\",\"ManifestSha256\":\"m\",\"Moves\":[],\"Deletes\":[null],\"State\":{}}")]
    [InlineData("{\"Schema\":1,\"Version\":\"v\",\"ManifestSha256\":\"m\",\"Moves\":[],\"Deletes\":[],\"State\":null}")]
    [InlineData("{\"Schema\":1,\"Version\":\"v\",\"ManifestSha256\":\"m\",\"Moves\":[],\"Deletes\":[]}")]
    [InlineData("{\"Schema\":1,\"Version\":null,\"ManifestSha256\":\"m\",\"Moves\":[],\"Deletes\":[],\"State\":{}}")]
    [InlineData("{\"Schema\":1,\"Version\":\"v\",\"ManifestSha256\":\"m\",\"Moves\":[{\"From\":\".chunkferry/staging/f000000.part\",\"To\":\"a\"}],\"Deletes\":[],\"State\":{}}")]
    [InlineData("{\"Schema\":1,\"Version\":\"v\",\"ManifestSha256\":\"m\",\"Moves\":[],\"Deletes\":[],\"State\":{\"Format\":7}}")]
    [InlineData("{\"Schema\":1,\"Version\":\"v\",\"ManifestSha256\":\"m\",\"Moves\":[],\"Deletes\":[],\"State\":{\"OriginalHashes\":{\"A\":\"h\",\"a\":\"h\"}}}")]
    public async Task TryRead_InvalidContent_ReturnsNullWithWarning(string content)
    {
        Directory.CreateDirectory(InstallLayout.StateDir(Root));
        await File.WriteAllTextAsync(InstallLayout.JournalPath(Root), content, Ct);

        Assert.Null(CommitJournalStore.TryRead(Root, out var warning));
        Assert.NotNull(warning);
    }

    [Fact]
    public void TryRead_Oversized_ReturnsNullWithWarning_WithoutReading()
    {
        Directory.CreateDirectory(InstallLayout.StateDir(Root));
        using (var fs = File.Create(InstallLayout.JournalPath(Root)))
            fs.SetLength(CommitJournalStore.MaxJournalBytes + 1);

        Assert.Null(CommitJournalStore.TryRead(Root, out var warning));
        Assert.Contains("oversized", warning);
    }

    [Fact]
    public async Task TryRead_RoundTrips_WithCaseInsensitiveHashes()
    {
        var journal = await ArrangeWrittenAsync();

        var read = CommitJournalStore.TryRead(Root, out var warning);

        Assert.Null(warning);
        Assert.NotNull(read);
        Assert.Equal(journal.Moves, read.Moves);
        Assert.Equal(journal.Deletes, read.Deletes);
        Assert.Equal(journal.Version, read.Version);
        Assert.Equal(journal.ManifestSha256, read.ManifestSha256);
        Assert.Equal(journal.State.ManagedFiles, read.State.ManagedFiles);
        Assert.Equal(Hash, read.State.OriginalHashes["data/a.bin"]);
        Assert.Equal(Hash, read.State.OriginalHashes["DATA/A.BIN"]);
    }

    [Fact]
    public async Task Write_IsAtomic()
    {
        var journal = await ArrangeAsync();
        var tmp = InstallLayout.JournalPath(Root) + ".tmp";
        await File.WriteAllTextAsync(tmp, "{ torn", Ct);

        // A torn tmp from a crash mid-write is not a journal: nothing to replay.
        Assert.Null(CommitJournalStore.TryRead(Root, out var warning));
        Assert.Null(warning);
        Assert.Null(await JournalReplayer.ReplayIfPresentAsync(Root, null, new List<PatchWarning>()));
        Assert.True(File.Exists(Part(0)));
        Assert.False(File.Exists(tmp)); // the replay check removes the leftover

        await CommitJournalStore.WriteAsync(Root, journal, Ct);
        Assert.False(File.Exists(tmp));
        await File.WriteAllTextAsync(tmp, "{ torn", Ct); // a later torn write leaves the committed journal intact

        Assert.NotNull(CommitJournalStore.TryRead(Root, out warning));
        Assert.Null(warning);
    }

    [Fact]
    public async Task Replay_ReadOnlyTargets_AreReplacedAndDeleted()
    {
        await ArrangeWrittenAsync();
        File.SetAttributes(Full("b.bin"), FileAttributes.ReadOnly);
        File.SetAttributes(Full("gone.bin"), FileAttributes.ReadOnly);

        await JournalReplayer.ReplayIfPresentAsync(Root, null, new List<PatchWarning>());

        await AssertFullyNewAsync();
    }

    [Fact]
    public async Task Replay_DeleteTargetIsDirectory_LeftAlone()
    {
        await ArrangeWrittenAsync();
        Directory.CreateDirectory(Full("never-existed.bin"));
        File.WriteAllText(Path.Combine(Full("never-existed.bin"), "inner.txt"), "keep");

        var result = await JournalReplayer.ReplayIfPresentAsync(Root, null, new List<PatchWarning>());

        Assert.Equal(2, result!.Deleted);
        Assert.Equal("keep", File.ReadAllText(Path.Combine(Full("never-existed.bin"), "inner.txt")));
        await AssertFullyNewAsync();
    }

    [Fact]
    public async Task Replay_DirectoryAtTarget_ThrowsConflict_KeepsJournal_ThenConverges()
    {
        await ArrangeWrittenAsync();
        File.WriteAllText(Sentinel, "sentinel");
        // Different case where the file system is case-insensitive (Windows): the check must still see the blocker.
        var blocker = OperatingSystem.IsWindows() ? "new/dir/C.BIN" : "new/dir/c.bin";
        Directory.CreateDirectory(Full(blocker));
        File.WriteAllText(Path.Combine(Full(blocker), "inner.txt"), "user");

        var ex = await Assert.ThrowsAsync<InstallPathConflictException>(() =>
            JournalReplayer.ReplayIfPresentAsync(Root, null, new List<PatchWarning>()));

        Assert.Equal("new/dir/c.bin", ex.Path);
        Assert.Equal("new/dir/c.bin", ex.Existing);
        Assert.True(File.Exists(InstallLayout.JournalPath(Root)));
        Assert.True(File.Exists(Part(2)));
        Assert.Equal("1.0", (await InstallState.LoadAsync(Root, Ct)).State.Version);
        Assert.Equal("user", File.ReadAllText(Path.Combine(Full(blocker), "inner.txt")));
        Assert.Equal("sentinel", File.ReadAllText(Sentinel));
        AssertNoMixedFiles();

        Directory.Delete(Full(blocker), recursive: true);
        var result = await JournalReplayer.ReplayIfPresentAsync(Root, null, new List<PatchWarning>());

        Assert.Equal(Moves.Length, result!.Moved + result.AlreadyApplied);
        await AssertFullyNewAsync();
    }

    [Fact]
    public async Task Replay_FileAtParentComponent_ThrowsConflict_KeepsJournal_ThenConverges()
    {
        await ArrangeWrittenAsync();
        File.WriteAllText(Sentinel, "sentinel");
        var blocker = OperatingSystem.IsWindows() ? "NEW" : "new";
        Write(blocker, "unmanaged file where a directory is needed");

        var ex = await Assert.ThrowsAsync<InstallPathConflictException>(() =>
            JournalReplayer.ReplayIfPresentAsync(Root, null, new List<PatchWarning>()));

        Assert.Equal("new/dir/c.bin", ex.Path);
        Assert.Equal("new", ex.Existing, ignoreCase: true);
        Assert.True(File.Exists(InstallLayout.JournalPath(Root)));
        Assert.True(File.Exists(Part(2)));
        Assert.Equal("1.0", (await InstallState.LoadAsync(Root, Ct)).State.Version);
        Assert.Equal("unmanaged file where a directory is needed", File.ReadAllText(Full(blocker)));
        Assert.Equal("sentinel", File.ReadAllText(Sentinel));
        AssertNoMixedFiles();

        File.Delete(Full(blocker));
        var result = await JournalReplayer.ReplayIfPresentAsync(Root, null, new List<PatchWarning>());

        Assert.Equal(Moves.Length, result!.Moved + result.AlreadyApplied);
        await AssertFullyNewAsync();
    }

    [Theory]
    [InlineData(FaultPoints.StateSaved)]
    [InlineData(FaultPoints.Cleanup)]
    public async Task DiscardCorrupt_CrashBeforeJournalDeleted_RerunConverges(string point)
    {
        await ArrangeAsync();
        Directory.CreateDirectory(InstallLayout.StateDir(Root));
        await File.WriteAllTextAsync(InstallLayout.JournalPath(Root), "{ corrupt", Ct);

        await Assert.ThrowsAsync<SimulatedCrash>(() =>
            JournalReplayer.ReplayIfPresentAsync(Root, null, new List<PatchWarning>(), new CrashAt(point, 1)));
        Assert.True(File.Exists(InstallLayout.JournalPath(Root)));
        Assert.Null((await InstallState.LoadAsync(Root, Ct)).State.Version); // state was cleared before the crash

        var warnings = new List<PatchWarning>();
        Assert.Null(await JournalReplayer.ReplayIfPresentAsync(Root, null, warnings));

        Assert.Single(warnings);
        Assert.False(File.Exists(InstallLayout.JournalPath(Root)));
        Assert.False(Directory.Exists(InstallLayout.StagingDir(Root)));
        var (state, _) = await InstallState.LoadAsync(Root, Ct);
        Assert.Null(state.Version);
        Assert.Contains("gone.bin", state.ManagedFiles);
        Assert.Equal(Old("b.bin"), ReadOrNull("b.bin"));
    }
}
