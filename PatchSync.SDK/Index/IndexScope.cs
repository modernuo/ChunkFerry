using PatchSync.Common.Manifest;
using PatchSync.Common.Release;
using PatchSync.SDK.Install;

namespace PatchSync.SDK.Index;

/// <summary>
/// A file to index. <paramref name="FormatId"/> is the format its chunk list must follow (null = plain). With
/// <paramref name="DetectFormat"/>, the format is instead detected from the file's first
/// <see cref="Formats.FormatRegistry.HeadLength"/> bytes by the registered plugins (P6 decision i).
/// </summary>
internal readonly record struct IndexSource(string Path, string? FormatId, bool DetectFormat);

/// <summary>The single place that decides which install files may be read to build the local chunk index (D3, D7).</summary>
internal static class IndexScope
{
    /// <summary>
    /// Plan decision (d): every path the release lists, <c>Delete</c> tombstones included (so renamed content is
    /// reused and present tombstoned files are found), plus the previous install's managed files that are still in
    /// <paramref name="scope"/>. A file the owner has since excluded belongs to the player and is never opened again.
    /// Paths are deduplicated case-insensitively (the listed spelling wins), re-validated by <see cref="ManifestPath"/>
    /// and sorted ordinally. Existence is checked by the index, which also refuses links (<see cref="InstallPathGuard"/>).
    /// <para>
    /// Each path carries how it is chunked (P6 decision i, F8): a listed non-<c>Delete</c> path uses its manifest
    /// <see cref="ReleaseFile.Format"/>, so it is cut exactly as the release cut it. A <c>Delete</c> tombstone (whose
    /// manifest format is always null) and a previously managed path the release no longer lists detect their format
    /// from their head, so units that moved out of them can still be reused.
    /// </para>
    /// </summary>
    public static IReadOnlyList<IndexSource> ComputeSources(ReleaseManifest release, ManagedScope scope, InstallState state)
    {
        ArgumentNullException.ThrowIfNull(release);
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(state);
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var sources = new List<IndexSource>();
        foreach (var f in release.Files)
        {
            if (!ManifestPath.IsValid(f.Path, out _) || !set.Add(f.Path)) continue;
            sources.Add(f.Strategy == UpdateStrategy.Delete
                ? new IndexSource(f.Path, null, DetectFormat: true)
                : new IndexSource(f.Path, f.Format, DetectFormat: false));
        }
        foreach (var p in state.ManagedFiles)
            if (ManifestPath.IsValid(p, out _) && scope.Contains(p) && set.Add(p))
                sources.Add(new IndexSource(p, null, DetectFormat: true));
        sources.Sort((a, b) => StringComparer.Ordinal.Compare(a.Path, b.Path));
        return sources;
    }
}
