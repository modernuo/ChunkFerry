using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using ChunkFerry.CLI.Tests.Commands;
using ChunkFerry.CLI.Tests.Services;

namespace ChunkFerry.CLI.Tests.Samples;

/// <summary>
/// The <c>patch-flow</c> region of samples/MinimalLauncher/Program.cs (the part the SDK guide includes) compiles on its
/// own: pasted into an empty class with the sample's usings, against the real SDK and format assemblies.
/// </summary>
public sealed class MinimalLauncherRegionCompileTests
{
    private const string Begin = "// docs:begin patch-flow";
    private const string End = "// docs:end patch-flow";

    private static string ProgramText() =>
        File.ReadAllText(Path.Combine(CommandSurfaceTests.RepoRoot(), "samples", "MinimalLauncher", "Program.cs"));

    internal static string Region(string program)
    {
        var begin = program.IndexOf(Begin, StringComparison.Ordinal);
        var end = program.IndexOf(End, StringComparison.Ordinal);
        Assert.True(begin >= 0 && end > begin, "Program.cs has no patch-flow region");
        Assert.Equal(-1, program.IndexOf(Begin, begin + Begin.Length, StringComparison.Ordinal));
        return program[(begin + Begin.Length)..end];
    }

    [Fact]
    public void PatchFlowRegion_CompilesAlone_WithoutWarnings()
    {
        var program = ProgramText();
        var usings = string.Join(Environment.NewLine, program.Split('\n')
            .Select(l => l.TrimEnd('\r'))
            .Where(l => l.StartsWith("using ", StringComparison.Ordinal)));
        var source = $"{usings}{Environment.NewLine}public static class Launcher{Environment.NewLine}{{{Region(program)}}}";

        var ct = TestContext.Current.CancellationToken;
        var parse = new CSharpParseOptions(LanguageVersion.Latest);
        var compilation = CSharpCompilation.Create("PatchFlowRegion",
            [
                CSharpSyntaxTree.ParseText(source, parse, "Launcher.cs", cancellationToken: ct),
                CSharpSyntaxTree.ParseText(LauncherSnippetCompileTests.ImplicitUsings, parse, "Usings.cs", cancellationToken: ct),
            ],
            LauncherSnippetCompileTests.SdkReferences(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

        var problems = compilation.GetDiagnostics(ct)
            .Where(d => d.Severity >= DiagnosticSeverity.Warning)
            // Usings the rest of Program.cs needs (DescribeFailure's exception types) are unused here; that is fine.
            .Where(d => d.Id != "CS8019" && d.Id != "CS0105")
            .Select(d => d.ToString())
            .ToList();
        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, [.. problems, "", source]));
    }
}
