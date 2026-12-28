using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using ChunkFerry.CLI.Services;
using ChunkFerry.CLI.Tests.Commands;
using ChunkFerry.Common.Release;
using ChunkFerry.Formats.Uop;
using ChunkFerry.Formats.UoPack;
using ChunkFerry.SDK.Client;

namespace ChunkFerry.CLI.Tests.Services;

/// <summary>
/// The launcher snippet <c>init --quickstart</c> prints is compiled with Roslyn against the real SDK and format
/// assemblies, with and without format plugins, so an API change that breaks it fails here instead of in a shard owner's launcher.
/// </summary>
public sealed partial class LauncherSnippetCompileTests
{
    /// <summary>The global usings of a new <c>dotnet new console</c> project (ImplicitUsings), where the snippet is pasted.</summary>
    internal const string ImplicitUsings = """
        global using System;
        global using System.Collections.Generic;
        global using System.IO;
        global using System.Linq;
        global using System.Net.Http;
        global using System.Threading;
        global using System.Threading.Tasks;
        """;

    [GeneratedRegex(@"NuGet packages: (?<names>[A-Za-z., ]+)")]
    private static partial Regex PackageNames();

    public static MatrixTheoryData<string, string> Snippets => new(
        [
            "https://cdn.example.org/shard/prod/",
            new Uri(Path.Combine(Path.GetTempPath(), "my \"cdn\"", "prod") + Path.DirectorySeparatorChar).AbsoluteUri,
        ],
        ["", UopFormat.Id, UoPackFormat.Id, $"{UopFormat.Id},{UoPackFormat.Id}"]);

    [Theory]
    [MemberData(nameof(Snippets))]
    public void Snippet_CompilesWithoutWarnings(string channelUrl, string formats)
    {
        var snippet = QuickstartService.LauncherSnippet("MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAE", channelUrl, "prod", formats.Split(','));

        var references = SdkReferences();
        var ct = TestContext.Current.CancellationToken;
        var parse = new CSharpParseOptions(LanguageVersion.Latest);
        var compilation = CSharpCompilation.Create("LauncherSnippet",
            [
                CSharpSyntaxTree.ParseText(snippet, parse, "Program.cs", cancellationToken: ct),
                CSharpSyntaxTree.ParseText(ImplicitUsings, parse, "Usings.cs", cancellationToken: ct),
            ],
            references,
            new CSharpCompilationOptions(OutputKind.ConsoleApplication, nullableContextOptions: NullableContextOptions.Enable));

        var problems = compilation.GetDiagnostics(ct)
            .Where(d => d.Severity >= DiagnosticSeverity.Warning)
            .Select(d => d.ToString())
            .ToList();
        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, [.. problems, "", snippet]));
    }

    /// <summary>The code examples of the root README and ChunkFerry.SDK's package README compile against the real SDK, warning-free.</summary>
    [Theory]
    [InlineData("README.md", "ExpectedChannelId")]
    [InlineData("ChunkFerry.SDK/README.md", "RequireSignature = true")]
    public void Readme_Snippet_CompilesWithoutWarnings(string path, string contains)
    {
        var readme = File.ReadAllText(Path.Combine(CommandSurfaceTests.RepoRoot(), path)).ReplaceLineEndings("\n");
        var match = Regex.Match(readme, "```csharp\n(?<code>.*?)```", RegexOptions.Singleline);
        Assert.True(match.Success, $"{path} has no csharp block.");
        var snippet = match.Groups["code"].Value;
        Assert.Contains("GetUpdateAsync", snippet);
        Assert.Contains(contains, snippet);
        Assert.Contains("TrustedKeys", snippet);

        var ct = TestContext.Current.CancellationToken;
        var parse = new CSharpParseOptions(LanguageVersion.Latest);
        var compilation = CSharpCompilation.Create("SdkReadme",
            [
                CSharpSyntaxTree.ParseText(snippet, parse, "Program.cs", cancellationToken: ct),
                CSharpSyntaxTree.ParseText(ImplicitUsings, parse, "Usings.cs", cancellationToken: ct),
            ],
            SdkReferences(),
            new CSharpCompilationOptions(OutputKind.ConsoleApplication, nullableContextOptions: NullableContextOptions.Enable));

        var problems = compilation.GetDiagnostics(ct)
            .Where(d => d.Severity >= DiagnosticSeverity.Warning)
            .Select(d => d.ToString())
            .ToList();
        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, [.. problems, "", snippet]));
    }

    /// <summary>The packages the snippet tells owners to install are the format projects' NuGet package ids.</summary>
    [Fact]
    public void Snippet_PackageNames_AreThePackageIds()
    {
        var snippet = QuickstartService.LauncherSnippet("QUJD", "https://cdn.example.org/shard/prod/", "prod", [UopFormat.Id, UoPackFormat.Id]);
        var match = PackageNames().Match(snippet);
        Assert.True(match.Success, snippet);

        var named = match.Groups["names"].Value.Split(", ");
        Assert.Equal([typeof(ChunkFerryClient).Assembly.GetName().Name!, typeof(UopFormat).Assembly.GetName().Name!, typeof(UoPackFormat).Assembly.GetName().Name!], named);
        foreach (var package in named)
        {
            var project = File.ReadAllText(Path.Combine(CommandSurfaceTests.RepoRoot(), package, package + ".csproj"));
            Assert.Contains("<IsPackable>true</IsPackable>", project);
            // No PackageId or AssemblyName override: the package id is the project (and assembly) name.
            Assert.DoesNotContain("<PackageId>", project);
            Assert.DoesNotContain("<AssemblyName>", project);
        }
    }

    /// <summary>The runtime's assemblies plus Common, the SDK and both format plugins.</summary>
    internal static IEnumerable<MetadataReference> SdkReferences()
    {
        var runtime = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        return Directory.EnumerateFiles(runtime, "*.dll")
            .Where(IsManagedAssembly)
            .Concat([
                typeof(ChunkFerryClient).Assembly.Location, typeof(ReleaseManifest).Assembly.Location,
                typeof(UopFormat).Assembly.Location, typeof(UoPackFormat).Assembly.Location,
            ])
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(path => MetadataReference.CreateFromFile(path))
            .ToList();
    }

    private static bool IsManagedAssembly(string path)
    {
        try
        {
            System.Reflection.AssemblyName.GetAssemblyName(path);
            return true;
        }
        catch (BadImageFormatException)
        {
            return false;
        }
    }
}
