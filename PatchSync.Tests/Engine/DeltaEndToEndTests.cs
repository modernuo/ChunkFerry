using PatchSync.SDK.Install;
using PatchSync.Tests.Infrastructure;

namespace PatchSync.Tests.Engine;

/// <summary>Release criteria 1 and 6: a v1 → v2 delta patch reproduces v2 exactly and downloads less than a fresh install.</summary>
public sealed class DeltaEndToEndTests
{
    [Theory]
    [InlineData(CdnRangeMode.SingleRange)]
    [InlineData(CdnRangeMode.MultiRange)]
    public async Task PatchV1ToV2_ProducesExactTree(CdnRangeMode mode)
    {
        using var s = await EngineScenario.CreateAsync(mode);
        await s.InstallV1Async();
        s.AssertTree(s.V1Files);

        var engine = s.Engine();
        var freshWire = (await engine.PlanOnlyAsync(Path.Combine(s.Fx.Tree.Root, "empty"), s.R2, null, CancellationToken.None)).WireBytes;
        var result = await engine.PatchAsync(s.Install, s.R2, null, CancellationToken.None);

        s.AssertTree(s.V2Files);
        Assert.True(result.Success);
        Assert.Equal(s.BundleBytes(EngineScenario.V2), result.Summary.WireBytes);
        Assert.Equal(result.Summary.WireBytes, result.BytesDownloaded);
        Assert.True(result.BytesDownloaded < freshWire, $"delta {result.BytesDownloaded} >= fresh {freshWire}");
        Assert.True(result.BytesFromLocal > 0);
        Assert.Equal(2, result.FilesDeleted); // orig.bin, old.bin

        // The rename is served entirely from the local copy of orig.bin (D3, criterion 6).
        var renamed = s.R2.Chunks.GetFileChunks(s.FileIndex(s.R2, EngineScenario.RenamedPath)).ToArray();
        Assert.Empty(renamed.Intersect(result.FetchedChunks));

        var (state, warning) = await InstallState.LoadAsync(s.Install, CancellationToken.None);
        Assert.Null(warning);
        Assert.Equal(EngineScenario.V2, state.Version);
        Assert.Equal(s.R2.ManifestSha256, state.ManifestSha256);
        Assert.Equal(s.V2Files.Keys.Order(StringComparer.Ordinal), state.ManagedFiles.Order(StringComparer.Ordinal));
        Assert.False(File.Exists(InstallLayout.JournalPath(s.Install)));
        Assert.False(Directory.Exists(InstallLayout.StagingDir(s.Install)));
    }
}
