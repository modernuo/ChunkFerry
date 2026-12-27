using System.Buffers.Binary;
using System.Reflection;
using System.Text.Json;
using ChunkFerry.CLI.Build;
using ChunkFerry.CLI.Commands;
using ChunkFerry.CLI.Services;
using ChunkFerry.CLI.Services.Credentials;
using ChunkFerry.CLI.Signing;
using ChunkFerry.CLI.Workspace;
using ChunkFerry.Common.Chunking;
using ChunkFerry.Common.Manifest;
using ChunkFerry.Common.Release;
using ChunkFerry.CLI.Formats;
using ChunkFerry.Formats.Uop;
using ChunkFerry.Formats.UoPack;
using ChunkFerry.SDK.Formats;
using ChunkFerry.SDK.Release;
using ChunkFerry.Tests.Formats.Uop;
using ChunkFerry.Tests.Formats.UoPack;

namespace ChunkFerry.CLI.Tests;

/// <summary>The CLI build path (WorkspaceBuildService over ReleaseBuilder) emits the release layout.</summary>
/// <remarks>
/// A set CHUNKFERRY_SIGNING_KEY makes a build sign, so these unsigned-build tests clear it and join the collection that
/// owns the variable.
/// </remarks>
[Collection(SigningEnvironmentCollection.Name)]
public sealed class BuildCommandTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "chunkferry_buildv2_" + Guid.NewGuid().ToString("N"));
    private readonly string? _savedEnv = Environment.GetEnvironmentVariable(SigningKeyStore.EnvVar);

    public BuildCommandTests() => Environment.SetEnvironmentVariable(SigningKeyStore.EnvVar, null);

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(SigningKeyStore.EnvVar, _savedEnv);
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    private string Source(params (string Path, byte[] Data)[] files) =>
        ReleaseTestHelper.WriteTree(Path.Combine(_root, "src"), files);

    [Fact]
    public async Task WorkspaceBuild_WritesLayout_NoSignatures()
    {
        var workspace = await ReleaseTestHelper.InitWorkspaceAsync(Path.Combine(_root, "ws"), "prod");
        var shared = ReleaseTestHelper.Random(300_000, 1);
        var input = Source(
            ("client.exe", ReleaseTestHelper.Random(200_000, 2)),
            ("data/art.mul", shared),
            ("data/art-copy.mul", shared),   // identical file: stored once
            ("readme.txt", "hello"u8.ToArray()),
            ("build.log", "excluded by default"u8.ToArray()));

        var outcome = await ReleaseTestHelper.BuildAsync(workspace, "prod", "1.0.0", input);

        var versionDir = workspace.GetVersionPath("prod", "1.0.0");
        Assert.True(File.Exists(Path.Combine(versionDir, "manifest.json.zst")));
        Assert.True(File.Exists(Path.Combine(versionDir, "chunks.bin.zst")));
        Assert.True(File.Exists(Path.Combine(versionDir, "version.json")));
        Assert.NotEmpty(Directory.GetFiles(Path.Combine(versionDir, "bundles"), "*.cfb"));
        Assert.Empty(Directory.GetFiles(versionDir, "*.sig", SearchOption.AllDirectories));

        // Output validates and loads exactly as a client would load it.
        var loaded = await ReleaseTestHelper.LoadAsync(versionDir);
        ReleaseValidator.Validate(loaded.Manifest, loaded.Chunks);
        Assert.Equal("1.0.0", loaded.Manifest.Version);
        Assert.Equal(4, loaded.Manifest.Files.Count);   // build.log excluded
        Assert.DoesNotContain(loaded.Manifest.Files, f => f.Path == "build.log");

        // Dedup is reported: the duplicate file adds no unique bytes.
        var meta = outcome.Metadata;
        Assert.True(meta.Output.UniqueRawBytes < meta.Output.RawBytes);
        Assert.Equal(outcome.Result.StoredBytes, meta.Output.BundleTotalSize);
        Assert.Equal(loaded.Manifest.Bundles.Count, meta.Output.BundleCount);
        Assert.Equal(loaded.Manifest.ChunkTable.ChunkCount, meta.Chunking.TotalChunks);

        // Workspace bookkeeping.
        var reloaded = await workspace.LoadVersionMetadataAsync("prod", "1.0.0", TestContext.Current.CancellationToken);
        Assert.Equal(VersionStatus.Staged, reloaded!.Status);
        var cliVersion = typeof(CliBuilder).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;
        Assert.Equal(cliVersion, reloaded.Build.ChunkFerryVersion);
        Assert.Contains((await workspace.LoadStateAsync(TestContext.Current.CancellationToken)).PendingPublish, p => p.Channel == "prod" && p.Version == "1.0.0");
    }

    [Fact]
    public async Task WorkspaceBuild_DefaultsToLargeFilesChunking()
    {
        var workspace = await ReleaseTestHelper.InitWorkspaceAsync(Path.Combine(_root, "ws"), "prod");
        var input = Source(("a.bin", ReleaseTestHelper.Random(100_000, 3)));

        var outcome = await ReleaseTestHelper.BuildAsync(workspace, "prod", "1.0.0", input);

        var c = outcome.Result.Manifest.Chunking;
        Assert.Equal("fastcdc-v1", c.Algorithm);
        Assert.Equal((16 * 1024, 64 * 1024, 256 * 1024), (c.MinSize, c.AverageSize, c.MaxSize));
    }

    [Fact]
    public async Task WorkspaceBuild_Rebuild_ReplacesOldBundles()
    {
        var workspace = await ReleaseTestHelper.InitWorkspaceAsync(Path.Combine(_root, "ws"), "prod");
        var input = Source(("a.bin", ReleaseTestHelper.Random(100_000, 4)));
        var versionDir = workspace.GetVersionPath("prod", "1.0.0");

        await ReleaseTestHelper.BuildAsync(workspace, "prod", "1.0.0", input);
        await ReleaseTestHelper.BuildAsync(workspace, "prod", "1.0.0", input);

        await ReleaseTestHelper.LoadAsync(versionDir);
    }

    [Fact]
    public async Task WorkspaceBuild_SecondVersion_EmitsTombstone()
    {
        var workspace = await ReleaseTestHelper.InitWorkspaceAsync(Path.Combine(_root, "ws"), "prod");
        var keep = ReleaseTestHelper.Random(100_000, 1);
        await ReleaseTestHelper.BuildAsync(workspace, "prod", "1.0.0",
            ReleaseTestHelper.WriteTree(Path.Combine(_root, "v1"), ("keep.bin", keep), ("old.bin", ReleaseTestHelper.Random(1000, 2))));
        await ReleaseTestHelper.BuildAsync(workspace, "prod", "2.0.0",
            ReleaseTestHelper.WriteTree(Path.Combine(_root, "v2"), ("keep.bin", keep)));

        var v2 = (await ReleaseTestHelper.LoadAsync(workspace.GetVersionPath("prod", "2.0.0"))).Manifest;
        var tombstone = Assert.Single(v2.Files, f => f.Path == "old.bin");
        Assert.Equal(UpdateStrategy.Delete, tombstone.Strategy);
        Assert.Equal(0, tombstone.Size);

        // The next build chains from the last built version and carries the tombstone forward (v1 -> v3 skips).
        var outcome = await ReleaseTestHelper.BuildAsync(workspace, "prod", "3.0.0",
            ReleaseTestHelper.WriteTree(Path.Combine(_root, "v3"), ("keep.bin", keep)));
        Assert.Equal(1, outcome.Result.DeleteEntries);
        Assert.Contains(outcome.Result.Manifest.Files, f => f.Path == "old.bin" && f.Strategy == UpdateStrategy.Delete);

        // A rebuild of the same version (--force) does not tombstone against itself.
        outcome = await ReleaseTestHelper.BuildAsync(workspace, "prod", "1.0.0",
            ReleaseTestHelper.WriteTree(Path.Combine(_root, "v1b"), ("keep.bin", keep), ("old.bin", [7])));
        Assert.Equal(0, outcome.Result.DeleteEntries);
    }

    [Fact]
    public async Task WorkspaceBuild_ForceRebuildOfOldVersion_ThenNext_StillTombstonesDroppedFile()
    {
        // v1 {K}, v2 {K, F}, v3 {K} (F tombstoned), --force rebuild v1 {K}, then v4 {K}: v4 must still delete F.
        var workspace = await ReleaseTestHelper.InitWorkspaceAsync(Path.Combine(_root, "ws"), "prod");
        var k = ("K.bin", ReleaseTestHelper.Random(50_000, 1));
        var f = ("F.bin", ReleaseTestHelper.Random(1000, 2));
        string Tree(string name, params (string, byte[])[] files) => ReleaseTestHelper.WriteTree(Path.Combine(_root, name), files);

        await ReleaseTestHelper.BuildAsync(workspace, "prod", "1.0.0", Tree("v1", k));
        await ReleaseTestHelper.BuildAsync(workspace, "prod", "2.0.0", Tree("v2", k, f));
        var v3 = await ReleaseTestHelper.BuildAsync(workspace, "prod", "3.0.0", Tree("v3", k));
        Assert.Contains(v3.Result.Manifest.Files, e => e.Path == "F.bin" && e.Strategy == UpdateStrategy.Delete);
        var v1 = await ReleaseTestHelper.BuildAsync(workspace, "prod", "1.0.0", Tree("v1b", k));
        Assert.Equal("prod/3.0.0", v1.PreviousRelease);
        Assert.Contains(v1.Result.Manifest.Files, e => e.Path == "F.bin" && e.Strategy == UpdateStrategy.Delete); // harmless

        var v4 = await ReleaseTestHelper.BuildAsync(workspace, "prod", "4.0.0", Tree("v4", k));

        Assert.Equal("prod/1.0.0", v4.PreviousRelease); // latest by build time
        var manifest = (await ReleaseTestHelper.LoadAsync(workspace.GetVersionPath("prod", "4.0.0"))).Manifest;
        Assert.Contains(manifest.Files, e => e.Path == "F.bin" && e.Strategy == UpdateStrategy.Delete);
    }

    [Fact]
    public async Task WorkspaceBuild_VersionWithoutBuildTime_IsNotAPreviousRelease()
    {
        var workspace = await ReleaseTestHelper.InitWorkspaceAsync(Path.Combine(_root, "ws"), "prod");
        var k = ("K.bin", ReleaseTestHelper.Random(50_000, 1));
        await ReleaseTestHelper.BuildAsync(workspace, "prod", "1.0.0",
            ReleaseTestHelper.WriteTree(Path.Combine(_root, "v1"), k, ("F.bin", ReleaseTestHelper.Random(1000, 2))));
        File.Delete(Path.Combine(workspace.GetVersionPath("prod", "1.0.0"), "version.json"));

        var v2 = await ReleaseTestHelper.BuildAsync(workspace, "prod", "2.0.0", ReleaseTestHelper.WriteTree(Path.Combine(_root, "v2"), k));

        Assert.Null(v2.PreviousRelease);
        Assert.Equal(0, v2.Result.DeleteEntries);

        // With no qualifying version, --base is used.
        File.Delete(Path.Combine(workspace.GetVersionPath("prod", "2.0.0"), "version.json"));
        var v3 = await ReleaseTestHelper.BuildAsync(workspace, "prod", "3.0.0", ReleaseTestHelper.WriteTree(Path.Combine(_root, "v3"), k),
            basedOn: new BasedOnInfo { Channel = "prod", Version = "1.0.0" });
        Assert.Equal("prod/1.0.0", v3.PreviousRelease);
        Assert.Contains(v3.Result.Manifest.Files, e => e.Path == "F.bin" && e.Strategy == UpdateStrategy.Delete);
    }

    [Fact]
    public async Task WorkspaceBuild_VanillaPreset_WritesRulesToManifest()
    {
        var workspace = await ReleaseTestHelper.InitWorkspaceAsync(Path.Combine(_root, "ws"), "prod");
        var config = await workspace.LoadConfigAsync(TestContext.Current.CancellationToken);
        config.Defaults!.Managed = new ManagedConfig { Preset = "vanilla-uo" };
        await workspace.SaveConfigAsync(config, TestContext.Current.CancellationToken);
        var input = Source(
            ("client.exe", ReleaseTestHelper.Random(2000, 1)),
            ("uo.cfg", "player"u8.ToArray()),
            ("Desktop/acct/macros.txt", "player"u8.ToArray()),
            ("Data/art.mul", ReleaseTestHelper.Random(2000, 2)));

        var outcome = await ReleaseTestHelper.BuildAsync(WorkspaceManager.ForPath(Path.Combine(_root, "ws")), "prod", "1.0.0", input);

        var manifest = (await ReleaseTestHelper.LoadAsync(workspace.GetVersionPath("prod", "1.0.0"))).Manifest;
        Assert.Equal(ManagedMode.Rules, manifest.Managed.Mode);
        Assert.Equal(UopPresets.VanillaUo.Rules, manifest.Managed.Rules);
        Assert.Equal(["Data/art.mul", "client.exe"], manifest.Files.Select(f => f.Path).Order(StringComparer.Ordinal));
        Assert.Equal(manifest.Managed.Rules, outcome.Result.Manifest.Managed.Rules);

        // The request (build --managed) wins over the workspace config.
        manifest = (await new WorkspaceBuildService(workspace).BuildAsync(new WorkspaceBuildRequest
        {
            Channel = "prod", Version = "2.0.0", InputPath = input, CompressionLevel = 3, Managed = ManagedSet.Exact,
        }, null, CancellationToken.None)).Result.Manifest;
        Assert.Equal(ManagedMode.Exact, manifest.Managed.Mode);
        Assert.Contains(manifest.Files, f => f.Path == "uo.cfg");
    }

    [Fact]
    public async Task WorkspaceBuild_FailsForUnknownChannelAndMissingInput()
    {
        var workspace = await ReleaseTestHelper.InitWorkspaceAsync(Path.Combine(_root, "ws"), "prod");
        var service = new WorkspaceBuildService(workspace);

        await Assert.ThrowsAsync<WorkspaceException>(() => service.BuildAsync(
            new WorkspaceBuildRequest { Channel = "nope", Version = "1.0.0", InputPath = _root }, null, CancellationToken.None));
        await Assert.ThrowsAsync<WorkspaceException>(() => service.BuildAsync(
            new WorkspaceBuildRequest { Channel = "prod", Version = "1.0.0", InputPath = Path.Combine(_root, "missing") }, null, CancellationToken.None));
    }

    [Fact]
    public async Task WorkspaceBuild_Failure_RemovesPartialVersionDirectory()
    {
        var workspace = await ReleaseTestHelper.InitWorkspaceAsync(Path.Combine(_root, "ws"), "prod");
        var input = Source(("ok.bin", ReleaseTestHelper.Random(1000, 1)), ("bad#name.bin", [1]));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => ReleaseTestHelper.BuildAsync(workspace, "prod", "2.0.0", input));
        Assert.Contains("bad#name.bin", ex.Message);
        Assert.False(Directory.Exists(workspace.GetVersionPath("prod", "2.0.0")));
    }

    [Fact]
    public async Task WorkspaceBuild_FailedRebuildOfExistingVersion_LeavesItByteIdentical()
    {
        var workspace = await ReleaseTestHelper.InitWorkspaceAsync(Path.Combine(_root, "ws"), "prod");
        var good = ReleaseTestHelper.WriteTree(Path.Combine(_root, "good"), ("ok.bin", ReleaseTestHelper.Random(300_000, 1)));
        await ReleaseTestHelper.BuildAsync(workspace, "prod", "1.0.0", good);
        var dir = workspace.GetVersionPath("prod", "1.0.0");
        Dictionary<string, byte[]> Snapshot() => Directory.GetFiles(dir, "*", SearchOption.AllDirectories)
            .ToDictionary(f => Path.GetRelativePath(dir, f), File.ReadAllBytes);
        var before = Snapshot();
        Assert.Contains("manifest.json.zst", before.Keys);
        Assert.Contains("chunks.bin.zst", before.Keys);
        Assert.Contains(before.Keys, k => k.StartsWith("bundles"));

        var bad = ReleaseTestHelper.WriteTree(Path.Combine(_root, "bad"), ("ok.bin", [1]), ("bad#name.bin", [2]));
        await Assert.ThrowsAsync<InvalidOperationException>(() => ReleaseTestHelper.BuildAsync(workspace, "prod", "1.0.0", bad));

        var after = Snapshot();
        Assert.Equal(before.Keys.Order(), after.Keys.Order());
        foreach (var (name, bytes) in before) Assert.Equal(bytes, after[name]);
    }

    [Theory]
    [InlineData("..")]
    [InlineData("a/b")]
    [InlineData("")]
    public async Task WorkspaceBuild_InvalidVersion_IsRejectedBeforeTouchingTheWorkspace(string version)
    {
        var workspace = await ReleaseTestHelper.InitWorkspaceAsync(Path.Combine(_root, "ws"), "prod");
        var input = Source(("ok.bin", ReleaseTestHelper.Random(1000, 1)));
        var before = Directory.GetFileSystemEntries(Path.Combine(_root, "ws"), "*", SearchOption.AllDirectories).Order().ToArray();

        await Assert.ThrowsAsync<WorkspaceException>(() => ReleaseTestHelper.BuildAsync(workspace, "prod", version, input));
        Assert.Equal(before, Directory.GetFileSystemEntries(Path.Combine(_root, "ws"), "*", SearchOption.AllDirectories).Order().ToArray());
    }

    [Fact]
    public async Task WorkspaceBuild_RejectsCaseCollidingPaths_NamingBoth()
    {
        // Needs a case-sensitive file system to create both; the check itself is exercised in SDK tests.
        var workspace = await ReleaseTestHelper.InitWorkspaceAsync(Path.Combine(_root, "ws"), "prod");
        var input = Path.Combine(_root, "src");
        Directory.CreateDirectory(input);
        File.WriteAllText(Path.Combine(input, "Art.uop"), "x");
        File.WriteAllText(Path.Combine(input, "art.uop"), "y");
        if (Directory.GetFiles(input).Length < 2) return; // case-insensitive host

        var ex = await Assert.ThrowsAnyAsync<Exception>(() => ReleaseTestHelper.BuildAsync(workspace, "prod", "1.0.0", input));
        Assert.Contains("Art.uop", ex.Message);
        Assert.Contains("art.uop", ex.Message);
    }

    [Fact]
    public async Task BuildComparer_ComparesReleaseManifests()
    {
        var workspace = await ReleaseTestHelper.InitWorkspaceAsync(Path.Combine(_root, "ws"), "prod");
        var unchanged = ReleaseTestHelper.Random(100_000, 5);
        var v1 = Source(
            ("keep.bin", unchanged),
            ("change.bin", ReleaseTestHelper.Random(100_000, 6)),
            ("gone.bin", ReleaseTestHelper.Random(80_000, 7)));
        await ReleaseTestHelper.BuildAsync(workspace, "prod", "1.0.0", v1);
        var baseManifest = (await ReleaseTestHelper.LoadAsync(workspace.GetVersionPath("prod", "1.0.0"))).Manifest;

        var v2 = Path.Combine(_root, "src2");
        ReleaseTestHelper.WriteTree(v2,
            ("keep.bin", unchanged),
            ("change.bin", ReleaseTestHelper.Random(100_000, 66)),
            ("added.bin", ReleaseTestHelper.Random(100_000, 8)));

        var result = await new BuildComparer().CompareAsync(v2, baseManifest, TestContext.Current.CancellationToken);

        Assert.Equal("1.0.0", result.BaseVersion);
        Assert.Equal(["added.bin"], result.NewFiles.Select(f => f.Path));
        Assert.Equal(["change.bin"], result.ModifiedFiles.Select(f => f.Path));
        Assert.Equal(["gone.bin"], result.DeletedFiles.Select(f => f.Path));
        Assert.Equal(["keep.bin"], result.UnchangedFiles.Select(f => f.Path));
    }

    // The CLI registers DefaultFormats for every build.

    private static byte[] SyntheticUopFile(int seed) =>
        SyntheticUop.Build(SyntheticUop.RandomEntries(count: 40, length: 20_000, seed), blockCapacity: 16, seed);

    [Fact]
    public async Task WorkspaceBuild_UopFile_RecordsUopFormat()
    {
        var workspace = await ReleaseTestHelper.InitWorkspaceAsync(Path.Combine(_root, "ws"), "prod");
        var uop = SyntheticUopFile(1);
        var input = Source(
            ("Data/artLegacyMUL.uop", uop),
            ("Data/art.mul", ReleaseTestHelper.Random(100_000, 2)),
            ("Data/notreally.uop", ReleaseTestHelper.Random(100_000, 3)));   // no MYP header: plain

        await ReleaseTestHelper.BuildAsync(workspace, "prod", "1.0.0", input);

        var loaded = await ReleaseTestHelper.LoadAsync(workspace.GetVersionPath("prod", "1.0.0"));
        ReleaseValidator.Validate(loaded.Manifest, loaded.Chunks);
        var files = loaded.Manifest.Files;
        Assert.Equal(UopFormat.Id, files.Single(f => f.Path == "Data/artLegacyMUL.uop").Format);
        Assert.Null(files.Single(f => f.Path == "Data/art.mul").Format);
        Assert.Null(files.Single(f => f.Path == "Data/notreally.uop").Format);
    }

    [Fact]
    public async Task WorkspaceBuild_SyntheticPack_RecordsFormats()
    {
        // A ModernUO client pack under the workspace's uo-pack preset: pages, regions and record stores are uopack-v1;
        // the pack manifest, loose files and Kind 0 files without a record-store magic are plain.
        var workspace = await ReleaseTestHelper.InitWorkspaceAsync(Path.Combine(_root, "ws"), "prod");
        var config = await workspace.LoadConfigAsync(TestContext.Current.CancellationToken);
        config.Defaults!.Managed = new ManagedConfig { Preset = "uo-pack" };
        await workspace.SaveConfigAsync(config, TestContext.Current.CancellationToken);
        var input = Path.Combine(_root, "pack");
        SyntheticPack.Write(input, SyntheticPack.Default(1));

        await ReleaseTestHelper.BuildAsync(WorkspaceManager.ForPath(Path.Combine(_root, "ws")), "prod", "1.0.0", input);

        var loaded = await ReleaseTestHelper.LoadAsync(workspace.GetVersionPath("prod", "1.0.0"));
        ReleaseValidator.Validate(loaded.Manifest, loaded.Chunks);
        Assert.Equal(ManagedMode.Exact, loaded.Manifest.Managed.Mode);
        var formats = loaded.Manifest.Files.ToDictionary(f => f.Path, f => f.Format);
        string[] packFiles =
        [
            "art/page_0000.bin", "art/page_0001.bin", "art/page_0002.bin", "map/0/r_0_0.bin", "map/0/r_0_1.bin",
            "gumps/gumps.bin", "audio/sounds.bin",
        ];
        string[] plainFiles = ["manifest.json", "loose/prof.txt", "tiledata.bin"];
        Assert.Equal(packFiles.Concat(plainFiles).Order(StringComparer.Ordinal), formats.Keys.Order(StringComparer.Ordinal));
        foreach (var path in packFiles) Assert.Equal(UoPackFormat.Id, formats[path]);
        foreach (var path in plainFiles) Assert.Null(formats[path]);
    }

    [Fact]
    public async Task WorkspaceBuild_ManagedUoPackRequest_OverridesVanillaWorkspace()
    {
        // build --managed uo-pack replaces a workspace's vanilla-uo rules with the exact pack set.
        var workspace = await ReleaseTestHelper.InitWorkspaceAsync(Path.Combine(_root, "ws"), "prod");
        var config = await workspace.LoadConfigAsync(TestContext.Current.CancellationToken);
        config.Defaults!.Managed = new ManagedConfig { Preset = "vanilla-uo" };
        await workspace.SaveConfigAsync(config, TestContext.Current.CancellationToken);
        var input = Path.Combine(_root, "pack");
        SyntheticPack.Write(input, SyntheticPack.Default(2));
        Assert.True(ManagedPresets.TryGet("uo-pack", out var pack));

        var manifest = (await new WorkspaceBuildService(WorkspaceManager.ForPath(Path.Combine(_root, "ws"))).BuildAsync(
            new WorkspaceBuildRequest { Channel = "prod", Version = "1.0.0", InputPath = input, CompressionLevel = 3, Managed = pack },
            null, TestContext.Current.CancellationToken)).Result.Manifest;

        Assert.Equal(ManagedMode.Exact, manifest.Managed.Mode);
        Assert.Empty(manifest.Managed.Rules);
        Assert.Equal(UoPackFormat.Id, manifest.Files.Single(f => f.Path == "gumps/gumps.bin").Format);
    }

    [Fact]
    public async Task Build_Json_DamagedUop_IsTaggedUop_ChunkedLikePlain_NoFallbackWarning()
    {
        // The uop-v1 plugin never throws for data reasons: a damaged container keeps its format id and is
        // tiled opaque, which equals the plain chunker's cut. Only a plugin that throws gets build.formatFallback (below).
        var workspace = await ReleaseTestHelper.InitWorkspaceAsync(Path.Combine(_root, "ws"), "prod");
        var uop = SyntheticUopFile(4);
        BinaryPrimitives.WriteInt64LittleEndian(uop.AsSpan(12), uop.Length + 1_000L);   // first block table past EOF
        var input = Source(("Data/art.uop", uop));

        var (exit, envelope) = await BuildJsonAsync(new ReleaseService(new NoCredentials()), input);

        Assert.Equal(0, exit);
        Assert.True(envelope.GetProperty("ok").GetBoolean());
        Assert.DoesNotContain(Codes(envelope), c => c == ReleaseBuildWarningCodes.FormatFallback);
        var loaded = await ReleaseTestHelper.LoadAsync(workspace.GetVersionPath("prod", "1.0.0"));
        var file = Assert.Single(loaded.Manifest.Files);
        Assert.Equal(UopFormat.Id, file.Format);
        using var ms = new MemoryStream(uop);
        var plain = new FastCDCChunker().Chunk(ms, loaded.Manifest.Chunking.ToOptions()).Select(c => c.Length);
        Assert.Equal(plain, loaded.Chunks.GetFileChunks(0).ToArray().Select(i => loaded.Chunks.Chunks[i].Length));
    }

    [Fact]
    public async Task Build_Json_PluginDataFailure_SurfacesFormatFallbackWarning()
    {
        await ReleaseTestHelper.InitWorkspaceAsync(Path.Combine(_root, "ws"), "prod");
        var input = Source(("Data/art.uop", SyntheticUopFile(5)), ("client.exe", ReleaseTestHelper.Random(10_000, 6)));
        var formats = FormatRegistry.Empty.Add(new FailingUopPlugin());

        var (exit, envelope) = await BuildJsonAsync(new ReleaseService(new NoCredentials(), null, null, formats), input);

        Assert.Equal(0, exit);
        Assert.True(envelope.GetProperty("ok").GetBoolean());
        var warning = Assert.Single(envelope.GetProperty("warnings").EnumerateArray(),
            w => w.GetProperty("code").GetString() == "build.formatFallback");
        Assert.Equal("Data/art.uop", warning.GetProperty("path").GetString());
        Assert.Contains("test-failing-uop", warning.GetProperty("message").GetString());
    }

    /// <summary>Runs <c>build --json</c> over <paramref name="release"/> for version 1.0.0 of channel prod.</summary>
    private async Task<(int Exit, JsonElement Envelope)> BuildJsonAsync(ReleaseService release, string input)
    {
        var stdout = new StringWriter();
        var exit = await CliBuilder.RunAsync(new FakeOwnerServices { Release = release },
            ["build", "-w", Path.Combine(_root, "ws"), "--source", input, "--version", "1.0.0", "--json"],
            stdout, new StringWriter(), _ => null, CliHost.Detached(_root), TestContext.Current.CancellationToken);
        using var doc = JsonDocument.Parse(stdout.ToString());
        return (exit, doc.RootElement.Clone());
    }

    private static IEnumerable<string?> Codes(JsonElement envelope) =>
        envelope.GetProperty("warnings").EnumerateArray().Select(w => w.GetProperty("code").GetString());

    /// <summary>Detects <c>.uop</c> files and fails reading them with a data exception.</summary>
    private sealed class FailingUopPlugin : IFormatPlugin
    {
        public string FormatId => "test-failing-uop";

        public bool Detect(string relativePath, ReadOnlySpan<byte> head) => relativePath.EndsWith(".uop", StringComparison.Ordinal);

        public IEnumerable<ChunkBoundary> GetChunks(Stream file, ChunkingOptions options) =>
            throw new InvalidDataException("unreadable table");
    }

    private sealed class NoCredentials : ICredentialStore
    {
        public CredentialLoad Load() => CredentialLoad.Failed("none");
        public IReadOnlyList<string> Save(S3Credentials credentials) => [];
        public bool Delete() => false;
        public string Description => "none";
    }
}
