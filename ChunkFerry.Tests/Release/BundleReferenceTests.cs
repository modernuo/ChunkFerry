using ChunkFerry.Common.Release;
using ChunkFerry.SDK.Release;
using ChunkFerry.Tests.Engine;
using ChunkFerry.Tests.Infrastructure;

namespace ChunkFerry.Tests.Release;

/// <summary>
/// Reading a release that takes chunks from an earlier release's bundles. The 1.0 builder never writes one; 1.0
/// clients must read it, so a later publisher can stop uploading unchanged chunks again.
/// </summary>
public sealed class BundleReferenceTests
{
    private static readonly string Sha = new('a', 64);

    private static ReleaseManifest Manifest(params BundleRef[] bundles) => new()
    {
        SchemaVersion = 1,
        Version = "2.0.0",
        BuildDate = DateTime.UnixEpoch,
        Chunking = new ChunkingParameters("fastcdc-v1", 16384, 65536, 262144, 2),
        ChunkTable = new ChunkTableRef(ReleaseLayout.ChunkTableFileName, 100, Sha, 0, 200),
        Bundles = bundles,
        Files = [],
        Managed = ManagedSet.Exact,
    };

    [Fact]
    public void Validate_OwnAndEarlierBundles_InAnyOrder_AreAccepted() =>
        ReleaseValidator.Validate(Manifest(
            new BundleRef("bundles/0003.cfb", 10, "1.0.0"), new BundleRef("bundles/0000.cfb", 10),
            new BundleRef("bundles/0000.cfb", 10, "1.0.0"), new BundleRef("bundles/0001.cfb", 10),
            new BundleRef("bundles/0003.cfb", 10, "1.1.0")));

    [Theory]
    [InlineData("bundles/0000.cfb", "../1.0.0")]
    [InlineData("bundles/0000.cfb", "..")]
    [InlineData("bundles/0000.cfb", "a/b")]
    [InlineData("bundles/0000.cfb", "")]
    [InlineData("bundles/0000.cfb", "2.0.0")] // its own version must be written as null
    [InlineData("bundles/../0000.cfb", "1.0.0")]
    [InlineData("bundles/0.cfb", "1.0.0")]
    [InlineData("bundles/00000.cfb", "1.0.0")]
    [InlineData("bundles/-001.cfb", "1.0.0")]
    [InlineData("manifest.json.zst", "1.0.0")]
    [InlineData("bundles/0001.cfb", null)] // own bundles are numbered from 0
    public void Validate_BadReference_IsRejected(string path, string? version) =>
        Assert.Throws<InvalidReleaseException>(() => ReleaseValidator.Validate(Manifest(new BundleRef(path, 10, version))));

    [Fact]
    public void Validate_SameBundleTwice_IsRejected() =>
        Assert.Throws<InvalidReleaseException>(() => ReleaseValidator.Validate(Manifest(
            new BundleRef("bundles/0000.cfb", 10, "1.0.0"), new BundleRef("bundles/0000.cfb", 10, "1.0.0"))));

    /// <summary>Points every chunk 2.0.0 shares with 1.0.0 at 1.0.0's bundles and rewrites the published 2.0.0.</summary>
    private static LoadedRelease ShareChunks(EngineScenario s, out int shared)
    {
        var old = s.R1.Chunks.Chunks.ToDictionary(c => c.Hash);
        var own = s.R2.Manifest.Bundles.Count;
        var records = s.R2.Chunks.Chunks
            .Select(c => old.TryGetValue(c.Hash, out var o) ? o with { Bundle = own + o.Bundle } : c).ToArray();
        shared = records.Count(r => r.Bundle >= own);
        var files = Enumerable.Range(0, s.R2.Chunks.FileCount).Select(i => s.R2.Chunks.GetFileChunks(i).ToArray()).ToArray();
        var (table, pin) = ReleaseMetadata.EncodeChunkTable(records, files);
        var manifest = s.R2.Manifest with
        {
            ChunkTable = pin,
            Bundles = [.. s.R2.Manifest.Bundles, .. s.R1.Manifest.Bundles.Select(b => b with { Version = EngineScenario.V1 })],
        };
        var dir = s.Fx.VersionDirectory(EngineScenario.V2);
        File.WriteAllBytes(Path.Combine(dir, ReleaseLayout.ChunkTableFileName), table);
        File.WriteAllBytes(Path.Combine(dir, ReleaseLayout.ManifestFileName), ReleaseMetadata.EncodeManifest(manifest));
        return s.LoadAsync(EngineScenario.V2).GetAwaiter().GetResult();
    }

    [Theory]
    [InlineData(CdnRangeMode.MultiRange)]
    [InlineData(CdnRangeMode.SingleRange)]
    public async Task FreshInstall_FetchesSharedChunksFromTheEarlierRelease(CdnRangeMode mode)
    {
        using var s = await EngineScenario.CreateAsync(mode);
        var release = ShareChunks(s, out var shared);
        Assert.True(shared > 0);
        var before = s.Fx.Cdn.Requests.Count;

        await s.Engine().PatchAsync(s.Install, release, null, CancellationToken.None);

        File.WriteAllBytes(Path.Combine(s.Install, "user.cfg"), EngineScenario.UserCfg); // AssertTree expects the player's file
        s.AssertTree(s.V2Files);
        var paths = s.Fx.Cdn.Requests.Skip(before).Select(r => r.Path).ToList();
        Assert.Contains("versions/1.0.0/bundles/0000.cfb", paths);
        Assert.Contains("versions/2.0.0/bundles/0000.cfb", paths);
    }

    [Fact]
    public async Task Load_CustomPrefix_WithEarlierBundles_IsRejected()
    {
        using var s = await EngineScenario.CreateAsync();
        ShareChunks(s, out _);
        var custom = Path.Combine(s.Fx.CdnRoot, "mirror");
        foreach (var name in new[] { ReleaseLayout.ManifestFileName, ReleaseLayout.ChunkTableFileName })
        {
            Directory.CreateDirectory(custom);
            File.Copy(Path.Combine(s.Fx.VersionDirectory(EngineScenario.V2), name), Path.Combine(custom, name));
        }

        // Earlier releases are found next to this one, which a folder not named after the version cannot promise.
        var ex = await Assert.ThrowsAsync<InvalidReleaseException>(() => ManifestLoader.LoadAsync(
            s.Fx.Storage, "mirror/", EngineScenario.V2, UnsignedManifestVerifier.Instance, CancellationToken.None));
        Assert.Contains("versions/2.0.0/", ex.Message);
    }
}
