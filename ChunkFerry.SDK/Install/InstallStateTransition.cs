using ChunkFerry.Common.Manifest;
using ChunkFerry.SDK.Planning;
using ChunkFerry.SDK.Release;

namespace ChunkFerry.SDK.Install;

/// <summary>
/// The install state a commit records. It is written into the commit journal and saved by the
/// journal replay after every move and delete, so a base hash is never on disk before the bytes it describes are.
/// </summary>
internal static class InstallStateTransition
{
    /// <summary>
    /// The state after <paramref name="release"/> is committed with <paramref name="decisions"/>:
    /// <list type="bullet">
    /// <item><see cref="InstallState.ManagedFiles"/> = the release's listed non-<c>Delete</c> paths.</item>
    /// <item><see cref="InstallState.OriginalHashes"/>[p] = the release's SHA-256 for <see cref="FileDecision.UpToDate"/>
    /// and <see cref="FileDecision.Stage"/> (bytes the engine verified against it); for
    /// <see cref="FileDecision.SkipLocallyModified"/> and <see cref="FileDecision.SkipCreateOnly"/> the previous value
    /// is kept (absent stays absent). Unlisted, undecided and <c>Delete</c> paths have none.</item>
    /// <item><see cref="InstallState.Version"/> and <see cref="InstallState.ManifestSha256"/> come from the release.</item>
    /// <item><see cref="InstallState.ChannelId"/> and <see cref="InstallState.ChannelSequence"/> come from the release
    /// when it was loaded from <c>channel.json</c>; a release loaded by version keeps the previous values, so repairing
    /// the installed release by version does not lose the replay guard's high-water mark.</item>
    /// </list>
    /// </summary>
    public static InstallState Next(InstallState previous, LoadedRelease release,
        IReadOnlyDictionary<string, FileDecision> decisions, DateTime nowUtc)
    {
        ArgumentNullException.ThrowIfNull(previous);
        ArgumentNullException.ThrowIfNull(release);
        ArgumentNullException.ThrowIfNull(decisions);

        var managed = new List<string>();
        var hashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in release.Manifest.Files)
        {
            if (file.Strategy == UpdateStrategy.Delete) continue;
            managed.Add(file.Path);
            if (!decisions.TryGetValue(file.Path, out var decision)) continue; // undecided: no base
            switch (decision)
            {
                case FileDecision.Stage or FileDecision.UpToDate:
                    hashes[file.Path] = file.Sha256;
                    break;
                case FileDecision.SkipLocallyModified or FileDecision.SkipCreateOnly
                    when previous.OriginalHashes.TryGetValue(file.Path, out var kept):
                    hashes[file.Path] = kept;
                    break;
            }
        }

        return new InstallState
        {
            Version = release.Manifest.Version,
            ManifestSha256 = release.ManifestSha256,
            UpdatedUtc = nowUtc,
            ChannelId = release.ChannelSequence is null ? previous.ChannelId : release.ChannelId,
            ChannelSequence = release.ChannelSequence ?? previous.ChannelSequence,
            OtherChannels = OtherChannels(previous, release),
            ManagedFiles = managed,
            OriginalHashes = hashes,
        };
    }

    private static IReadOnlyDictionary<string, long>? OtherChannels(InstallState previous, LoadedRelease release)
    {
        if (release.ChannelSequence is null || previous.ChannelSequence is not { } sequence
            || string.Equals(release.ChannelId, previous.ChannelId, StringComparison.Ordinal))
            return previous.OtherChannels;
        var others = (previous.OtherChannels ?? new Dictionary<string, long>())
            .Where(c => c.Key != release.ChannelId && c.Key != previous.ChannelId).ToList();
        others.Add(new(previous.ChannelId!, sequence));
        return others.TakeLast(InstallState.MaxOtherChannels).ToDictionary(StringComparer.Ordinal);
    }
}
