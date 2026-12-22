using PatchSync.Common.Manifest;

namespace PatchSync.Common.Release;

/// <summary>
/// Evaluates the managed set (D7). Exact mode: the listed paths (OrdinalIgnoreCase). Rules mode: the rules in order,
/// the last matching rule decides (<c>include</c> = managed, <c>exclude</c> = unmanaged), no match = unmanaged.
/// <see cref="Create(ManagedSet, IEnumerable{string})"/> validates the set (it comes from an untrusted manifest) and
/// throws <see cref="InvalidReleaseException"/> on any violation.
/// </summary>
public sealed class ManagedScope
{
    /// <summary>
    /// Most rules a manifest may carry. Real rule sets are a handful of lines (vanilla UO needs about five); 256 keeps
    /// the per-path cost (rules x the bounded glob DP) small when every file of a large install is checked.
    /// </summary>
    public const int MaxRules = 256;

    private readonly HashSet<string>? _listed;
    private readonly ManagedRule[] _rules;
    private readonly GlobPattern[] _globs;

    public ManagedMode Mode { get; }

    private ManagedScope(ManagedMode mode, HashSet<string>? listed, ManagedRule[] rules, GlobPattern[] globs)
    {
        Mode = mode;
        _listed = listed;
        _rules = rules;
        _globs = globs;
    }

    public static ManagedScope Create(ReleaseManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        if (manifest.Files is null) throw new InvalidReleaseException("Manifest files is missing.");
        return Create(manifest.Managed, manifest.Files.Select(f => f?.Path!));
    }

    public static ManagedScope Create(ManagedSet set, IEnumerable<string> listedPaths)
    {
        if (set is null) throw new InvalidReleaseException("Manifest managed is null.");
        if (!Enum.IsDefined(set.Mode)) throw new InvalidReleaseException("managed.mode is undefined.");
        if (set.Rules is null) throw new InvalidReleaseException("managed.rules is missing.");

        if (set.Mode == ManagedMode.Exact)
        {
            if (set.Rules.Count != 0)
                throw new InvalidReleaseException("managed.mode 'exact' must not have rules.");
            ArgumentNullException.ThrowIfNull(listedPaths);
            var listed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var path in listedPaths)
                if (path is not null) listed.Add(path);
            return new ManagedScope(ManagedMode.Exact, listed, [], []);
        }

        // Bound the count before allocating anything per rule.
        if (set.Rules.Count > MaxRules)
            throw new InvalidReleaseException($"managed.rules has {set.Rules.Count} rules; at most {MaxRules} are allowed.");

        var rules = new ManagedRule[set.Rules.Count];
        var globs = new GlobPattern[rules.Length];
        var hasInclude = false;
        for (var i = 0; i < rules.Length; i++)
        {
            var rule = set.Rules[i] ?? throw new InvalidReleaseException($"managed rule {i} is null.");
            if (!Enum.IsDefined(rule.Kind)) throw new InvalidReleaseException($"managed rule {i} has an undefined kind.");
            if (rule.Pattern is null) throw new InvalidReleaseException($"managed rule {i} has no pattern.");
            if (rule.Strategy is { } strategy)
            {
                if (rule.Kind == ManagedRuleKind.Exclude)
                    throw new InvalidReleaseException($"managed rule {i} is an exclude rule and must not carry a strategy.");
                if (!Enum.IsDefined(strategy))
                    throw new InvalidReleaseException($"managed rule {i} has an undefined strategy.");
                if (strategy == UpdateStrategy.Delete)
                    throw new InvalidReleaseException($"managed rule {i} must not use the Delete strategy.");
            }
            if (!GlobPattern.TryParse(rule.Pattern, out var glob, out var error))
                throw new InvalidReleaseException($"managed rule {i}: {error}.");
            rules[i] = rule;
            globs[i] = glob!;
            hasInclude |= rule.Kind == ManagedRuleKind.Include;
        }
        if (!hasInclude)
            throw new InvalidReleaseException("managed.mode 'rules' needs at least one include rule.");
        return new ManagedScope(ManagedMode.Rules, null, rules, globs);
    }

    /// <summary>Whether <paramref name="relativePath"/> (a ManifestPath-valid path) is in the managed set.</summary>
    public bool Contains(string relativePath)
    {
        ArgumentNullException.ThrowIfNull(relativePath);
        return _listed is not null
            ? _listed.Contains(relativePath)
            : DecidingRule(relativePath)?.Kind == ManagedRuleKind.Include;
    }

    /// <summary>The last rule matching <paramref name="relativePath"/>; null if none matches, and always null in exact mode.</summary>
    public ManagedRule? DecidingRule(string relativePath)
    {
        ArgumentNullException.ThrowIfNull(relativePath);
        for (var i = _rules.Length - 1; i >= 0; i--)
            if (_globs[i].IsMatch(relativePath)) return _rules[i];
        return null;
    }
}
