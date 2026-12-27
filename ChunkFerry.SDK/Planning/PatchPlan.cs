using ChunkFerry.Common.Release;
using ChunkFerry.SDK.Engine;
using ChunkFerry.SDK.Fetch;
using ChunkFerry.SDK.Index;
using ChunkFerry.SDK.Release;

namespace ChunkFerry.SDK.Planning;

/// <summary>Where a slot's bytes come from, in priority order.</summary>
internal enum SlotSource : byte
{
    /// <summary>Already in the <c>.part</c> file and verified by the staging snapshot.</summary>
    Staged,
    /// <summary>Copied from a local file of the index (re-hashed while copying).</summary>
    Local,
    /// <summary>Fetched from the CDN.</summary>
    Remote,
}

/// <summary>One chunk-list entry of a staged file. <paramref name="Local"/> is meaningful only for <see cref="SlotSource.Local"/>.</summary>
internal readonly record struct Slot(int ChunkIndex, long TargetOffset, int Length, SlotSource Source, LocalChunkRef Local);

/// <summary>The slots that assemble one staged file, one per entry of its chunk list.</summary>
internal sealed class FilePlan
{
    public required int FileIndex { get; init; }
    public required ReleaseFile File { get; init; }
    public required Slot[] Slots { get; init; }
}

/// <summary>Where a delivered remote chunk is written: slot <paramref name="SlotIndex"/> of file <paramref name="FileIndex"/>.</summary>
internal readonly record struct Placement(int FileIndex, int SlotIndex, long TargetOffset);

public enum FileDecision
{
    /// <summary>Nothing to do: the file already matches, or a Delete target is absent or is the player's own file.</summary>
    UpToDate,
    Stage,
    Delete,
    SkipCreateOnly,
    SkipLocallyModified,
}

/// <summary>
/// The full plan for one patch: staged files with their slots, deletes, and the deduplicated remote fetch.
/// Immutable; <see cref="PatchPlanner.Replan"/> and <see cref="PatchPlanner.RefetchFile"/> return new plans.
/// </summary>
internal sealed record PatchPlan
{
    public required LoadedRelease Release { get; init; }
    public required IReadOnlyList<FilePlan> Staged { get; init; }
    public required IReadOnlyList<string> Deletes { get; init; }

    /// <summary>Chunk index → every slot that needs it. Each chunk is downloaded once and written to all of them.</summary>
    public required IReadOnlyDictionary<int, Placement[]> RemotePlacements { get; init; }

    /// <summary>The requests for <see cref="RemotePlacements"/>' keys; <see cref="FetchPlan.Options"/> is the options it was planned with.</summary>
    public required FetchPlan Fetch { get; init; }

    /// <summary>Manifest path → decision, for every file of the release, and for each file of the installed release that this one no longer lists and that is deleted or kept because the player changed it.</summary>
    public required IReadOnlyDictionary<string, FileDecision> Decisions { get; init; }

    public required PlanSummary Summary { get; init; }

    /// <summary>Non-fatal planning notes (e.g. <see cref="PatchWarningCodes.NoBaseHash"/>: a file kept because its
    /// provenance is unknown).</summary>
    public IReadOnlyList<PatchWarning> Warnings { get; init; } = [];

    // For reporting only. During commit, old names must stay separate until the new names are installed.
    public PatchPlan WithOldNameDeletes(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0) return this;
        var decisions = new Dictionary<string, FileDecision>(Decisions, StringComparer.Ordinal);
        foreach (var path in paths) decisions[path] = FileDecision.Delete;
        return this with
        {
            Deletes = [.. Deletes, .. paths],
            Decisions = decisions,
            Summary = Summary with { FilesToDelete = Deletes.Count + paths.Count },
        };
    }
}

/// <summary>
/// What a patch will do and cost. <paramref name="WireBytes"/>/<paramref name="RequestCount"/> are for the host mode
/// the plan was made with. <paramref name="StagingBytesRequired"/> is Σ staged file sizes (an upper bound; the
/// disk preflight subtracts bytes already allocated and adds its margin).
/// </summary>
public sealed record PlanSummary(
    int FilesUpToDate,
    int FilesToUpdate,
    int FilesToDelete,
    int FilesSkipped,
    long BytesFromLocal,
    long BytesAlreadyStaged,
    int ChunksToFetch,
    long CompressedBytesToFetch,
    long WireBytes,
    int RequestCount,
    long StagingBytesRequired);
