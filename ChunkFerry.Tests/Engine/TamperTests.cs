using ChunkFerry.Common.Release;
using ChunkFerry.SDK.Client;
using ChunkFerry.SDK.Engine;
using ChunkFerry.SDK.Install;
using ChunkFerry.Tests.Infrastructure;

namespace ChunkFerry.Tests.Engine;

/// <summary>Tampered CDN chunks and files are never committed.</summary>
public sealed class TamperTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task CorruptBundleByte_PatchFails_NoFileTouched_NoJournal()
    {
        using var s = await EngineScenario.CreateAsync();
        await s.InstallV1Async();
        // Flip one byte inside the frame of a chunk the patch must download (the first chunk of new.bin).
        var chunk = s.R2.Chunks.Chunks[s.R2.Chunks.GetFileChunks(s.FileIndex(s.R2, "new.bin"))[0]];
        var bundle = Path.Combine(s.Fx.VersionDirectory(EngineScenario.V2), ReleaseLayout.BundlePath(chunk.Bundle));
        var bytes = File.ReadAllBytes(bundle);
        bytes[chunk.Offset + chunk.CompressedLength / 2] ^= 0xFF;
        File.WriteAllBytes(bundle, bytes);

        var ex = await Assert.ThrowsAsync<PatchDownloadException>(() =>
            s.Engine().PatchAsync(s.Install, s.R2, null, CancellationToken.None));

        Assert.Equal(1, ex.UndeliveredChunks);
        Assert.True(ex.InnerException is ChunkIntegrityException or InvalidDataException, ex.InnerException?.GetType().Name);
        s.AssertTree(s.V1Files);
        Assert.False(File.Exists(InstallLayout.JournalPath(s.Install)));
        Assert.Equal(EngineScenario.V1, (await InstallState.LoadAsync(s.Install, CancellationToken.None)).State.Version);
    }

    [Fact]
    public async Task ChunkTableTampered_RejectedBeforeAnyBundleRequest()
    {
        using var s = await EngineScenario.CreateAsync();
        var table = Path.Combine(s.Fx.VersionDirectory(EngineScenario.V2), ReleaseLayout.ChunkTableFileName);
        var bytes = File.ReadAllBytes(table);
        bytes[^1] ^= 0xFF;
        File.WriteAllBytes(table, bytes);
        var tablePath = ReleaseFixture.Prefix(EngineScenario.V2) + ReleaseLayout.ChunkTableFileName;
        int TableRequests() => s.Fx.Cdn.Requests.Count(r => r.Path == tablePath);
        var before = TableRequests();
        var client = new ChunkFerryClient(s.Fx.Storage, // not disposed: the fixture owns the storage
            new PatchClientOptions { RequireSignature = false, Retry = EngineScenario.NoDelayRetry });

        await Assert.ThrowsAsync<InvalidReleaseException>(() => client.GetReleaseAsync(EngineScenario.V2, ct: Ct));

        Assert.Equal(0, s.BundleRequests(EngineScenario.V2));
        // Not transient: loaded once, not retried.
        Assert.Equal(before + 1, TableRequests());
    }
}
