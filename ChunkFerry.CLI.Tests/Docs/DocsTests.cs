using System.Reflection;
using System.Text.RegularExpressions;
using ChunkFerry.CLI.Commands;
using ChunkFerry.CLI.Services;
using ChunkFerry.CLI.Tests.Commands;
using ChunkFerry.SDK.Client;

namespace ChunkFerry.CLI.Tests.Docs;

/// <summary>
/// The docs under <c>docs/</c>, contributor pages in <c>docs/contributing/</c> included: the required pages exist, relative links resolve, every <c>chunkferry
/// &lt;command&gt;</c> named is on the command surface (so the docs never name a command that does not exist), and every exit code
/// has a troubleshooting entry. The SDK guide's patch-flow block is the sample's marked region, and the guide names
/// every public <see cref="ChunkFerryClient"/> method. The release checklist has a row for every release criterion of
/// docs/contributing/design.md and names only tests (and scripts) that exist; the CHANGELOG has a section for the current version.
/// </summary>
public sealed partial class DocsTests
{
    private static readonly string[] RequiredDocs =
    [
        "README.md",
        "quickstart.md",
        "hosting-cloudflare-r2.md",
        "hosting-aws-s3-cloudfront.md",
        "hosting-bunny.md",
        "signing-and-keys.md",
        "troubleshooting.md",
        "cli-reference.md",
        "sdk-integration.md",
        "packaging-game-files.md",
        "preparing-assets.md",
        "release-format.md",
        "format-plugins.md",
        "game-updates.md",
        "contributing/README.md",
        "contributing/architecture.md",
        "contributing/design.md",
        "contributing/testing.md",
        "contributing/benchmarks.md",
        "contributing/release-checklist.md",
    ];

    /// <summary>A markdown link or image target: <c>](target)</c>, optionally with a <c>#fragment</c>.</summary>
    [GeneratedRegex(@"\]\((?<target>[^)\s]+)\)")]
    private static partial Regex LinkTarget();

    /// <summary><c>chunkferry &lt;word&gt;</c> where the word starts with a lowercase letter (not an option or a placeholder).</summary>
    [GeneratedRegex(@"\bchunkferry (?<command>[a-z][a-z-]*)")]
    private static partial Regex CommandMention();

    private static string DocsRoot() => Path.Combine(CommandSurfaceTests.RepoRoot(), "docs");

    private static string ContributingRoot() => Path.Combine(DocsRoot(), "contributing");

    /// <summary>Every markdown file under docs/, the root README and the CHANGELOG.</summary>
    private static IEnumerable<string> MarkdownFiles() =>
        Directory.EnumerateFiles(DocsRoot(), "*.md", SearchOption.AllDirectories)
            .Append(Path.Combine(CommandSurfaceTests.RepoRoot(), "README.md"))
            .Append(Path.Combine(CommandSurfaceTests.RepoRoot(), "CHANGELOG.md"));

    /// <summary>The whole file, code blocks included (commands in examples count too).</summary>
    private static string Read(string path) => File.ReadAllText(path).ReplaceLineEndings("\n");

    [Fact]
    public void Docs_RequiredFilesExist()
    {
        foreach (var name in RequiredDocs)
            Assert.True(File.Exists(Path.Combine(DocsRoot(), name)), $"docs/{name} is missing");
        Assert.False(File.Exists(Path.Combine(DocsRoot(), "signing.md")), "docs/signing.md was renamed to signing-and-keys.md");
    }

    /// <summary>An ATX heading line: <c>## text</c>.</summary>
    [GeneratedRegex(@"^#{1,6}\s+(?<text>.+?)\s*#*\s*$")]
    private static partial Regex Heading();

    /// <summary>An inline link inside heading text: <c>[label](target)</c>.</summary>
    [GeneratedRegex(@"\[(?<label>[^\]]*)\]\([^)]*\)")]
    private static partial Regex InlineLink();

    /// <summary>
    /// The anchors GitHub generates for a file's headings (fenced code blocks skipped): lowercase, punctuation other
    /// than <c>-</c> and <c>_</c> removed, spaces to <c>-</c>, and <c>-1</c>, <c>-2</c>, ... for repeats.
    /// </summary>
    internal static HashSet<string> HeadingAnchors(string markdown)
    {
        var anchors = new HashSet<string>(StringComparer.Ordinal);
        var seen = new Dictionary<string, int>(StringComparer.Ordinal);
        var fenced = false;
        foreach (var line in markdown.Split('\n'))
        {
            if (line.TrimStart().StartsWith("```", StringComparison.Ordinal))
            {
                fenced = !fenced;
                continue;
            }
            if (fenced || Heading().Match(line) is not { Success: true } m) continue;

            var text = InlineLink().Replace(m.Groups["text"].Value, l => l.Groups["label"].Value).ToLowerInvariant();
            var slug = string.Concat(text.Where(c => char.IsLetterOrDigit(c) || c is ' ' or '-' or '_')).Replace(' ', '-');
            var count = seen.GetValueOrDefault(slug);
            seen[slug] = count + 1;
            anchors.Add(count == 0 ? slug : $"{slug}-{count}");
        }
        return anchors;
    }

    [Fact]
    public void Docs_HeadingAnchors_FollowGitHubSlugs()
    {
        var anchors = HeadingAnchors("# `chunkferry init`\n## 3. Upload order\n```bash\n# not a heading\n```\n### exit 0: `Success`\n## A\n## A\n");

        Assert.Equal(["chunkferry-init", "3-upload-order", "exit-0-success", "a", "a-1"], anchors);
    }

    [Fact]
    public void Docs_RelativeLinksResolve()
    {
        var broken = new List<string>();
        foreach (var file in MarkdownFiles())
        {
            foreach (Match m in LinkTarget().Matches(Read(file)))
            {
                var target = m.Groups["target"].Value;
                if (target.Contains("://", StringComparison.Ordinal) || target.StartsWith("mailto:", StringComparison.Ordinal))
                    continue;
                var hash = target.IndexOf('#');
                var path = hash < 0 ? target : target[..hash];
                var fragment = hash < 0 ? null : target[(hash + 1)..];
                var resolved = path.Length == 0
                    ? file
                    : Path.GetFullPath(Path.Combine(Path.GetDirectoryName(file)!, path.Replace('/', Path.DirectorySeparatorChar)));
                var where = $"{Path.GetRelativePath(CommandSurfaceTests.RepoRoot(), file)}: {target}";
                if (!File.Exists(resolved) && !Directory.Exists(resolved))
                    broken.Add(where);
                else if (fragment is not null && resolved.EndsWith(".md", StringComparison.OrdinalIgnoreCase)
                         && !HeadingAnchors(Read(resolved)).Contains(fragment))
                    broken.Add($"{where} (no such heading)");
            }
        }

        Assert.Empty(broken);
    }

    [Fact]
    public void Docs_CommandsMentionedAreInD13Surface()
    {
        var surface = CliBuilder.CommandNames.ToHashSet(StringComparer.Ordinal);
        var unknown = new List<string>();
        foreach (var file in MarkdownFiles())
        {
            foreach (Match m in CommandMention().Matches(Read(file)))
            {
                var command = m.Groups["command"].Value;
                if (!surface.Contains(command))
                    unknown.Add($"{Path.GetRelativePath(CommandSurfaceTests.RepoRoot(), file)}: chunkferry {command}");
            }
        }

        Assert.Empty(unknown);
    }

    [Fact]
    public void Docs_ExitCodeTableMatchesCliReference()
    {
        var troubleshooting = Read(Path.Combine(DocsRoot(), "troubleshooting.md"));
        var reference = Read(Path.Combine(DocsRoot(), "cli-reference.md"));

        var headings = troubleshooting.Split('\n').Where(line => line.StartsWith("### exit ", StringComparison.Ordinal)).ToList();
        var constants = typeof(ExitCodes).GetFields(BindingFlags.Public | BindingFlags.Static).Where(f => f.IsLiteral).ToList();
        foreach (var field in constants)
        {
            var entry = $"### exit {field.GetValue(null)}: `{field.Name}`";
            Assert.True(headings.Contains(entry), $"troubleshooting.md has no '{entry}' entry");
            Assert.True(reference.Contains($"| {field.GetValue(null)} | `{field.Name}` |", StringComparison.Ordinal),
                $"cli-reference.md's exit-code table does not list {field.Name}");
        }
        Assert.Equal(constants.Count, headings.Count);

        Assert.Contains("](cli-reference.md#exit-codes)", troubleshooting);
    }

    /// <summary>The comment in sdk-integration.md that the copied patch-flow block follows.</summary>
    private const string PatchFlowMarker = "<!-- patch-flow: samples/MinimalLauncher/Program.cs -->";

    private static string SdkGuide() => Read(Path.Combine(DocsRoot(), "sdk-integration.md"));

    /// <summary>The lines strictly between the sample's <c>docs:begin</c> and <c>docs:end patch-flow</c> marker lines.</summary>
    private static string SamplePatchFlow()
    {
        var lines = Read(Path.Combine(CommandSurfaceTests.RepoRoot(), "samples", "MinimalLauncher", "Program.cs")).Split('\n');
        var begins = Enumerable.Range(0, lines.Length).Where(i => lines[i].Trim() == "// docs:begin patch-flow").ToList();
        var ends = Enumerable.Range(0, lines.Length).Where(i => lines[i].Trim() == "// docs:end patch-flow").ToList();
        Assert.True(begins.Count == 1 && ends.Count == 1,
            $"samples/MinimalLauncher/Program.cs needs exactly one patch-flow region ({begins.Count} begin, {ends.Count} end markers)");
        var (begin, end) = (begins[0], ends[0]);
        Assert.True(end > begin + 1, "samples/MinimalLauncher/Program.cs: the patch-flow region is empty or its markers are reversed");
        return string.Join('\n', lines[(begin + 1)..end]);
    }

    [Fact]
    public void SdkGuide_CodeBlockMatchesSampleMarkers()
    {
        var guide = SdkGuide();
        var marker = guide.IndexOf(PatchFlowMarker, StringComparison.Ordinal);
        Assert.True(marker >= 0, $"sdk-integration.md has no '{PatchFlowMarker}' line");
        Assert.Equal(-1, guide.IndexOf(PatchFlowMarker, marker + PatchFlowMarker.Length, StringComparison.Ordinal));

        const string open = "```csharp\n";
        var fence = guide.IndexOf(open, marker, StringComparison.Ordinal);
        Assert.True(fence >= 0, "no ```csharp block after the patch-flow marker");
        Assert.True(string.IsNullOrWhiteSpace(guide[(marker + PatchFlowMarker.Length)..fence]),
            "the ```csharp block must follow the patch-flow marker directly");
        var start = fence + open.Length;
        var close = guide.IndexOf("\n```", start - 1, StringComparison.Ordinal);
        Assert.True(close >= 0, "the patch-flow block is not closed");
        Assert.True(close >= start, "the patch-flow block is empty: paste the sample's patch-flow region into it");

        Assert.Equal(SamplePatchFlow(), guide[start..close]);
    }

    /// <summary>A numbered release criterion in docs/contributing/design.md: <c>1. **Resumable:** ...</c>.</summary>
    [GeneratedRegex(@"^(?<number>\d+)\. \*\*[^*]+:\*\*", RegexOptions.Multiline)]
    private static partial Regex ReleaseCriterion();

    /// <summary>A backtick-quoted span.</summary>
    [GeneratedRegex(@"`(?<name>[^`]+)`")]
    private static partial Regex Backticked();

    /// <summary>A test class or method name, or <c>Class.Method</c>.</summary>
    [GeneratedRegex(@"^(?<first>[A-Za-z_]\w*)(?:\.(?<second>[A-Za-z_]\w*))?$")]
    private static partial Regex TestName();

    /// <summary>The criterion numbers of docs/contributing/design.md's "Release criteria" section.</summary>
    private static List<string> ReleaseCriteriaNumbers()
    {
        var design = Read(Path.Combine(ContributingRoot(), "design.md"));
        var start = design.IndexOf("\n## Release criteria", StringComparison.Ordinal);
        Assert.True(start >= 0, "docs/contributing/design.md has no '## Release criteria' section");
        var end = design.IndexOf("\n## ", start + 1, StringComparison.Ordinal);
        var section = end < 0 ? design[start..] : design[start..end];
        var numbers = ReleaseCriterion().Matches(section).Select(m => m.Groups["number"].Value).ToList();
        Assert.NotEmpty(numbers);
        return numbers;
    }

    /// <summary>
    /// The rows of the checklist's criteria table: <c>| # | Criterion | Evidence type | Evidence | Status |</c>, one or more
    /// rows per criterion number.
    /// </summary>
    private static List<(string Number, string Kind, string Evidence, string Status)> ChecklistRows()
    {
        var rows = new List<(string, string, string, string)>();
        foreach (var line in Read(Path.Combine(ContributingRoot(), "release-checklist.md")).Split('\n'))
        {
            if (!line.StartsWith("| ", StringComparison.Ordinal)) continue;
            var cells = line.Trim().Trim('|').Split('|').Select(c => c.Trim()).ToArray();
            if (cells.Length != 5 || !cells[0].All(char.IsAsciiDigit) || cells[0].Length == 0) continue;
            rows.Add((cells[0], cells[2], cells[3], cells[4]));
        }
        return rows;
    }

    [Fact]
    public void ReleaseChecklist_HasARowForEveryReleaseCriterion()
    {
        var criteria = ReleaseCriteriaNumbers();
        var rows = ChecklistRows();

        // Every criterion has at least one row, in order, and no row names a criterion that does not exist.
        Assert.Equal(criteria, rows.Select(r => r.Number).Distinct().ToList());
        foreach (var row in rows)
        {
            Assert.True(row.Kind is "automated" or "manual", $"criterion {row.Number}: evidence type '{row.Kind}' is not automated or manual");
            Assert.True(row.Status is "[x]" or "[ ]", $"criterion {row.Number}: status '{row.Status}' is not [x] or [ ]");
        }
    }

    /// <summary>
    /// Each backtick-quoted name in an automated row's evidence is a test class (<c>class Name</c>), a test method
    /// declaration (<c>void Name(</c> or <c>Task Name(</c>) or <c>Class.Method</c> in one file, found under the <c>ChunkFerry.*Tests</c> projects; a quoted
    /// path with <c>/</c> is a repository file. Manual rows are not checked.
    /// </summary>
    [Fact]
    public void ReleaseChecklist_NamedTestsExist()
    {
        var root = CommandSurfaceTests.RepoRoot();
        var sources = Directory.EnumerateDirectories(root, "ChunkFerry.*Tests")
            .SelectMany(dir => Directory.EnumerateFiles(dir, "*.cs", SearchOption.AllDirectories))
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                        && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Select(File.ReadAllText)
            .ToList();
        Assert.NotEmpty(sources);

        var missing = new List<string>();
        foreach (var row in ChecklistRows().Where(r => r.Kind == "automated"))
        {
            var names = Backticked().Matches(row.Evidence).Select(m => m.Groups["name"].Value).ToList();
            Assert.True(names.Count > 0, $"criterion {row.Number}: an automated row names no test");
            foreach (var name in names)
            {
                // A repository path (a script CI runs) must exist.
                if (name.Contains('/'))
                {
                    if (!File.Exists(Path.Combine(root, name.Replace('/', Path.DirectorySeparatorChar))))
                        missing.Add($"criterion {row.Number}: {name}");
                    continue;
                }
                var m = TestName().Match(name);
                Assert.True(m.Success, $"criterion {row.Number}: `{name}` is not a test class or method name");
                var first = m.Groups["first"].Value;
                var found = m.Groups["second"].Success
                    ? sources.Any(s => Regex.IsMatch(s, $@"\bclass {first}\b") && Regex.IsMatch(s, $@"\b(?:void|Task) {m.Groups["second"].Value}\("))
                    : sources.Any(s => Regex.IsMatch(s, $@"\bclass {first}\b|\b(?:void|Task) {first}\("));
                if (!found) missing.Add($"criterion {row.Number}: {name}");
            }
        }

        Assert.Empty(missing);
    }

    [Fact]
    public void Changelog_Has_1_0_0_Section_MatchingVersionPrefix()
    {
        var root = CommandSurfaceTests.RepoRoot();
        var props = File.ReadAllText(Path.Combine(root, "Directory.Build.props"));
        var prefix = Regex.Match(props, @"<VersionPrefix>(?<v>[^<]+)</VersionPrefix>").Groups["v"].Value;
        Assert.Equal("1.0.0", prefix);

        var changelog = Read(Path.Combine(root, "CHANGELOG.md"));
        var lines = changelog.Split('\n');
        var unreleased = Array.FindIndex(lines, l => l.TrimEnd() == "## [Unreleased]");
        var release = Array.FindIndex(lines, l => l.StartsWith($"## [{prefix}]", StringComparison.Ordinal));
        Assert.True(unreleased >= 0, "CHANGELOG.md has no '## [Unreleased]' section");
        Assert.True(release > unreleased, $"CHANGELOG.md needs a '## [{prefix}]' section below '## [Unreleased]'");
        Assert.Single(lines, l => l.StartsWith($"## [{prefix}]", StringComparison.Ordinal));

        var next = Array.FindIndex(lines, release + 1, l => l.StartsWith("## ", StringComparison.Ordinal));
        var body = string.Join('\n', lines[(release + 1)..(next < 0 ? lines.Length : next)]);
        Assert.Contains("### Added", body);
        Assert.Contains($"[{prefix}]: ", changelog);
    }

    [Fact]
    public void SdkGuide_MentionsEveryPublicClientMethodUsed()
    {
        var guide = SdkGuide();
        var names = typeof(ChunkFerryClient)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly)
            .Where(m => !m.IsSpecialName)
            .Select(m => m.Name)
            .Distinct()
            .ToList();
        Assert.NotEmpty(names);

        var missing = names.Where(n => !Regex.IsMatch(guide, $@"\b{Regex.Escape(n)}\b")).ToList();
        Assert.True(missing.Count == 0, $"sdk-integration.md does not mention: {string.Join(", ", missing)}");
    }
}
