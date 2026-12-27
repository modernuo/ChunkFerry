using ChunkFerry.Common.Chunking;
using ChunkFerry.Common.Manifest;
using ChunkFerry.Common.Release;
using ChunkFerry.Formats.Uop;
using ChunkFerry.SDK.Release;
using ChunkFerry.Tests.Infrastructure;

namespace ChunkFerry.Tests.Release;

public sealed class ReleaseBuilderManagedTests : IDisposable
{
    private static readonly string EmptySha256 = "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855";

    private readonly TestTrees _tree = new();

    public void Dispose() => _tree.Dispose();

    private static ReleaseBuildOptions Opts(ManagedSet? managed = null, ReleaseManifest? previous = null,
        IReadOnlyList<string>? exclude = null, IReadOnlyList<(string, UpdateStrategy)>? overrides = null,
        IReadOnlyList<string>? excludePaths = null) => new()
    {
        Chunking = new ChunkingOptions { MinSize = 256, AverageSize = 512, MaxSize = 1024 },
        CompressionLevel = 3,
        BuildDate = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc),
        MaxConcurrency = 4,
        ExcludePatterns = exclude ?? ["*.log"],
        ExcludePaths = excludePaths ?? [],
        StrategyOverrides = overrides ?? [],
        Managed = managed ?? ManagedSet.Exact,
        PreviousManifest = previous,
    };

    private Task<ReleaseBuildResult> Build(ReleaseBuildOptions o, string version = "1.0.0", string out_ = "out") =>
        new ReleaseBuilder(new FastCDCChunker())
            .BuildAsync(_tree.Source, _tree.Output(out_), version, o, null, CancellationToken.None);

    private ChunkTable ReadTable(ReleaseBuildResult r, string out_ = "out") =>
        ReleaseMetadata.DecodeChunkTable(File.ReadAllBytes(Path.Combine(_tree.Output(out_), "chunks.bin.zst")),
            r.Manifest.ChunkTable, r.Manifest.Files.Count);

    private void Remove(string relativePath) => File.Delete(Path.Combine(_tree.Source, relativePath));

    private static ReleaseFile Entry(ReleaseBuildResult r, string path) => Assert.Single(r.Manifest.Files, f => f.Path == path);

    [Fact]
    public async Task Build_VanillaPreset_ExcludesPlayerFiles()
    {
        _tree.Add("art.uop", TestTrees.Random(3000, 1));
        _tree.Add("uo.cfg", TestTrees.Random(100, 2));
        _tree.Add("Desktop/A/macros.txt", TestTrees.Random(100, 3));
        _tree.Add("Data/Profiles/p.json", TestTrees.Random(100, 4));
        _tree.Add("settings.json", TestTrees.Random(100, 5));
        _tree.Add("Desktop/x.pstmp", TestTrees.Random(10, 6)); // not a valid manifest path, but unmanaged: ignored

        var r = await Build(Opts(UopPresets.VanillaUo));

        Assert.Equal(["art.uop"], r.Manifest.Files.Select(f => f.Path));
        Assert.Equal(ManagedMode.Rules, r.Manifest.Managed.Mode);
        Assert.Equal(UopPresets.VanillaUo.Rules, r.Manifest.Managed.Rules);
        ReleaseValidator.Validate(r.Manifest, ReadTable(r));
    }

    [Fact]
    public void VanillaUoPreset_IsAValidRuleSet()
    {
        // ManagedScope.Create validates the rules.
        var scope = ManagedScope.Create(UopPresets.VanillaUo, []);
        Assert.True(scope.Contains("Data/art.uop"));
        Assert.False(scope.Contains("Logs/x.txt"));
        Assert.False(scope.Contains("Screenshots/s.png"));
        Assert.False(scope.Contains("client.log"));
    }

    [Fact]
    public async Task Build_NoRuleOrOverride_IsDelta_WhateverTheSizeOrExtension()
    {
        _tree.Add("tiny.txt", TestTrees.Random(10, 1));
        _tree.Add("music.ogg", TestTrees.Random(3000, 2));
        _tree.Add("big.bin", TestTrees.Random(3000, 3));

        var r = await Build(Opts());

        Assert.Equal(3, r.Manifest.Files.Count);
        Assert.All(r.Manifest.Files, f => Assert.Equal((UpdateStrategy.Delta, false), (f.Strategy, f.IsStrategyOverride)));
    }

    [Fact]
    public async Task Build_RuleStrategy_Applied_OverrideWins()
    {
        _tree.Add("a.bin", TestTrees.Random(3000, 1));
        _tree.Add("login.cfg", TestTrees.Random(100, 2));
        _tree.Add("other.cfg", TestTrees.Random(100, 3));
        var managed = new ManagedSet
        {
            Mode = ManagedMode.Rules,
            Rules =
            [
                new(ManagedRuleKind.Include, "**"),
                new(ManagedRuleKind.Include, "/login.cfg", UpdateStrategy.CreateOnly),
                new(ManagedRuleKind.Include, "other.cfg", UpdateStrategy.CreateOnly),
            ],
        };

        var r = await Build(Opts(managed));
        Assert.Equal(UpdateStrategy.CreateOnly, Entry(r, "login.cfg").Strategy);
        Assert.False(Entry(r, "login.cfg").IsStrategyOverride);
        Assert.Equal(UpdateStrategy.CreateOnly, Entry(r, "other.cfg").Strategy);
        Assert.Equal(UpdateStrategy.Delta, Entry(r, "a.bin").Strategy);

        var r2 = await Build(Opts(managed, overrides: [("login.cfg", UpdateStrategy.HashCheck)]), out_: "out2");
        Assert.Equal(UpdateStrategy.HashCheck, Entry(r2, "login.cfg").Strategy);
        Assert.True(Entry(r2, "login.cfg").IsStrategyOverride);
        Assert.Equal(UpdateStrategy.CreateOnly, Entry(r2, "other.cfg").Strategy);
    }

    [Fact]
    public async Task Build_ExactMode_ListsEverythingButExcludes()
    {
        _tree.Add("a.bin", TestTrees.Random(3000, 1));
        _tree.Add("uo.cfg", TestTrees.Random(100, 2));
        _tree.Add("Desktop/A/macros.txt", TestTrees.Random(100, 3));
        _tree.Add("debug.log", TestTrees.Random(100, 4));
        _tree.Add("sub/.git/HEAD", TestTrees.Random(10, 5));
        _tree.Add(".chunkferry/state.json", TestTrees.Random(10, 6));

        var r = await Build(Opts(exclude: new ReleaseBuildOptions().ExcludePatterns));

        Assert.Equal(["Desktop/A/macros.txt", "a.bin", "uo.cfg"], r.Manifest.Files.Select(f => f.Path));
        Assert.Equal(ManagedMode.Exact, r.Manifest.Managed.Mode);
        Assert.Empty(r.Manifest.Managed.Rules);
        Assert.Equal(0, r.DeleteEntries);
    }

    [Fact]
    public async Task Build_ExcludePaths_SkipsThoseFilesAndFoldersOnly()
    {
        _tree.Add("a.bin", TestTrees.Random(3000, 1));
        _tree.Add("release.key", TestTrees.Random(100, 2));
        _tree.Add("ws/channels/prod/channel.json", TestTrees.Random(100, 3));
        _tree.Add("ws/channels2/kept.bin", TestTrees.Random(100, 4)); // shares the excluded folder's name prefix
        var exclude = new[] { Path.Combine(_tree.Source, "release.key"), Path.Combine(_tree.Source, "ws", "channels") + Path.DirectorySeparatorChar };
        if (OperatingSystem.IsWindows()) exclude[0] = exclude[0].ToUpperInvariant();

        var r = await Build(Opts(excludePaths: [.. exclude, Path.Combine(Path.GetTempPath(), "elsewhere")]));

        Assert.Equal(["a.bin", "ws/channels2/kept.bin"], r.Manifest.Files.Select(f => f.Path));
    }

    [Fact]
    public async Task Build_Tombstones_ForDroppedFiles()
    {
        _tree.Add("a.bin", TestTrees.Random(3000, 1));
        _tree.Add("b.bin", TestTrees.Random(3000, 2));
        var v1 = await Build(Opts(), "1.0.0", "v1");
        Remove("b.bin");

        var r = await Build(Opts(previous: v1.Manifest), "2.0.0", "v2");

        Assert.Equal(["a.bin", "b.bin"], r.Manifest.Files.Select(f => f.Path));
        var b = Entry(r, "b.bin");
        Assert.Equal(UpdateStrategy.Delete, b.Strategy);
        Assert.Equal(0, b.Size);
        Assert.Equal(EmptySha256, b.Sha256);
        Assert.Null(b.Format);
        Assert.False(b.IsStrategyOverride);
        Assert.Equal(0, ReadTable(r, "v2").GetFileChunks(1).Length);
        Assert.Equal(1, r.DeleteEntries);
        ReleaseValidator.Validate(r.Manifest, ReadTable(r, "v2"));
    }

    [Fact]
    public async Task Build_WithTombstones_RebuiltTwice_ManifestBytesIdentical()
    {
        _tree.Add("a.bin", TestTrees.Random(3000, 1));
        _tree.Add("b.bin", TestTrees.Random(3000, 2));
        _tree.Add("c.bin", TestTrees.Random(3000, 3));
        var v1 = await Build(Opts(), "1.0.0", "v1");
        Remove("b.bin");
        var v2 = await Build(Opts(previous: v1.Manifest), "2.0.0", "v2");
        Remove("c.bin");

        var first = await Build(Opts(previous: v2.Manifest), "3.0.0", "v3a");
        var second = await Build(Opts(previous: v2.Manifest), "3.0.0", "v3b");

        Assert.Equal(2, first.DeleteEntries); // b.bin carried forward, c.bin new
        Assert.Equal(
            File.ReadAllBytes(Path.Combine(_tree.Output("v3a"), ReleaseLayout.ManifestFileName)),
            File.ReadAllBytes(Path.Combine(_tree.Output("v3b"), ReleaseLayout.ManifestFileName)));
        Assert.Equal(first.DeleteEntries, second.DeleteEntries);
    }

    [Fact]
    public async Task Build_Tombstones_CarriedForward_UntilReAdded()
    {
        var bContent = TestTrees.Random(3000, 2);
        _tree.Add("a.bin", TestTrees.Random(3000, 1));
        _tree.Add("b.bin", bContent);
        var v1 = await Build(Opts(), "1.0.0", "v1");
        Remove("b.bin");
        var v2 = await Build(Opts(previous: v1.Manifest), "2.0.0", "v2");
        Assert.Equal(UpdateStrategy.Delete, Entry(v2, "b.bin").Strategy);

        var v3 = await Build(Opts(previous: v2.Manifest), "3.0.0", "v3");
        Assert.Equal(UpdateStrategy.Delete, Entry(v3, "b.bin").Strategy);
        Assert.Equal(1, v3.DeleteEntries);

        _tree.Add("b.bin", bContent);
        var v4 = await Build(Opts(previous: v3.Manifest), "4.0.0", "v4");
        Assert.Equal(UpdateStrategy.Delta, Entry(v4, "b.bin").Strategy);
        Assert.Equal(3000, Entry(v4, "b.bin").Size);
        Assert.Equal(0, v4.DeleteEntries);
    }

    [Fact]
    public async Task Build_Tombstone_ReAddedWithDifferentCase_NotDuplicated()
    {
        _tree.Add("a.bin", TestTrees.Random(3000, 1));
        _tree.Add("b.bin", TestTrees.Random(3000, 2));
        var v1 = await Build(Opts(), "1.0.0", "v1");
        Remove("b.bin");
        _tree.Add("B.BIN", TestTrees.Random(3000, 2));

        var v2 = await Build(Opts(previous: v1.Manifest), "2.0.0", "v2");

        Assert.Equal(["B.BIN", "a.bin"], v2.Manifest.Files.Select(f => f.Path));
        Assert.Equal(0, v2.DeleteEntries);
    }

    [Fact]
    public async Task Build_Tombstone_OutOfNewScope_Dropped()
    {
        _tree.Add("a.bin", TestTrees.Random(3000, 1));
        _tree.Add("uo.cfg", TestTrees.Random(100, 2));
        _tree.Add("gone.bin", TestTrees.Random(100, 3));
        var v1 = await Build(Opts(), "1.0.0", "v1");
        Assert.Contains(v1.Manifest.Files, f => f.Path == "uo.cfg");
        Remove("gone.bin");

        var v2 = await Build(Opts(UopPresets.VanillaUo, v1.Manifest), "2.0.0", "v2");

        // uo.cfg now belongs to the player: neither listed nor tombstoned. gone.bin is still in scope: tombstoned.
        Assert.Equal(["a.bin", "gone.bin"], v2.Manifest.Files.Select(f => f.Path));
        Assert.Equal(UpdateStrategy.Delete, Entry(v2, "gone.bin").Strategy);
        Assert.Equal(1, v2.DeleteEntries);
        ReleaseValidator.Validate(v2.Manifest, ReadTable(v2, "v2"));
    }

    [Theory]
    [InlineData("a\\b")]
    [InlineData("[ab].bin")]
    [InlineData("a//b")]
    [InlineData("")]
    public async Task Build_InvalidExcludePattern_ThrowsBeforeIo(string pattern)
    {
        _tree.Add("a.bin", TestTrees.Random(3000, 1));
        await Assert.ThrowsAsync<ArgumentException>(() => Build(Opts(exclude: ["*.log", pattern])));
        Assert.False(Directory.Exists(_tree.Output()));
    }

    [Fact]
    public async Task Build_InvalidOverridePatternOrManagedSet_ThrowsBeforeIo()
    {
        _tree.Add("a.bin", TestTrees.Random(3000, 1));
        await Assert.ThrowsAsync<ArgumentException>(() => Build(Opts(overrides: [("..", UpdateStrategy.HashCheck)])));
        var noInclude = new ManagedSet { Mode = ManagedMode.Rules, Rules = [new(ManagedRuleKind.Exclude, "*.cfg")] };
        await Assert.ThrowsAsync<ArgumentException>(() => Build(Opts(noInclude)));
        Assert.False(Directory.Exists(_tree.Output()));
    }
    [Theory]
    [InlineData("a", "a/x")] // a file becomes a directory
    [InlineData("a/x", "a")] // a directory becomes a file
    public async Task Build_FileDirectorySwap_NeedsTwoReleases(string before, string after)
    {
        _tree.Add("keep.bin", TestTrees.Random(3000, 1));
        _tree.Add(before, TestTrees.Random(3000, 2));
        var v1 = await Build(Opts(), "1.0.0", "v1");
        Remove(before);
        if (before.Contains('/')) Directory.Delete(Path.Combine(_tree.Source, "a"));
        _tree.Add(after, TestTrees.Random(3000, 3));

        // One release cannot list both: the client commits moves before deletes, so it could not write the new path.
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => Build(Opts(previous: v1.Manifest), "2.0.0", "v2"));
        Assert.Contains("needs two releases", ex.Message);
        Assert.Contains($"'{before}'", ex.Message);
        Assert.Contains($"'{after}'", ex.Message);
        Assert.False(File.Exists(Path.Combine(_tree.Output("v2"), "manifest.json.zst")));

        // The validator does not exempt Delete entries either: a hand-written manifest with both is rejected.
        var listed = await Build(Opts(), "2.0.0", "v2-plain");
        var both = listed.Manifest with
        {
            Files = [.. listed.Manifest.Files, new ReleaseFile { Path = before, Size = 0, Sha256 = EmptySha256, Strategy = UpdateStrategy.Delete }],
        };
        Assert.Throws<InvalidReleaseException>(() => ReleaseValidator.Validate(both));

        // Two releases: first drop the old path (its tombstone deletes it), then add the new layout.
        File.Delete(Path.Combine(_tree.Source, after.Replace('/', Path.DirectorySeparatorChar)));
        var v2 = await Build(Opts(previous: v1.Manifest), "2.0.0", "v2");
        Assert.Equal(UpdateStrategy.Delete, Entry(v2, before).Strategy);
        _tree.Add(after, TestTrees.Random(3000, 3));
        var v3 = await Build(Opts(previous: v2.Manifest), "3.0.0", "v3");
        Assert.DoesNotContain(v3.Manifest.Files, f => f.Path == before); // the carried tombstone is dropped
        Assert.Equal(UpdateStrategy.Delta, Entry(v3, after).Strategy);
        ReleaseValidator.Validate(v3.Manifest, ReadTable(v3, "v3"));
    }
    [Fact]
    public async Task Rewrite_GivesWhatABuildOfTheSameFilesGives()
    {
        _tree.Add("b.bin", TestTrees.Random(3000, 1));
        _tree.Add("z.bin", TestTrees.Random(3000, 2));
        await Build(Opts());
        _tree.Add("a.bin", TestTrees.Random(3000, 3));
        _tree.Add("m/c.bin", TestTrees.Random(3000, 4));
        var newer = await Build(Opts(), "1.0.1", "newer");
        Remove("a.bin");
        Remove("m/c.bin");
        await Build(Opts(previous: newer.Manifest), "1.0.2", "built");
        File.WriteAllText(Path.Combine(_tree.Output("out"), "manifest.json.zst.sig"), "stale");

        var manifest = await ReleaseBuilder.RewriteAsync(_tree.Output("out"), "1.0.2", null, newer.Manifest, CancellationToken.None);

        Assert.Equal(["a.bin", "m/c.bin"], manifest.Files.Where(f => f.Strategy == UpdateStrategy.Delete).Select(f => f.Path));
        foreach (var file in new[] { "manifest.json.zst", "chunks.bin.zst" })
            Assert.Equal(File.ReadAllBytes(Path.Combine(_tree.Output("built"), file)), File.ReadAllBytes(Path.Combine(_tree.Output("out"), file)));
        Assert.False(File.Exists(Path.Combine(_tree.Output("out"), "manifest.json.zst.sig")));
    }
}
