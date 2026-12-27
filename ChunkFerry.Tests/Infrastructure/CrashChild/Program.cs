using System.Diagnostics;
using ChunkFerry.Common.Release;
using ChunkFerry.SDK.Engine;
using ChunkFerry.SDK.Fetch;
using ChunkFerry.SDK.Release;
using ChunkFerry.SDK.Storage;

// Usage: ChunkFerry.Tests.CrashChild <cdnBaseUrl> <installRoot> <version> <failAtChunkDeliveredHit>
// Patches installRoot to version and kills its own process at the given ChunkDelivered hit.
if (args.Length != 4)
{
    Console.Error.WriteLine("usage: <cdnBaseUrl> <installRoot> <version> <failAtHit>");
    return 2;
}

using var storage = new HttpStorageProvider(new Uri(args[0]), supportsMultiRange: true);
var version = args[2];
var release = await ManifestLoader.LoadAsync(storage, ReleaseLayout.VersionPrefix(version), version,
    UnsignedManifestVerifier.Instance, CancellationToken.None);
var engine = new PatchEngine(storage, new PatchEngineOptions
{
    MaxConcurrency = 1,
    Fetch = new ChunkFetcherOptions { MaxConcurrentRequests = 1 },
    FreeSpaceProbe = _ => long.MaxValue,
    FaultHook = new KillAt(FaultPoints.ChunkDelivered, int.Parse(args[3])),
    StagingCheckpointBytes = 1, // checkpoint after every chunk, so the kill leaves verified slots behind
});
await engine.PatchAsync(args[1], release, null, CancellationToken.None);
Console.WriteLine("COMPLETED");
return 0;

internal sealed class KillAt(string point, int hit) : IPatchFaultHook
{
    private int _hits;

    public void At(string p)
    {
        if (p != point || Interlocked.Increment(ref _hits) != hit) return;
        Console.WriteLine($"KILLED {p} {hit}");
        Console.Out.Flush();
        // Not FailFast: Windows Error Reporting can then hold the process for a minute on a busy machine.
        Process.GetCurrentProcess().Kill();
        Thread.Sleep(Timeout.Infinite);
    }
}
