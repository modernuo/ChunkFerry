using ChunkFerry.Common.Chunking;
using ChunkFerry.Common.Manifest;
using ChunkFerry.Common.Release;
using ChunkFerry.SDK.Formats;
using ChunkFerry.SDK.Release;
using ChunkFerry.SDK.Storage;

namespace ChunkFerry.Tests.Infrastructure;

/// <summary>
/// Builds releases from a <see cref="TestTrees"/> source into a temp CDN root under
/// <c>versions/{version}/</c> and serves them through <see cref="FakeCdn"/> + <see cref="HttpStorageProvider"/>.
/// </summary>
public sealed class ReleaseFixture : IDisposable
{
    public static readonly ChunkingOptions SmallChunks = new() { MinSize = 256, AverageSize = 512, MaxSize = 1024 };

    private readonly HttpClient _client;

    public ReleaseFixture(CdnRangeMode mode = CdnRangeMode.MultiRange)
    {
        Tree = new TestTrees();
        CdnRoot = Path.Combine(Tree.Root, "cdn");
        Directory.CreateDirectory(CdnRoot);
        Cdn = new FakeCdn(CdnRoot, mode);
        _client = new HttpClient(new FakeCdnHandler(Cdn)) { BaseAddress = new Uri("http://cdn.test/") };
        Storage = new HttpStorageProvider(_client, supportsMultiRange: mode != CdnRangeMode.SingleRange);
    }

    public TestTrees Tree { get; }
    public string CdnRoot { get; }
    public FakeCdn Cdn { get; }
    public HttpStorageProvider Storage { get; }

    public string VersionDirectory(string version) => Path.Combine(CdnRoot, "versions", version);

    public static string Prefix(string version) => ReleaseLayout.VersionPrefix(version);

    /// <summary>Builds the current source tree as <paramref name="version"/> into the CDN root.</summary>
    public Task<ReleaseBuildResult> BuildAsync(string version = "1.0.0", int compressionLevel = 3, ChunkingOptions? chunking = null,
        IReadOnlyList<(string Pattern, UpdateStrategy Strategy)>? strategyOverrides = null,
        ManagedSet? managed = null, ReleaseManifest? previous = null, FormatRegistry? formats = null) =>
        new ReleaseBuilder(new FastCDCChunker(), formats).BuildAsync(
            Tree.Source, VersionDirectory(version), version,
            new ReleaseBuildOptions
            {
                Chunking = chunking ?? SmallChunks,
                CompressionLevel = compressionLevel,
                BuildDate = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc),
                ExcludePatterns = [],
                StrategyOverrides = strategyOverrides ?? [],
                Managed = managed ?? ManagedSet.Exact,
                PreviousManifest = previous,
            },
            null, CancellationToken.None);

    public void Dispose()
    {
        Storage.Dispose();
        _client.Dispose();
        Tree.Dispose();
    }
}
