using PatchSync.Common.Release;
using PatchSync.SDK.Fetch;
using PatchSync.SDK.Index;
using PatchSync.SDK.Release;
using PatchSync.SDK.Staging;

namespace PatchSync.SDK.Planning;

/// <summary>Inputs a file strategy may consult. Strategies must be pure (no I/O).</summary>
internal sealed record PlanContext(LoadedRelease Release, LocalChunkIndex Local, StagingSnapshot Staged);

/// <summary>Plans the slots of one staged file. Selected per <see cref="ReleaseFile.Format"/> (the P6 container hook).</summary>
internal interface IFilePlanStrategy
{
    FilePlan Plan(int fileIndex, ReleaseFile file, PlanContext context);
}

/// <summary>
/// Default strategy: one slot per entry of the file's chunk list, sourced
/// <see cref="SlotSource.Staged"/> (snapshot verified) &gt; <see cref="SlotSource.Local"/> (in the index) &gt; <see cref="SlotSource.Remote"/>.
/// </summary>
internal sealed class ChunkListFilePlanStrategy : IFilePlanStrategy
{
    public static ChunkListFilePlanStrategy Instance { get; } = new();

    public FilePlan Plan(int fileIndex, ReleaseFile file, PlanContext context)
    {
        ArgumentNullException.ThrowIfNull(file);
        ArgumentNullException.ThrowIfNull(context);
        var records = context.Release.Chunks.Chunks;
        var refs = context.Release.Chunks.GetFileChunks(fileIndex);
        var slots = new Slot[refs.Length];
        long offset = 0;
        for (int i = 0; i < refs.Length; i++)
        {
            var chunkIndex = refs[i];
            var record = records[chunkIndex];
            if (context.Staged.IsSlotVerified(fileIndex, i))
                slots[i] = new Slot(chunkIndex, offset, record.Length, SlotSource.Staged, default);
            else if (context.Local.TryFind(record.Hash, out var local) && local.Length == record.Length)
                slots[i] = new Slot(chunkIndex, offset, record.Length, SlotSource.Local, local);
            else
                slots[i] = new Slot(chunkIndex, offset, record.Length, SlotSource.Remote, default);
            offset += record.Length;
        }
        if (offset != file.Size)
            throw new InvalidReleaseException($"Chunk list of '{file.Path}' covers {offset} bytes, but the file is {file.Size} bytes.");
        return new FilePlan { FileIndex = fileIndex, File = file, Slots = slots };
    }
}

/// <summary>Planner configuration.</summary>
internal sealed class PlannerOptions
{
    /// <summary>
    /// Range planning for the remote fetch. Set <see cref="FetchPlannerOptions.MultiRange"/> from the storage
    /// provider's <c>SupportsMultiRange</c> so scan numbers match what the patch will request.
    /// </summary>
    public FetchPlannerOptions Fetch { get; init; } = new();

    /// <summary>Strategy per <see cref="ReleaseFile.Format"/>. An absent or unknown format uses <see cref="ChunkListFilePlanStrategy"/>.</summary>
    public IReadOnlyDictionary<string, IFilePlanStrategy> FormatStrategies { get; init; } =
        new Dictionary<string, IFilePlanStrategy>(StringComparer.Ordinal);

    /// <summary>
    /// Stage an existing <c>UpdateIfNotModified</c> file that differs from both the release and its base (the player
    /// edited it, or its base is unknown) instead of keeping it. Repair with <c>RestoreModified</c> only: a patch never
    /// overwrites a locally modified file, and <see cref="PatchSync.SDK.Engine.PatchEngine"/> ignores this value in its configured options.
    /// </summary>
    public bool RestoreLocallyModified { get; init; }
}
