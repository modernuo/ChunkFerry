using System.Reflection;
using System.Text.RegularExpressions;
using ChunkFerry.CLI.Services;
using ChunkFerry.CLI.Tests.Commands;
using ChunkFerry.SDK.Engine;
using ChunkFerry.SDK.Fetch;
using ChunkFerry.SDK.Release;

namespace ChunkFerry.CLI.Tests.Docs;

/// <summary>
/// docs/cli-reference.md's "Error and warning codes" tables against the CLI sources, in both directions: every code
/// literal the CLI can emit is documented, and every documented code exists.
/// </summary>
public sealed partial class ErrorCodeDocsTests
{
    [GeneratedRegex(@"^[|] `(?<code>[^`]+)` [|](?<rest>.*)$", RegexOptions.Multiline)]
    private static partial Regex TableRow();

    /// <summary>
    /// Code arguments that pass along a code made elsewhere, never a new one, and where that code is checked:
    /// <c>error.Code</c> (the TUI banner copies a <c>ServiceError</c>, scanned here), <c>n.Code</c> (a signing notice,
    /// scanned here) and <c>w.Code</c> (an SDK build or patch warning, see <see cref="SdkWarnings_AreDocumented"/> and
    /// <see cref="PatchWarnings_AreTheSdkCodes"/>).
    /// </summary>
    private static readonly string[] PassThrough = ["error.Code", "n.Code", "w.Code"];

    private static IEnumerable<string> CliSources()
    {
        var cli = Path.Combine(CommandSurfaceTests.RepoRoot(), "ChunkFerry.CLI");
        return Directory.EnumerateFiles(cli, "*.cs", SearchOption.AllDirectories)
            .Where(file => Path.GetRelativePath(cli, file).Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0]
                is not ("bin" or "obj"))
            .Select(File.ReadAllText);
    }

    private static ErrorCodeScanner SourceCodes() => ErrorCodeScanner.Scan(CliSources());

    /// <summary>The rows of one "### title" table inside the "## Error and warning codes" section: code to the rest of the row.</summary>
    private static Dictionary<string, string> DocumentedCodes(string title)
    {
        var reference = File.ReadAllText(Path.Combine(CommandSurfaceTests.RepoRoot(), "docs", "cli-reference.md")).ReplaceLineEndings("\n");
        var section = reference[reference.IndexOf("\n## Error and warning codes\n", StringComparison.Ordinal)..];
        if (section.IndexOf("\n## ", 1, StringComparison.Ordinal) is var next and > 0) section = section[..next];
        var start = section.IndexOf($"\n### {title}\n", StringComparison.Ordinal);
        Assert.True(start >= 0, $"no '### {title}' table");
        var table = section[(start + 1)..];
        var end = table.IndexOf("\n### ", StringComparison.Ordinal);
        if (end >= 0) table = table[..end];

        var rows = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (Match m in TableRow().Matches(table))
            Assert.True(rows.TryAdd(m.Groups["code"].Value, m.Groups["rest"].Value), $"'{m.Groups["code"].Value}' is listed twice in {title}");
        Assert.NotEmpty(rows);
        return rows;
    }

    private static HashSet<string> Documented() =>
        [.. DocumentedCodes("Errors").Keys, .. DocumentedCodes("Warnings").Keys];

    [Fact]
    public void EveryCodeInTheSources_IsDocumented()
    {
        var scan = SourceCodes();
        var documented = Documented();

        // Guards on the scan itself: a literal, a code chosen by a conditional, and an interpolated operation code.
        Assert.Contains("workspace.corrupt", scan.Codes);
        Assert.Contains("publish.uploadFailed", scan.Codes);
        Assert.Contains("verify.failed", scan.Codes);
        Assert.Equal(string.Join(", ", PassThrough), string.Join(", ", scan.Opaque));
        Assert.Empty(scan.Codes.Where(c => !documented.Contains(c)).ToList());
    }

    [Fact]
    public void EveryDocumentedCode_ExistsInTheSources()
    {
        var codes = SourceCodes().Codes;
        codes.UnionWith(ReleaseBuildWarnings()); // passed through as w.Code

        Assert.Empty(Documented().Where(c => !codes.Contains(c)).Order());
    }

    private static List<string> ReleaseBuildWarnings() =>
        typeof(ReleaseBuildWarningCodes).GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(f => f.IsLiteral).Select(f => (string)f.GetRawConstantValue()!).ToList();

    /// <summary>The SDK's build warnings reach <c>build</c>'s output as they are, so each is a documented warning.</summary>
    [Fact]
    public void SdkWarnings_AreDocumented()
    {
        var codes = ReleaseBuildWarnings();

        Assert.NotEmpty(codes);
        Assert.Empty(codes.Where(c => !DocumentedCodes("Warnings").ContainsKey(c)).ToList());
    }

    /// <summary>The scan finds codes of any shape, wherever the code argument sits, and follows helpers to their callers.</summary>
    [Fact]
    public void Scanner_FindsUndocumentedCodesOfAnyShape()
    {
        const string source = """
            record ServiceError(string Code, string Message);
            record ServiceWarning(string Code, string Message);
            static class ServiceResult<T> { public static object Fail(int exitCode, string code, string message, string? hint = null) => null!; }
            class S
            {
                const string Named = "area.constant";
                object A() => ServiceResult<int>.Fail(ExitCodes.Network, "network", "one segment");
                object B(bool x) => new ServiceError(x ? "cond.a" : "cond.b", "m");
                object C() => Helper(1, "helper.code");
                object Helper(int exit, string code) => ServiceResult<int>.Fail(exit, code, "m");
                object D() => Run("op1") ?? Run("op2");
                object Run(string operation) => new ServiceError($"{operation}.failed", "m");
                object E() => new ServiceWarning(Named, "m");
                object F(Thing t) => new ServiceError(t.Code, "m");
            }
            """;

        var scan = ErrorCodeScanner.Scan([source]);

        Assert.Equal(["area.constant", "cond.a", "cond.b", "helper.code", "network", "op1.failed", "op2.failed"], scan.Codes);
        Assert.Equal(["t.Code"], scan.Opaque);
        Assert.Contains("network", scan.Codes.Where(c => !Documented().Contains(c)));
    }

    [Fact]
    public void ErrorRows_NameRealExitCodes()
    {
        var exitCodes = typeof(ExitCodes).GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(f => f.IsLiteral).Select(f => (int)f.GetRawConstantValue()!).ToHashSet();

        foreach (var (code, rest) in DocumentedCodes("Errors"))
        {
            var exit = rest.Split('|')[0].Trim();
            if (exit == "the step's") continue;
            foreach (var value in exit.Split(", "))
                Assert.True(int.TryParse(value, out var n) && n != ExitCodes.Success && exitCodes.Contains(n), $"{code}: exit '{exit}'");
        }
    }

    [Fact]
    public void PatchWarnings_AreTheSdkCodes()
    {
        static IEnumerable<string> Constants(Type type) =>
            type.GetFields(BindingFlags.Public | BindingFlags.Static)
                .Where(f => f.IsLiteral && f.FieldType == typeof(string))
                .Select(f => (string)f.GetRawConstantValue()!);

        var sdk = Constants(typeof(PatchWarningCodes)).Concat(Constants(typeof(FetchWarning))).Order();

        Assert.Equal(sdk, DocumentedCodes("Patch warnings").Keys.Order());
    }
}
