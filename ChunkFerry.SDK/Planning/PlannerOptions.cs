using ChunkFerry.SDK.Fetch;

namespace ChunkFerry.SDK.Planning;

/// <summary>Planner configuration.</summary>
internal sealed class PlannerOptions
{
    /// <summary>
    /// Range planning for the remote fetch. Set <see cref="FetchPlannerOptions.MultiRange"/> from the storage
    /// provider's <c>SupportsMultiRange</c> so scan numbers match what the patch will request.
    /// </summary>
    public FetchPlannerOptions Fetch { get; init; } = new();

    /// <summary>
    /// Stage an existing <c>UpdateIfNotModified</c> file that differs from both the release and its base (the player
    /// edited it, or its base is unknown) instead of keeping it. Repair with <c>RestoreModified</c> only: a patch never
    /// overwrites a locally modified file, and <see cref="ChunkFerry.SDK.Engine.PatchEngine"/> ignores this value in its configured options.
    /// </summary>
    public bool RestoreLocallyModified { get; init; }
}
