using System.Diagnostics;
using System.Text.RegularExpressions;

namespace ChunkFerry.Tests.Packaging;

public class PackageMetadataTests
{
    private static readonly string[] Packages =
    [
        "ChunkFerry.Common", "ChunkFerry.SDK", "ChunkFerry.Formats.Uop", "ChunkFerry.Formats.UoPack"
    ];

    [Fact]
    public void PackableProjects_AreExactlyTheFourPackages()
    {
        var packable = new List<string>();
        foreach (var csproj in Directory.EnumerateFiles(RepoRoot(), "*.csproj", SearchOption.AllDirectories))
        {
            // Skips build output and dot-folders (.git, agent worktrees under .claude/).
            var segments = Path.GetRelativePath(RepoRoot(), csproj).Split(Path.DirectorySeparatorChar);
            if (segments.Any(d => d is "obj" or "bin" || d.StartsWith('.')))
                continue;

            var text = File.ReadAllText(csproj);
            // Packable unless IsPackable is explicitly false (the SDK default is true).
            if (!Regex.IsMatch(text, @"<IsPackable>\s*false\s*</IsPackable>"))
                packable.Add(Path.GetFileNameWithoutExtension(csproj));
        }

        Assert.Equal(Packages.Order(), packable.Order());
    }

    [Fact]
    public void Props_SetLicenseDeterministicAndSymbols()
    {
        var props = File.ReadAllText(Path.Combine(RepoRoot(), "Directory.Build.props"));
        foreach (var expected in new[]
        {
            "<Authors>ChunkFerry contributors</Authors>", "<Copyright>", "<PackageLicenseExpression>Apache-2.0</PackageLicenseExpression>",
            "<PackageProjectUrl>", "<RepositoryUrl>", "<RepositoryType>git</RepositoryType>",
            "<PackageTags>patching;delta;cdn;ultima-online;launcher;zstd</PackageTags>",
            "<PackageReadmeFile>README.md</PackageReadmeFile>", "<PackageReleaseNotes>",
            "<GenerateDocumentationFile>true</GenerateDocumentationFile>",
            "<Deterministic>true</Deterministic>", "<ContinuousIntegrationBuild>true</ContinuousIntegrationBuild>",
            "<PublishRepositoryUrl>true</PublishRepositoryUrl>", "<EmbedUntrackedSources>true</EmbedUntrackedSources>",
            "<DebugType>portable</DebugType>", "<IncludeSymbols>true</IncludeSymbols>",
            "<SymbolPackageFormat>snupkg</SymbolPackageFormat>", "<EnablePackageValidation>true</EnablePackageValidation>",
        })
            Assert.Contains(expected, props);
    }

    [Fact]
    public void EachPackableProject_HasReadme()
    {
        foreach (var name in Packages)
        {
            var dir = Path.Combine(RepoRoot(), name);
            var readme = Path.Combine(dir, "README.md");
            Assert.True(File.Exists(readme), $"{name} has no README.md");
            Assert.Contains("<IsPackable>true</IsPackable>", File.ReadAllText(Path.Combine(dir, name + ".csproj")));
        }
    }

    [Fact]
    public void Libraries_AreAotCompatibleAndNeverPublishAot()
    {
        foreach (var name in Packages)
        {
            var text = File.ReadAllText(Path.Combine(RepoRoot(), name, name + ".csproj"));
            Assert.Contains("<IsAotCompatible>true</IsAotCompatible>", text);
            Assert.DoesNotContain("PublishAot", text);
        }
    }

    [Fact]
    public void VerifyScript_IsTrackedAndExecutable()
    {
        const string script = "tools/release/verify-packages.sh";
        Assert.True(File.Exists(Path.Combine(RepoRoot(), script)), "verify-packages.sh is missing");

        string? listing;
        try
        {
            using var git = Process.Start(new ProcessStartInfo("git", $"ls-files -s -- {script}")
            {
                WorkingDirectory = RepoRoot(), RedirectStandardOutput = true, RedirectStandardError = true,
            })!;
            listing = git.StandardOutput.ReadToEnd();
            git.WaitForExit();
            if (git.ExitCode != 0) return; // not a git checkout (e.g. source archive)
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return; // git unavailable
        }

        Assert.True(listing.StartsWith("100755 ", StringComparison.Ordinal),
            $"{script} must be tracked with mode 100755 (check .gitignore and git update-index --chmod=+x); got '{listing.Trim()}'");
    }

    private static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "ChunkFerry.sln"))) return dir.FullName;
        throw new InvalidOperationException("ChunkFerry.sln not found above the test binaries.");
    }
}
