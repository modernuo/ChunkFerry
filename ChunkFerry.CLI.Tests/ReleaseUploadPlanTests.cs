using ChunkFerry.CLI.Publishing;
using ChunkFerry.CLI.Storage;
using ChunkFerry.Common.Release;

namespace ChunkFerry.CLI.Tests;

public class ReleaseUploadPlanTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "chunkferry_plan_" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    private string MakeVersionDir(int bundles = 3)
    {
        var dir = Path.Combine(_root, "v");
        Directory.CreateDirectory(Path.Combine(dir, "bundles"));
        // Created out of order to prove the plan sorts.
        for (var i = bundles - 1; i >= 0; i--)
            File.WriteAllBytes(Path.Combine(dir, "bundles", $"{i:D4}.cfb"), [1, 2, 3, (byte)i]);
        File.WriteAllBytes(Path.Combine(dir, "chunks.bin.zst"), [9, 9]);
        File.WriteAllText(Path.Combine(dir, "manifest.json.zst"), "{}");
        File.WriteAllText(Path.Combine(dir, "version.json"), "{}");
        return dir;
    }

    [Fact]
    public void MaxManifestSize_MatchesTheSdkClientLimit() =>
        // The CLI keeps its own copy because the SDK's loader is internal; publishing must not accept what clients refuse.
        Assert.Equal(ChunkFerry.SDK.Release.ManifestLoader.MaxManifestSize, ReleaseUploadPlan.MaxManifestSize);

    [Fact]
    public void Create_OrdersBundlesThenChunkTableThenManifest()
    {
        var plan = ReleaseUploadPlan.Create(MakeVersionDir(), "prod/versions/1.0");

        Assert.Equal(
            ["prod/versions/1.0/bundles/0000.cfb", "prod/versions/1.0/bundles/0001.cfb", "prod/versions/1.0/bundles/0002.cfb",
             "prod/versions/1.0/chunks.bin.zst", "prod/versions/1.0/manifest.json.zst"],
            plan.Select(i => i.RemotePath));
    }

    [Fact]
    public void Create_ExcludesVersionMetadata()
    {
        var plan = ReleaseUploadPlan.Create(MakeVersionDir(), "p");
        Assert.DoesNotContain(plan, i => i.RemotePath.Contains("version.json"));
        Assert.DoesNotContain(plan, i => i.RemotePath.EndsWith("channel.json"));
    }

    [Fact]
    public void Create_SetsImmutableCacheControl_AndNoEncoding()
    {
        var plan = ReleaseUploadPlan.Create(MakeVersionDir(), "p");
        Assert.All(plan, i => Assert.Equal("public, max-age=31536000, immutable", i.CacheControl));
        Assert.All(plan, i => Assert.Equal("application/octet-stream", i.ContentType));
        // UploadItem carries no content-encoding at all.
        Assert.DoesNotContain(typeof(UploadItem).GetProperties(), p => p.Name.Contains("Encoding"));
    }

    [Fact]
    public void Create_RemotePathsUseForwardSlashes()
    {
        var plan = ReleaseUploadPlan.Create(MakeVersionDir(), "prod\\versions\\1.0\\");
        Assert.All(plan, i => Assert.DoesNotContain('\\', i.RemotePath));
        Assert.All(plan, i => Assert.StartsWith("prod/versions/1.0/", i.RemotePath));
    }

    [Fact]
    public async Task CreateValidated_RealRelease_ListsEveryObject()
    {
        var ws = await ReleaseTestHelper.InitWorkspaceAsync(Path.Combine(_root, "ws"), "prod");
        var input = ReleaseTestHelper.WriteTree(Path.Combine(_root, "in"), ("a.bin", ReleaseTestHelper.Random(300_000, 1)));
        await ReleaseTestHelper.BuildAsync(ws, "prod", "1.0", input);

        var plan = await ReleaseUploadPlan.CreateValidatedAsync(ws.GetVersionPath("prod", "1.0"), "prod/versions/1.0", TestContext.Current.CancellationToken);

        Assert.EndsWith("/chunks.bin.zst", plan[^2].RemotePath);
        Assert.EndsWith("/manifest.json.zst", plan[^1].RemotePath);
        Assert.Contains(plan, i => i.RemotePath.EndsWith("/bundles/0000.cfb"));
    }

    [Fact]
    public async Task CreateValidated_MissingChunkTableOrBundle_ThrowsBeforeUpload()
    {
        var ws = await ReleaseTestHelper.InitWorkspaceAsync(Path.Combine(_root, "ws"), "prod");
        var input = ReleaseTestHelper.WriteTree(Path.Combine(_root, "in"), ("a.bin", ReleaseTestHelper.Random(300_000, 1)));
        await ReleaseTestHelper.BuildAsync(ws, "prod", "1.0", input);
        var dir = ws.GetVersionPath("prod", "1.0");

        var bundle = Path.Combine(dir, "bundles", "0000.cfb");
        var saved = File.ReadAllBytes(bundle);
        File.Delete(bundle);
        Assert.Contains("0000.cfb", (await Assert.ThrowsAsync<InvalidReleaseException>(() => ReleaseUploadPlan.CreateValidatedAsync(dir, "p/versions/1.0", TestContext.Current.CancellationToken))).Message);
        File.WriteAllBytes(bundle, saved);

        File.Delete(Path.Combine(dir, "chunks.bin.zst"));
        Assert.Contains("chunks.bin.zst", (await Assert.ThrowsAsync<InvalidReleaseException>(() => ReleaseUploadPlan.CreateValidatedAsync(dir, "p/versions/1.0", TestContext.Current.CancellationToken))).Message);
    }

    [Fact]
    public async Task CreateValidated_BundleOfEarlierVersion_IsRefused()
    {
        var ws = await ReleaseTestHelper.InitWorkspaceAsync(Path.Combine(_root, "ws"), "prod");
        var input = ReleaseTestHelper.WriteTree(Path.Combine(_root, "in"), ("a.bin", ReleaseTestHelper.Random(50_000, 1)));
        await ReleaseTestHelper.BuildAsync(ws, "prod", "1.1", input);
        var path = ws.GetManifestPath("prod", "1.1");
        var manifest = ReleaseMetadata.DecodeManifest(File.ReadAllBytes(path));
        File.WriteAllBytes(path, ReleaseMetadata.EncodeManifest(manifest with { Bundles = [manifest.Bundles[0] with { Version = "1.0" }] }));

        var ex = await Assert.ThrowsAsync<InvalidReleaseException>(() =>
            ReleaseUploadPlan.CreateValidatedAsync(ws.GetVersionPath("prod", "1.1"), "prod/versions/1.1", TestContext.Current.CancellationToken));
        Assert.Contains("belongs to version '1.0'", ex.Message);
    }

    [Fact]
    public async Task CreateValidated_RemoteVersionDiffersFromManifest_ThrowsBeforeUpload()
    {
        var ws = await ReleaseTestHelper.InitWorkspaceAsync(Path.Combine(_root, "ws"), "prod");
        var input = ReleaseTestHelper.WriteTree(Path.Combine(_root, "in"), ("a.bin", ReleaseTestHelper.Random(50_000, 1)));
        await ReleaseTestHelper.BuildAsync(ws, "prod", "1.0", input);

        var ex = await Assert.ThrowsAsync<InvalidReleaseException>(() =>
            ReleaseUploadPlan.CreateValidatedAsync(ws.GetVersionPath("prod", "1.0"), "prod/versions/1.1", TestContext.Current.CancellationToken));
        Assert.Contains("'1.1'", ex.Message);
        Assert.Contains("'1.0'", ex.Message);
    }

    [Fact]
    public async Task CreateValidated_SameSizeTamperedChunkTable_FailsFullClientValidation()
    {
        var ws = await ReleaseTestHelper.InitWorkspaceAsync(Path.Combine(_root, "ws"), "prod");
        var input = ReleaseTestHelper.WriteTree(Path.Combine(_root, "in"), ("a.bin", ReleaseTestHelper.Random(50_000, 1)));
        await ReleaseTestHelper.BuildAsync(ws, "prod", "1.0", input);
        var table = Path.Combine(ws.GetVersionPath("prod", "1.0"), "chunks.bin.zst");
        var bytes = File.ReadAllBytes(table);
        bytes[^1] ^= 1; // same size, so only the SHA-256 pin (ManifestLoader) catches it
        File.WriteAllBytes(table, bytes);

        var ex = await Assert.ThrowsAsync<InvalidReleaseException>(() =>
            ReleaseUploadPlan.CreateValidatedAsync(ws.GetVersionPath("prod", "1.0"), "prod/versions/1.0", TestContext.Current.CancellationToken));
        Assert.Contains("chunks.bin.zst does not match manifest", ex.Message);
    }

    private sealed class FakeTarget : IUploadTarget
    {
        public Dictionary<string, long> Remote { get; } = new();
        public List<string> Uploaded { get; } = [];
        public string? FailOn { get; set; }
        public Dictionary<string, byte[]> RemoteBytes { get; } = new();
        public List<(string Path, string ContentType, string CacheControl)> BytesUploads { get; } = [];

        public Task<byte[]?> ReadAsync(string remotePath, long maxBytes, CancellationToken ct) =>
            Task.FromResult(RemoteBytes.TryGetValue(remotePath, out var b) ? b : null);

        public Task UploadBytesAsync(string remotePath, byte[] data, string contentType, string cacheControl, CancellationToken ct)
        {
            BytesUploads.Add((remotePath, contentType, cacheControl));
            return Task.CompletedTask;
        }

        public Task<(long Size, string ETag)?> StatAsync(string remotePath, CancellationToken ct) =>
            Task.FromResult<(long, string)?>(Remote.TryGetValue(remotePath, out var s) ? (s, "etag") : null);

        public Task UploadAsync(UploadItem item, IProgress<UploadProgress>? progress, CancellationToken ct)
        {
            if (item.RemotePath == FailOn) throw new IOException("boom");
            Uploaded.Add(item.RemotePath);
            Remote[item.RemotePath] = new FileInfo(item.LocalPath).Length;
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task Execute_UploadsInPlanOrder()
    {
        var plan = ReleaseUploadPlan.Create(MakeVersionDir(), "p");
        var target = new FakeTarget();
        await ReleaseUploadPlan.ExecuteAsync(plan, target, force: false, ct: TestContext.Current.CancellationToken);
        Assert.Equal(plan.Select(i => i.RemotePath), target.Uploaded);
    }

    [Fact]
    public async Task Execute_FailureStopsAndNamesObject_NothingAfterIsUploaded()
    {
        var plan = ReleaseUploadPlan.Create(MakeVersionDir(), "p");
        var target = new FakeTarget { FailOn = "p/bundles/0001.cfb" };

        var ex = await Assert.ThrowsAsync<UploadFailedException>(() => ReleaseUploadPlan.ExecuteAsync(plan, target, false, ct: TestContext.Current.CancellationToken));

        Assert.Contains("p/bundles/0001.cfb", ex.Message);
        Assert.Equal(["p/bundles/0000.cfb"], target.Uploaded);
    }

    [Fact]
    public async Task Execute_Resume_SkipsEqualSizeObjects_ButAlwaysUploadsManifest()
    {
        var plan = ReleaseUploadPlan.Create(MakeVersionDir(), "p");
        var target = new FakeTarget { FailOn = "p/bundles/0002.cfb" };
        await Assert.ThrowsAsync<UploadFailedException>(() => ReleaseUploadPlan.ExecuteAsync(plan, target, false, ct: TestContext.Current.CancellationToken));

        target.FailOn = null;
        target.Uploaded.Clear();
        var results = await ReleaseUploadPlan.ExecuteAsync(plan, target, false, ct: TestContext.Current.CancellationToken);

        Assert.Equal(["p/bundles/0002.cfb", "p/chunks.bin.zst", "p/manifest.json.zst"], target.Uploaded);
        Assert.Equal(2, results.Count(r => r.Skipped));

        // Even when everything is present, manifest.json.zst is rewritten last.
        target.Uploaded.Clear();
        await ReleaseUploadPlan.ExecuteAsync(plan, target, false, ct: TestContext.Current.CancellationToken);
        Assert.Equal(["p/manifest.json.zst"], target.Uploaded);
    }

    [Fact]
    public async Task Execute_SizeMismatchOrForce_Reuploads()
    {
        var plan = ReleaseUploadPlan.Create(MakeVersionDir(), "p");
        var target = new FakeTarget();
        target.Remote["p/bundles/0000.cfb"] = 1; // wrong size
        await ReleaseUploadPlan.ExecuteAsync(plan, target, false, ct: TestContext.Current.CancellationToken);
        Assert.Contains("p/bundles/0000.cfb", target.Uploaded);

        target.Uploaded.Clear();
        await ReleaseUploadPlan.ExecuteAsync(plan, target, force: true, ct: TestContext.Current.CancellationToken);
        Assert.Equal(plan.Count, target.Uploaded.Count);
    }

    [Fact]
    public async Task PublishChannelJson_UsesNoCache()
    {
        var target = new FakeTarget();
        await ReleaseUploadPlan.PublishChannelJsonAsync(target, "prod/channel.json", "{}", TestContext.Current.CancellationToken);
        Assert.Equal([("prod/channel.json", "application/json", "no-cache")], target.BytesUploads);
    }

    [Fact]
    public async Task PrepareResume_SameRemoteManifest_ResumesAndSkips()
    {
        var plan = ReleaseUploadPlan.Create(MakeVersionDir(), "p");
        var target = new FakeTarget();
        await ReleaseUploadPlan.ExecuteAsync(plan, target, false, ct: TestContext.Current.CancellationToken);
        target.RemoteBytes["p/manifest.json.zst"] = File.ReadAllBytes(plan[^1].LocalPath);
        target.Uploaded.Clear();

        var prepared = await ReleaseUploadPlan.PrepareResumeAsync(plan, target, false, TestContext.Current.CancellationToken);
        await ReleaseUploadPlan.ExecuteAsync(prepared, target, false, ct: TestContext.Current.CancellationToken);

        Assert.Equal(["p/manifest.json.zst"], target.Uploaded);
    }

    [Fact]
    public async Task PrepareResume_DifferentRemoteManifest_ThrowsUnlessForce()
    {
        var plan = ReleaseUploadPlan.Create(MakeVersionDir(), "p");
        var target = new FakeTarget();
        target.RemoteBytes["p/manifest.json.zst"] = [1, 2, 3];

        var ex = await Assert.ThrowsAsync<VersionConflictException>(() => ReleaseUploadPlan.PrepareResumeAsync(plan, target, false, TestContext.Current.CancellationToken));
        Assert.Contains("new version", ex.Message);
        Assert.Empty(target.Uploaded);

        Assert.Same(plan, await ReleaseUploadPlan.PrepareResumeAsync(plan, target, force: true, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task PrepareResume_AbsentRemoteManifest_ReuploadsEveryObject()
    {
        // Equal-size objects left by an aborted upload may belong to a different build: nothing is size-skipped.
        var plan = ReleaseUploadPlan.Create(MakeVersionDir(), "p");
        var target = new FakeTarget();
        foreach (var i in plan) target.Remote[i.RemotePath] = new FileInfo(i.LocalPath).Length;

        var prepared = await ReleaseUploadPlan.PrepareResumeAsync(plan, target, false, TestContext.Current.CancellationToken);
        await ReleaseUploadPlan.ExecuteAsync(prepared, target, false, ct: TestContext.Current.CancellationToken);

        Assert.All(prepared, i => Assert.False(i.SkipIfSameSize));
        Assert.Equal(plan.Select(i => i.RemotePath), target.Uploaded);
    }
}
