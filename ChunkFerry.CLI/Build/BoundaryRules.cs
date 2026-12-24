using ChunkFerry.CLI.Workspace;
using ChunkFerry.Common.Release;
using ChunkFerry.SDK.Release;

namespace ChunkFerry.CLI.Build;

/// <summary>
/// Where the owner says the pieces of a file start: an <c>{asset}.boundaries</c> file beside the asset, else the first
/// matching rule of <c>defaults.boundaries</c>.
/// </summary>
internal sealed class BoundaryRules
{
    private readonly string _input;
    private readonly List<(GlobPattern Pattern, int RecordSize, long HeaderSize)> _rules = [];

    /// <exception cref="WorkspaceException">A rule is invalid (the message names it).</exception>
    public BoundaryRules(string inputPath, IReadOnlyList<BoundaryRuleConfig>? rules)
    {
        _input = Path.GetFullPath(inputPath);
        foreach (var (rule, i) in (rules ?? []).Select((r, i) => (r, i)))
        {
            if (rule?.Pattern is null) throw new WorkspaceException($"Invalid defaults.boundaries: rule {i} has no pattern.");
            if (rule.RecordSize < 1) throw new WorkspaceException($"Invalid defaults.boundaries: rule {i} needs a recordSize of at least 1.");
            if (rule.HeaderSize < 0) throw new WorkspaceException($"Invalid defaults.boundaries: rule {i} has a negative headerSize.");
            if (!GlobPattern.TryParse(rule.Pattern, out var pattern, out var problem))
                throw new WorkspaceException($"Invalid defaults.boundaries: rule {i}: {problem}");
            _rules.Add((pattern!, rule.RecordSize, rule.HeaderSize));
        }
        Sidecars = Directory.EnumerateFiles(_input, "*" + ContentBoundaries.FileExtension, SearchOption.AllDirectories)
            .Where(f => File.Exists(f[..^ContentBoundaries.FileExtension.Length])).ToList();
    }

    /// <summary>The boundary files that belong to an asset; they are for the build only.</summary>
    public IReadOnlyList<string> Sidecars { get; }

    /// <summary>For <see cref="ReleaseBuildOptions.Boundaries"/>; null when nothing names a boundary.</summary>
    public Func<string, long, IReadOnlyList<long>?>? Lookup => Sidecars.Count == 0 && _rules.Count == 0 ? null : Find;

    private IReadOnlyList<long>? Find(string path, long size)
    {
        var sidecar = Path.Combine(_input, path.Replace('/', Path.DirectorySeparatorChar)) + ContentBoundaries.FileExtension;
        if (File.Exists(sidecar)) return ContentBoundaries.ReadFile(sidecar);
        foreach (var (pattern, record, header) in _rules)
            if (pattern.IsMatch(path))
                return ContentBoundaries.FixedSize(size, record, header);
        return null;
    }
}
