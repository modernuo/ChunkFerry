using System.Collections;

namespace PatchSync.SDK.Staging;

/// <summary>
/// The slots of an interrupted run whose staged bytes were re-hashed and found correct. The planner sources those
/// slots as <c>Staged</c> and neither copies nor fetches them again. Built by the staging area on open (T4).
/// </summary>
internal sealed class StagingSnapshot
{
    private readonly IReadOnlyDictionary<int, BitArray> _verifiedSlots;

    public static StagingSnapshot Empty { get; } = new(new Dictionary<int, BitArray>());

    /// <param name="verifiedSlots">File index → bit per slot; a set bit means the slot's bytes in the <c>.part</c> file are verified.</param>
    public StagingSnapshot(IReadOnlyDictionary<int, BitArray> verifiedSlots)
    {
        ArgumentNullException.ThrowIfNull(verifiedSlots);
        _verifiedSlots = verifiedSlots;
    }

    /// <summary>Total length of the verified slots, as measured by whoever built the snapshot (informational).</summary>
    public long VerifiedBytes { get; init; }

    public bool IsSlotVerified(int fileIndex, int slotIndex) =>
        _verifiedSlots.TryGetValue(fileIndex, out var bits)
        && (uint)slotIndex < (uint)bits.Length
        && bits[slotIndex];
}
