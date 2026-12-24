using ChunkFerry.CLI.Publishing;
using ChunkFerry.CLI.Storage;
using ChunkFerry.SDK.Fetch;
using ChunkFerry.SDK.Release;
using ChunkFerry.SDK.Storage;
using ChunkFerry.Tests.Infrastructure;

namespace ChunkFerry.CLI.Tests;

/// <summary>
/// publish → upload target → CDN → client: what <see cref="ReleaseUploadPlan"/> uploads is exactly what a client
/// needs to load and fetch the release, and nothing else.
/// </summary>
public sealed class PublishRoundTripTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "chunkferry_roundtrip_" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    /// <summary>An upload target backed by a directory, which the fake CDN then serves.</summary>
    private sealed class DirectoryTarget(string root) : IUploadTarget
    {
        public List<string> Keys { get; } = [];

        private string Full(string remotePath) => Path.Combine(root, remotePath.Replace('/', Path.DirectorySeparatorChar));

        public Task<(long Size, string ETag)?> StatAsync(string remotePath, CancellationToken ct) =>
            Task.FromResult<(long, string)?>(File.Exists(Full(remotePath)) ? (new FileInfo(Full(remotePath)).Length, "etag") : null);

        public Task UploadAsync(UploadItem item, IProgress<UploadProgress>? progress, CancellationToken ct)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Full(item.RemotePath))!);
            File.Copy(item.LocalPath, Full(item.RemotePath), overwrite: true);
            Keys.Add(item.RemotePath);
            return Task.CompletedTask;
        }

        public Task<byte[]?> ReadAsync(string remotePath, long maxBytes, CancellationToken ct) =>
            Task.FromResult(File.Exists(Full(remotePath)) ? File.ReadAllBytes(Full(remotePath)) : null);

        public Task UploadBytesAsync(string remotePath, byte[] data, string contentType, string cacheControl, CancellationToken ct)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Full(remotePath))!);
            File.WriteAllBytes(Full(remotePath), data);
            Keys.Add(remotePath);
            return Task.CompletedTask;
        }
    }

    private sealed class DictionarySink : IChunkSink
    {
        public readonly Dictionary<int, byte[]> Chunks = new();

        public ValueTask OnChunkAsync(int chunkIndex, ReadOnlyMemory<byte> data, CancellationToken ct)
        {
            lock (Chunks) Chunks.Add(chunkIndex, data.ToArray());
            return ValueTask.CompletedTask;
        }
    }

    [Fact]
    public async Task Publish_ThenClientLoadsAndFetches_ReproducesTree()
    {
        var files = new (string Path, byte[] Data)[]
        {
            ("a.bin", ReleaseTestHelper.Random(400_000, 1)),
            ("data/b.bin", ReleaseTestHelper.Random(150_000, 2)),
            ("data/copy.bin", ReleaseTestHelper.Random(150_000, 2)),
            ("empty.txt", []),
        };
        var ws = await ReleaseTestHelper.InitWorkspaceAsync(Path.Combine(_root, "ws"), "prod");
        var input = ReleaseTestHelper.WriteTree(Path.Combine(_root, "in"), files);
        await ReleaseTestHelper.BuildAsync(ws, "prod", "1.0", input);

        // Publish: validate, resume check, upload in order.
        var cdnRoot = Path.Combine(_root, "cdn");
        var target = new DirectoryTarget(cdnRoot);
        var plan = await ReleaseUploadPlan.CreateValidatedAsync(ws.GetVersionPath("prod", "1.0"), "prod/versions/1.0", TestContext.Current.CancellationToken);
        plan = await ReleaseUploadPlan.PrepareResumeAsync(plan, target, force: false, TestContext.Current.CancellationToken);
        await ReleaseUploadPlan.ExecuteAsync(plan, target, force: false, ct: TestContext.Current.CancellationToken);

        Assert.Equal(plan.Select(i => i.RemotePath), target.Keys);
        var onCdn = Directory.GetFiles(cdnRoot, "*", SearchOption.AllDirectories)
            .Select(p => Path.GetRelativePath(cdnRoot, p).Replace('\\', '/')).Order(StringComparer.Ordinal);
        Assert.Equal(target.Keys.Order(StringComparer.Ordinal), onCdn);

        // Client side: only what was uploaded is reachable.
        var cdn = new FakeCdn(cdnRoot, CdnRangeMode.MultiRange);
        using var client = new HttpClient(new FakeCdnHandler(cdn)) { BaseAddress = new Uri("http://cdn.test/") };
        using var storage = new HttpStorageProvider(client, supportsMultiRange: true);
        var release = await ManifestLoader.LoadAsync(storage, "prod/versions/1.0/", "1.0", UnsignedManifestVerifier.Instance, CancellationToken.None);

        var fetchPlan = BundleRangePlanner.Plan(release, Enumerable.Range(0, release.Chunks.Chunks.Count),
            new FetchPlannerOptions { MultiRange = true });
        var sink = new DictionarySink();
        var result = await new ChunkFetcher(storage).FetchAsync(release, fetchPlan, sink, CancellationToken.None);
        Assert.Empty(result.Undelivered);
        Assert.Equal(release.Chunks.Chunks.Count, result.Delivered.Count);

        Assert.Equal(files.Select(f => f.Path).Order(StringComparer.Ordinal),
            release.Manifest.Files.Select(f => f.Path).Order(StringComparer.Ordinal));
        for (var f = 0; f < release.Manifest.Files.Count; f++)
        {
            var rebuilt = release.Chunks.GetFileChunks(f).ToArray().SelectMany(c => sink.Chunks[c]).ToArray();
            Assert.Equal(files.Single(x => x.Path == release.Manifest.Files[f].Path).Data, rebuilt);
        }
        Assert.All(cdn.Requests, r => Assert.StartsWith("prod/versions/1.0/", r.Path));
    }
}
