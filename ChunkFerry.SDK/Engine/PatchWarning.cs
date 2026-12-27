namespace ChunkFerry.SDK.Engine;

/// <summary>
/// A non-fatal problem for a single manifest path (empty when it concerns no single path). <paramref name="Code"/> is a
/// stable machine-readable identifier (<see cref="PatchWarningCodes"/>, or a fetch warning's code) when there is one.
/// </summary>
public sealed record PatchWarning(string Path, string Message, string? Code = null);

/// <summary>Stable <see cref="PatchWarning.Code"/> values.</summary>
public static class PatchWarningCodes
{
    /// <summary>A <c>Delete</c> entry names a directory; directories are never deleted, so it was skipped.</summary>
    public const string DeleteTargetIsDirectory = "delete-target-is-directory";

    /// <summary>A pending commit's move or delete runs through a symlink or junction, so it was skipped.</summary>
    public const string LinkInPath = "link-in-path";

    /// <summary>
    /// An <c>UpdateIfNotModified</c> file differs from the release and neither the install state nor the manifest has a
    /// base hash for it, so whether the player edited it is unknown: it was kept.
    /// </summary>
    public const string NoBaseHash = "no-base-hash";

    /// <summary>
    /// The release no longer has this file, but it differs from what was installed, so it was kept as the player's. Later
    /// updates leave it alone.
    /// </summary>
    public const string DroppedFileKept = "dropped-file-kept";

    /// <summary>A <c>CreateOnly</c> or <c>UpdateIfNotModified</c> file was created or edited while the update ran, or
    /// between an interrupted commit and the run that finished it, so it was kept.</summary>
    public const string ChangedDuringUpdate = "changed-during-update";

    /// <summary>
    /// The release uses a format plugin this client has not registered: its files were indexed as plain files, so
    /// fewer local bytes are reused, but the patch is still exact. Emitted once per format id, with an empty path.
    /// </summary>
    public const string FormatNotRegistered = "format-not-registered";

    /// <summary>
    /// A format plugin failed (threw, or returned chunks that do not tile the file) on a local file: the file was indexed
    /// as a plain file instead. Only delta efficiency is lost.
    /// </summary>
    public const string FormatPluginFailed = "format-plugin-failed";
}
