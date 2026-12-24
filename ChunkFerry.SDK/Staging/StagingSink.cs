using ChunkFerry.SDK.Fetch;
using ChunkFerry.SDK.Planning;
using FaultPoints = ChunkFerry.SDK.Engine.FaultPoints;

namespace ChunkFerry.SDK.Staging;

/// <summary>
/// Writes each fetched (already SHA-256-verified) chunk to every slot that needs it
/// (<see cref="PatchPlan.RemotePlacements"/>), so a chunk is downloaded once and nothing is cached in memory.
/// Thread-safe; every write completes before <see cref="OnChunkAsync"/> returns. Never retries: a write failure
/// (e.g. disk full) propagates and aborts the fetch, and the staging area keeps what was checkpointed.
/// </summary>
internal sealed class StagingSink(StagingArea area, PatchPlan plan) : IChunkSink
{
    private readonly StagingArea _area = area ?? throw new ArgumentNullException(nameof(area));
    private readonly PatchPlan _plan = plan ?? throw new ArgumentNullException(nameof(plan));

    public async ValueTask OnChunkAsync(int chunkIndex, ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        if (!_plan.RemotePlacements.TryGetValue(chunkIndex, out var placements))
            throw new InvalidOperationException($"Chunk {chunkIndex} was delivered but the plan does not fetch it.");

        foreach (var p in placements)
            await _area.WriteSlotAsync(p.FileIndex, p.SlotIndex, p.TargetOffset, data, ct).ConfigureAwait(false);

        _area.Hook?.At(FaultPoints.ChunkDelivered);
        await _area.MaybeCheckpointAsync(ct).ConfigureAwait(false);
    }
}
