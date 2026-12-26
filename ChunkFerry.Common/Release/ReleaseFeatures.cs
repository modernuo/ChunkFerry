namespace ChunkFerry.Common.Release;

/// <summary>
/// The features a release can require of a client (<see cref="ReleaseManifest.Requires"/> and <c>current.requires</c> in
/// <c>channel.json</c>). A client refuses a release that requires a feature it does not know.
/// </summary>
public static class ReleaseFeatures
{
    /// <summary>The most features one release can require.</summary>
    public const int MaxCount = 32;

    /// <summary>The longest feature name, in characters.</summary>
    public const int MaxNameLength = 64;

    // None yet. A feature is added here by the version that implements it; its name and meaning never change afterwards.
    private static readonly HashSet<string> Supported = new(StringComparer.Ordinal);

    /// <summary>
    /// Whether <paramref name="features"/> is a well-formed list: at most <see cref="MaxCount"/> different names of 1 to
    /// <see cref="MaxNameLength"/> characters out of <c>a-z 0-9 . -</c>. Null (requires nothing) is valid.
    /// </summary>
    public static bool IsValid(IReadOnlyList<string?>? features)
    {
        if (features is null) return true;
        if (features.Count > MaxCount) return false;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in features)
        {
            if (string.IsNullOrEmpty(name) || name.Length > MaxNameLength || !seen.Add(name)) return false;
            foreach (var ch in name)
                if (!(ch is >= 'a' and <= 'z' or >= '0' and <= '9' or '.' or '-')) return false;
        }
        return true;
    }

    /// <summary>The names in <paramref name="features"/> this version does not know; empty when it can read the release.</summary>
    public static IReadOnlyList<string> Missing(IReadOnlyList<string>? features) =>
        features is null ? [] : [.. features.Where(f => !Supported.Contains(f))];
}

/// <summary>
/// The release was made for a newer version of ChunkFerry than this client has: it requires features this client does not
/// know, or uses a newer release format. The release is not damaged. Update the launcher; the installed game is unchanged.
/// </summary>
public sealed class ClientTooOldException : Exception
{
    /// <param name="version">The release's version.</param>
    /// <param name="missingFeatures">The required features this client does not know; empty for a newer release format.</param>
    public ClientTooOldException(string version, IReadOnlyList<string> missingFeatures)
        : base(missingFeatures.Count > 0
            ? $"Version {version} needs a newer launcher: this one does not support {string.Join(", ", missingFeatures)}."
            : $"Version {version} needs a newer launcher: it uses a newer release format.")
    {
        Version = version;
        MissingFeatures = missingFeatures;
    }

    /// <summary>The release's version.</summary>
    public string Version { get; }

    /// <summary>The required features this client does not know; empty when the release uses a newer format.</summary>
    public IReadOnlyList<string> MissingFeatures { get; }
}
