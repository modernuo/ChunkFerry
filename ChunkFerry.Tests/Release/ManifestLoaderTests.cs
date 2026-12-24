using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using ChunkFerry.Common.Release;
using ChunkFerry.SDK.Release;
using ChunkFerry.Tests.Infrastructure;

namespace ChunkFerry.Tests.Release;

public sealed class ManifestLoaderTests : IDisposable
{
    private readonly ReleaseFixture _fx = new();

    public void Dispose() => _fx.Dispose();

    private sealed class RecordingVerifier(Exception? toThrow = null) : IManifestVerifier
    {
        public byte[]? Seen;
        public ValueTask VerifyAsync(ManifestVerificationContext context, CancellationToken ct)
        {
            Seen = context.ManifestBytes.ToArray();
            if (toThrow is not null) throw toThrow;
            return ValueTask.CompletedTask;
        }
    }

    private Task<LoadedRelease> Load(string v = "1.0.0", IManifestVerifier? verifier = null) =>
        ManifestLoader.LoadAsync(_fx.Storage, ReleaseFixture.Prefix(v), v, verifier ?? UnsignedManifestVerifier.Instance, CancellationToken.None);

    private async Task BuildSample(string v = "1.0.0", int seed = 1)
    {
        _fx.Tree.Add("a.bin", TestTrees.Random(5000, seed));
        _fx.Tree.Add("b/c.bin", TestTrees.Random(3000, seed + 100));
        await _fx.BuildAsync(v);
    }

    [Fact]
    public async Task Load_ReturnsValidatedRelease()
    {
        await BuildSample();
        var r = await Load();
        Assert.Equal("versions/1.0.0/", r.VersionPrefix);
        Assert.Equal(2, r.Manifest.Files.Count);
        Assert.Equal(2, r.Chunks.FileCount);
        var raw = File.ReadAllBytes(Path.Combine(_fx.VersionDirectory("1.0.0"), "manifest.json.zst"));
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(raw)), r.ManifestSha256);
        Assert.Equal(["versions/1.0.0/manifest.json.zst", "versions/1.0.0/chunks.bin.zst"], _fx.Cdn.Requests.Select(x => x.Path));
    }

    [Fact]
    public async Task Load_CallsVerifierWithExactRawBytes_BeforeParsing()
    {
        await BuildSample();
        var verifier = new RecordingVerifier(new ManifestVerificationException("bad signature"));
        await Assert.ThrowsAsync<ManifestVerificationException>(() => Load(verifier: verifier));
        Assert.Equal(File.ReadAllBytes(Path.Combine(_fx.VersionDirectory("1.0.0"), "manifest.json.zst")), verifier.Seen);
        Assert.DoesNotContain(_fx.Cdn.Requests, r => r.Path.EndsWith("chunks.bin.zst"));
    }

    [Fact]
    public async Task Load_VerifierRunsBeforeJsonParsing()
    {
        await BuildSample();
        var path = Path.Combine(_fx.VersionDirectory("1.0.0"), "manifest.json.zst");
        ManifestFile.WriteJson(path, "{ not json");
        var verifier = new RecordingVerifier(new ManifestVerificationException("no"));
        await Assert.ThrowsAsync<ManifestVerificationException>(() => Load(verifier: verifier));
        Assert.NotNull(verifier.Seen);
        await Assert.ThrowsAsync<InvalidReleaseException>(() => Load());
    }

    [Fact]
    public async Task Load_RejectsSchemaVersion3()
    {
        await BuildSample();
        var path = Path.Combine(_fx.VersionDirectory("1.0.0"), "manifest.json.zst");
        var node = JsonNode.Parse(ManifestFile.ReadJson(path))!;
        node["schemaVersion"] = 3;
        ManifestFile.WriteJson(path, node.ToJsonString());
        var ex = await Assert.ThrowsAsync<InvalidReleaseException>(() => Load());
        Assert.Contains("schemaVersion", ex.Message);
        Assert.DoesNotContain(_fx.Cdn.Requests, r => r.Path.EndsWith("chunks.bin.zst"));
    }

    [Fact]
    public async Task Load_RejectsUnknownStrategy_NamingTheField()
    {
        await BuildSample();
        var path = Path.Combine(_fx.VersionDirectory("1.0.0"), "manifest.json.zst");
        var node = JsonNode.Parse(ManifestFile.ReadJson(path))!;
        node["files"]![0]!["strategy"] = "Frobnicate";
        ManifestFile.WriteJson(path, node.ToJsonString());
        var ex = await Assert.ThrowsAsync<InvalidReleaseException>(() => Load());
        Assert.StartsWith("manifest.json.zst is not valid", ex.Message);
        Assert.Contains("$.files[0].strategy", ex.Message);
        Assert.DoesNotContain(_fx.Cdn.Requests, r => r.Path.EndsWith("chunks.bin.zst"));
    }

    [Fact]
    public async Task Load_RejectsStaleChunkTable()
    {
        await BuildSample("1.0.0", seed: 1);
        // Same version re-published with different content; the CDN still serves the old chunks.bin.zst.
        var oldTable = File.ReadAllBytes(Path.Combine(_fx.VersionDirectory("1.0.0"), "chunks.bin.zst"));
        Directory.Delete(_fx.VersionDirectory("1.0.0"), true);
        File.Delete(Path.Combine(_fx.Tree.Source, "a.bin"));
        _fx.Tree.Add("a.bin", TestTrees.Random(9000, 77));
        await _fx.BuildAsync("1.0.0");
        File.WriteAllBytes(Path.Combine(_fx.VersionDirectory("1.0.0"), "chunks.bin.zst"), oldTable);

        var ex = await Assert.ThrowsAsync<InvalidReleaseException>(() => Load());
        Assert.Contains("chunks.bin.zst does not match manifest (stale CDN cache?)", ex.Message);
    }

    [Fact]
    public async Task Load_RejectsSameSizeTamperedChunkTable()
    {
        await BuildSample();
        var path = Path.Combine(_fx.VersionDirectory("1.0.0"), "chunks.bin.zst");
        var bytes = File.ReadAllBytes(path);
        bytes[^1] ^= 1;
        File.WriteAllBytes(path, bytes);
        var ex = await Assert.ThrowsAsync<InvalidReleaseException>(() => Load());
        Assert.Contains("stale", ex.Message);
    }

    [Fact]
    public async Task Load_RejectsOversizeChunkTable_WithoutReadingItAll()
    {
        await BuildSample();
        var path = Path.Combine(_fx.VersionDirectory("1.0.0"), "chunks.bin.zst");
        var bytes = File.ReadAllBytes(path);
        File.WriteAllBytes(path, [.. bytes, .. new byte[100_000]]);
        var ex = await Assert.ThrowsAsync<InvalidReleaseException>(() => Load());
        Assert.Contains("stale", ex.Message);
    }

    [Fact]
    public async Task Load_RejectsOversizeManifest()
    {
        var dir = _fx.VersionDirectory("9.9.9");
        Directory.CreateDirectory(dir);
        await using (var f = File.Create(Path.Combine(dir, "manifest.json.zst")))
            f.SetLength(ManifestLoader.MaxManifestSize + 1);
        var ex = await Assert.ThrowsAsync<InvalidReleaseException>(() => Load("9.9.9"));
        Assert.Contains("64", ex.Message.Replace("67108864", "64"));
        Assert.DoesNotContain(_fx.Cdn.Requests, r => r.Path.EndsWith("chunks.bin.zst"));
    }

    [Fact]
    public async Task Load_MalformedJson_IsInvalidRelease()
    {
        var dir = _fx.VersionDirectory("2.0.0");
        Directory.CreateDirectory(dir);
        ManifestFile.WriteJson(Path.Combine(dir, "manifest.json.zst"), "{ nope");
        await Assert.ThrowsAsync<InvalidReleaseException>(() => Load("2.0.0"));
    }

    [Fact]
    public async Task Load_MissingManifest_Throws404()
    {
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => Load("0.0.0"));
        Assert.Equal(HttpStatusCode.NotFound, ex.StatusCode);
    }

    [Fact]
    public async Task Load_RejectsContentEncodedManifest()
    {
        await BuildSample();
        _fx.Cdn.Faults = (_, _) => new CdnFault.ContentEncodingGzip();
        await Assert.ThrowsAsync<InvalidDataException>(() => Load());
    }

    [Fact]
    public async Task Load_OldManifestServedUnderNewerVersionPath_IsRejected()
    {
        await BuildSample("1.0.0");
        // A stale cache (or an attacker replaying a signed old release) serves 1.0.0's files under versions/1.1.0/.
        CopyDirectory(_fx.VersionDirectory("1.0.0"), _fx.VersionDirectory("1.1.0"));

        var ex = await Assert.ThrowsAsync<InvalidReleaseException>(() =>
            ManifestLoader.LoadAsync(_fx.Storage, ReleaseFixture.Prefix("1.1.0"), "1.1.0", UnsignedManifestVerifier.Instance, CancellationToken.None));
        Assert.Contains("'1.0.0'", ex.Message);
        Assert.Contains("'1.1.0'", ex.Message);
        Assert.DoesNotContain(_fx.Cdn.Requests, r => r.Path.EndsWith("chunks.bin.zst"));
    }

    [Theory]
    [InlineData("versions/1.0.0/", "")]
    [InlineData("versions/1.0.0/", "../1.0.0")]
    [InlineData("versions/1.0.0/", "a/b")]
    [InlineData("versions/1.0.0/", "..")]
    [InlineData("../versions/1.0.0/", "1.0.0")]
    [InlineData("/versions/1.0.0/", "1.0.0")]
    [InlineData("versions/../1.0.0/", "1.0.0")]
    public async Task Load_InvalidVersionOrPrefix_IsRejectedBeforeAnyRequest(string prefix, string version)
    {
        await BuildSample();
        await Assert.ThrowsAsync<ArgumentException>(() =>
            ManifestLoader.LoadAsync(_fx.Storage, prefix, version, UnsignedManifestVerifier.Instance, CancellationToken.None));
        Assert.Empty(_fx.Cdn.Requests);
    }

    public enum ContentLengthLie { Absent, Smaller, Larger }

    [Theory]
    [InlineData(ContentLengthLie.Absent)]
    [InlineData(ContentLengthLie.Smaller)]
    [InlineData(ContentLengthLie.Larger)]
    public async Task Load_IgnoresContentLength_ResultDependsOnBodyBytesOnly(ContentLengthLie lie)
    {
        await BuildSample();
        var expected = await Load();

        using var client = new HttpClient(new LyingHandler(_fx.CdnRoot, lie)) { BaseAddress = new Uri("http://cdn.test/") };
        using var storage = new ChunkFerry.SDK.Storage.HttpStorageProvider(client);
        var r = await ManifestLoader.LoadAsync(storage, ReleaseFixture.Prefix("1.0.0"), "1.0.0", UnsignedManifestVerifier.Instance, CancellationToken.None);

        Assert.Equal(expected.ManifestSha256, r.ManifestSha256);
        Assert.Equal(expected.Chunks.Chunks, r.Chunks.Chunks);
    }

    [Theory]
    [InlineData(ContentLengthLie.Absent)]
    [InlineData(ContentLengthLie.Smaller)]
    [InlineData(ContentLengthLie.Larger)]
    public async Task Load_OversizeBodies_AreRejectedWhateverTheContentLength(ContentLengthLie lie)
    {
        await BuildSample();
        var pin = (await Load()).Manifest.ChunkTable;

        // manifest.json.zst: a body one byte over the cap (never buffered past cap + 1).
        var oversizeManifest = new LyingHandler(_fx.CdnRoot, lie)
        {
            Override = path => path.EndsWith("manifest.json.zst") ? new ZeroStream(ManifestLoader.MaxManifestSize + 1) : null,
        };
        using (var client = new HttpClient(oversizeManifest) { BaseAddress = new Uri("http://cdn.test/") })
        using (var storage = new ChunkFerry.SDK.Storage.HttpStorageProvider(client))
        {
            var ex = await Assert.ThrowsAsync<InvalidReleaseException>(() =>
                ManifestLoader.LoadAsync(storage, ReleaseFixture.Prefix("1.0.0"), "1.0.0", UnsignedManifestVerifier.Instance, CancellationToken.None));
            Assert.Contains("limit", ex.Message);
        }

        // chunks.bin.zst: the pinned bytes plus trailing data.
        var table = File.ReadAllBytes(Path.Combine(_fx.VersionDirectory("1.0.0"), "chunks.bin.zst"));
        var longTable = new LyingHandler(_fx.CdnRoot, lie)
        {
            Override = path => path.EndsWith("chunks.bin.zst") ? new MemoryStream([.. table, .. new byte[4096]]) : null,
        };
        using (var client = new HttpClient(longTable) { BaseAddress = new Uri("http://cdn.test/") })
        using (var storage = new ChunkFerry.SDK.Storage.HttpStorageProvider(client))
        {
            var ex = await Assert.ThrowsAsync<InvalidReleaseException>(() =>
                ManifestLoader.LoadAsync(storage, ReleaseFixture.Prefix("1.0.0"), "1.0.0", UnsignedManifestVerifier.Instance, CancellationToken.None));
            Assert.Contains("stale", ex.Message);
        }
        Assert.Equal(table.Length, pin.Size);
    }

    private static void CopyDirectory(string from, string to)
    {
        foreach (var file in Directory.GetFiles(from, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(to, Path.GetRelativePath(from, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }
    }

    /// <summary>Serves files from a directory with a Content-Length that is absent, too small or too large.</summary>
    private sealed class LyingHandler(string root, ContentLengthLie lie) : HttpMessageHandler
    {
        public Func<string, Stream?>? Override { get; init; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = Uri.UnescapeDataString(request.RequestUri!.AbsolutePath).TrimStart('/');
            var body = Override?.Invoke(path) ?? new MemoryStream(File.ReadAllBytes(Path.Combine(root, path)));
            long actual = body.Length;
            var content = new StreamContent(new UnseekableStream(body));
            content.Headers.ContentLength = lie switch
            {
                ContentLengthLie.Absent => null,
                ContentLengthLie.Smaller => Math.Max(0, actual / 2),
                _ => actual + 1000,
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content, RequestMessage = request });
        }
    }

    /// <summary>Hides Length so HttpClient cannot infer a Content-Length.</summary>
    private sealed class UnseekableStream(Stream inner) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing) { if (disposing) inner.Dispose(); base.Dispose(disposing); }
    }

    /// <summary>A body of <paramref name="length"/> spaces that is never materialized.</summary>
    private sealed class ZeroStream(long length) : Stream
    {
        private long _position;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position { get => _position; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count)
        {
            var n = (int)Math.Min(count, length - _position);
            buffer.AsSpan(offset, n).Fill((byte)' ');
            _position += n;
            return n;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
