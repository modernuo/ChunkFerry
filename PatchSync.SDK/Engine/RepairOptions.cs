namespace PatchSync.SDK.Engine;

/// <summary>Options of a repair (<see cref="Client.PatchSyncClient.RepairAsync"/>).</summary>
public sealed class RepairOptions
{
    /// <summary>
    /// Also overwrite <c>UpdateIfNotModified</c> files the player edited, including those whose base hash is unknown
    /// (default false: they are kept and listed in <see cref="RepairResult.Kept"/>). Existing <c>CreateOnly</c> files
    /// are always kept; to reset one, delete it and repair.
    /// </summary>
    public bool RestoreModified { get; init; }
}

/// <summary>Outcome of a successful repair (failures throw, as for a patch).</summary>
/// <param name="Patch">The executed run, as a patch reports it.</param>
/// <param name="FilesVerified">Listed files (every strategy but <c>Delete</c>) that were checked: present ones by a
/// full re-hash, missing ones counted without a hash (there is nothing to hash).</param>
/// <param name="Repaired">Paths the repair planned to restore (missing or differing); these are planned actions, and
/// <see cref="Patch"/> holds the counts of what actually ran.</param>
/// <param name="Kept">Paths that differ but were kept as the player's (<c>CreateOnly</c>, edited
/// <c>UpdateIfNotModified</c>).</param>
/// <param name="Deleted">Paths planned for deletion (planned, like <see cref="Repaired"/>; present <c>Delete</c> entries, and previously managed files in the
/// way of a restored path).</param>
public sealed record RepairResult(
    PatchResult Patch,
    int FilesVerified,
    IReadOnlyList<string> Repaired,
    IReadOnlyList<string> Kept,
    IReadOnlyList<string> Deleted);
