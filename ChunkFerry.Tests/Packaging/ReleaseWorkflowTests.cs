using System.Diagnostics;
using System.Text.RegularExpressions;

namespace ChunkFerry.Tests.Packaging;

// Text-level guards for .github/workflows/release.yml and ci.yml. The workflows themselves are proven by an
// owner-run dry run (gh workflow run release.yml -f dry_run=true); these tests keep the release-critical
// properties from regressing in an edit.
public class ReleaseWorkflowTests
{
    private static readonly string[] ExpectedRids = ["win-x64", "win-arm64", "linux-x64", "linux-arm64"];

    [Fact]
    public void Workflow_TriggersOnVersionTagsOnly()
    {
        var on = TopLevelSection(Release(), "on");
        Assert.Contains("tags: ['v[0-9]+.[0-9]+.[0-9]+*']", on);
        Assert.Contains("workflow_dispatch:", on);
        Assert.Contains("dry_run:", on);
        Assert.DoesNotContain("branches", on);
        Assert.DoesNotContain("pull_request", on);
        Assert.DoesNotContain("schedule", on);
    }

    [Fact]
    public void Workflow_JobsAreInReleaseOrder()
    {
        Assert.Equal(["verify-version", "ci", "pack", "cli", "sign-hook", "release"], JobIds(Release()));
        Assert.Contains("uses: ./.github/workflows/ci.yml", Job(Release(), "ci"));
    }

    [Fact]
    public void Workflow_CliMatrixCoversExactlyTheShippedRids()
    {
        var rids = Regex.Matches(Job(Release(), "cli"), @"\brid: ([\w-]+)").Select(m => m.Groups[1].Value).ToArray();
        Assert.Equal(ExpectedRids.Order(), rids.Order());
    }

    [Fact]
    public void Workflow_NoSecretsReferenced()
    {
        string[] files =
        [
            ".github/workflows/release.yml", ".github/workflows/ci.yml",
            "tools/release/sign-artifacts.sh", "tools/release/sign-artifacts.ps1",
        ];
        foreach (var file in files)
        {
            var text = File.ReadAllText(Path.Combine(RepoRoot(), file));
            foreach (Match m in Regex.Matches(text, @"secrets\s*(\.\s*(\w+)|\[)"))
                Assert.True(m.Groups[2].Value == "GITHUB_TOKEN", $"{file} references {m.Value}");
        }
    }

    [Fact]
    public void Workflow_ReleaseJobIsDraftOnly()
    {
        var release = Job(Release(), "release");
        Assert.Contains("gh release create", release);
        Assert.Contains("--draft", release);
        Assert.Contains("contents: write", release);
        Assert.DoesNotContain("--draft=false", release);
        Assert.DoesNotContain("nuget push", Release());
        Assert.DoesNotContain("gh release edit", Release());
        // Only the final job may write.
        Assert.Single(Regex.Matches(Release(), @"contents: write"));
        Assert.Contains("permissions:\n  contents: read", Release());
    }

    [Fact]
    public void Workflow_ReleaseRunsOnlyForTagsWithoutDryRun()
    {
        var release = Job(Release(), "release");
        Assert.Contains("github.ref_type == 'tag'", release);
        Assert.Contains("!inputs.dry_run", release);
        Assert.Contains("needs.cli.result == 'success'", release);
        Assert.Contains("needs.pack.result == 'success'", release);
        Assert.Contains("--prerelease=\"$PRERELEASE\"", release);
        Assert.Contains("PRERELEASE: ${{ needs.verify-version.outputs.prerelease }}", release);
        // A branch dispatch with dry_run=false says why nothing was released.
        Assert.Contains("github.ref_type != 'tag' && !inputs.dry_run", Job(Release(), "verify-version"));
    }

    [Fact]
    public void Workflow_ReleaseNotesComeFromTheChangelogSection()
    {
        var release = Job(Release(), "release");
        Assert.Contains("bash tools/release/changelog-notes.sh \"$GITHUB_REF_NAME\" > release-notes.md", release);
        Assert.Contains("--notes-file release-notes.md", release);
        // A tag with no CHANGELOG section still gets notes.
        Assert.Contains("--generate-notes", release);
    }

    [Fact]
    public void ChangelogNotesScript_PrintsTheReleaseSectionOnly()
    {
        AssertTrackedExecutable("tools/release/changelog-notes.sh");
        Assert.SkipUnless(BashAvailable(), "bash is unavailable");

        var stable = RunScript("tools/release/changelog-notes.sh", "v1.0.0");
        Assert.Equal(0, stable.ExitCode);
        Assert.Contains("### Added", stable.Stdout);
        Assert.DoesNotContain("## [", stable.Stdout);
        Assert.DoesNotContain("[Unreleased]", stable.Stdout);

        // A pre-release of 1.0.0 uses the 1.0.0 notes.
        var rc = RunScript("tools/release/changelog-notes.sh", "v1.0.0-rc.1");
        Assert.Equal(0, rc.ExitCode);
        Assert.Equal(stable.Stdout, rc.Stdout);

        // No section: no output, and the workflow falls back to generated notes.
        var none = RunScript("tools/release/changelog-notes.sh", "v9.9.9");
        Assert.Equal(0, none.ExitCode);
        Assert.Equal("", none.Stdout);
    }

    [Fact]
    public void ChangelogNotesScript_CrlfChangelog_SameSectionWithoutCarriageReturns()
    {
        Assert.SkipUnless(BashAvailable(), "bash is unavailable");
        var dir = Directory.CreateTempSubdirectory("chunkferry_changelog_");
        try
        {
            // A Windows checkout (core.autocrlf) gives CHANGELOG.md CRLF line endings.
            var crlf = Path.Combine(dir.FullName, "CHANGELOG.md");
            File.WriteAllText(crlf, string.Join("\r\n",
                "# Changelog", "", "## [Unreleased]", "", "## [1.2.0] - 2026-01-02", "", "### Fixed", "", "- A fix.", "",
                "## [1.1.0] - 2026-01-01", "", "- Older.", "", "[1.2.0]: https://example.org/1.2.0", ""));

            var notes = RunScriptRaw("tools/release/changelog-notes.sh", "v1.2.0", crlf);

            Assert.Equal(0, notes.ExitCode);
            Assert.DoesNotContain('\r', notes.Stdout);
            Assert.Equal("### Fixed\n\n- A fix.\n", notes.Stdout);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public void Workflow_LinuxCliBuildsOnTheGlibcFloor()
    {
        var cli = Job(Release(), "cli");
        Assert.Matches(@"rid: linux-x64\n\s+os: ubuntu-22\.04\n", cli);
        Assert.Matches(@"rid: linux-arm64\n\s+os: ubuntu-22\.04-arm\n", cli);
        Assert.DoesNotContain("ubuntu-24.04", cli);
        var check = Assert.Single(Steps(cli), s => s.Contains("check-glibc.sh"));
        Assert.Contains("if: runner.os == 'Linux'", check);
        Assert.Contains("bash tools/release/check-glibc.sh out/chunkferry 2.35", check);
        AssertTrackedExecutable("tools/release/check-glibc.sh");
    }

    [Fact]
    public void Workflows_PinThirdPartyActionsByCommitSha()
    {
        foreach (var (name, yaml) in AllWorkflows())
        {
            foreach (Match m in Regex.Matches(yaml, @"(?m)^\s*(?:-\s+)?uses:\s*(?<ref>.+)$"))
            {
                var reference = m.Groups["ref"].Value.Trim();
                if (reference.StartsWith("./", StringComparison.Ordinal)) continue;
                Assert.True(Regex.IsMatch(reference, @"^[\w.-]+/[\w./-]+@[0-9a-f]{40} # v\d+\.\d+\.\d+$"),
                    $"{name}: '{reference}' must be pinned as owner/repo@<40-hex sha> # vX.Y.Z");
            }
        }
    }

    [Fact]
    public void Workflows_DefaultToReadOnlyPermissions()
    {
        foreach (var (name, yaml) in AllWorkflows())
            Assert.True(yaml.Contains("permissions:\n  contents: read\n"), $"{name} must set top-level permissions: contents: read");

        // CodeQL writes only security events, from its job.
        var analyze = Job(Workflow("codeql.yml"), "analyze");
        Assert.Contains("security-events: write", analyze);
        Assert.DoesNotContain("security-events", TopLevelSection(Workflow("codeql.yml"), "permissions"));
        // site.yml's publish job writes too: see Site_OnlyThePublishJobCanWrite_FromMain_WithoutRunningNpm.
        foreach (var (name, yaml) in AllWorkflows().Where(w => w.Name is not ("release.yml" or "site.yml")))
            Assert.DoesNotContain("contents: write", yaml);
    }

    /// <summary>The job that may push gh-pages never runs for a pull request, and never runs npm packages.</summary>
    [Fact]
    public void Site_OnlyThePublishJobCanWrite_FromMain_WithoutRunningNpm()
    {
        var yaml = Workflow("site.yml");
        var publish = Job(yaml, "publish");

        Assert.Contains("contents: write", publish);
        Assert.Single(Regex.Matches(yaml, "contents: write"));
        Assert.Contains("if: github.ref == 'refs/heads/main' && github.event_name != 'pull_request'", publish);
        Assert.Contains("HEAD:gh-pages", publish);
        Assert.DoesNotContain("npm", publish);
        Assert.DoesNotContain("npx", publish);
    }

    [Fact]
    public void CodeQl_AnalyzesCSharpWithThePinnedSdk()
    {
        var yaml = Workflow("codeql.yml");
        var on = TopLevelSection(yaml, "on");
        Assert.Contains("branches: [main]", on);
        Assert.Contains("pull_request:", on);
        Assert.Contains("schedule:", on);
        var steps = Steps(Job(yaml, "analyze"));
        var setup = steps.FindIndex(s => s.Contains("actions/setup-dotnet@"));
        var init = steps.FindIndex(s => s.Contains("github/codeql-action/init@"));
        Assert.True(setup >= 0 && setup < init, "setup-dotnet must run before CodeQL init");
        Assert.Contains("global-json-file: global.json", steps[setup]);
        Assert.Contains("languages: csharp", steps[init]);
        Assert.Contains("build-mode: manual", steps[init]);
        Assert.Contains(steps, s => s.Contains("dotnet build"));
        Assert.Contains(steps, s => s.Contains("github/codeql-action/analyze@"));
    }

    [Fact]
    public void Workflows_CheckoutsDoNotPersistCredentials()
    {
        foreach (var yaml in AllWorkflows().Select(w => w.Yaml))
        {
            var lines = yaml.Split('\n');
            var checkouts = Enumerable.Range(0, lines.Length).Where(i => lines[i].Contains("uses: actions/checkout@")).ToArray();
            Assert.NotEmpty(checkouts);
            foreach (var i in checkouts)
            {
                Assert.Equal("with:", lines[i + 1].Trim());
                Assert.Equal("persist-credentials: false", lines[i + 2].Trim());
            }
        }
    }

    [Fact]
    public void Workflow_VersionSuffixReachesShellOnlyThroughEnv()
    {
        foreach (var line in Release().Split('\n').Where(l => l.TrimStart().StartsWith("run:", StringComparison.Ordinal)))
            Assert.DoesNotContain("needs.verify-version.outputs", line);
    }

    [Fact]
    public void Workflow_PublishUsesWarningsAsErrors()
    {
        var cli = Job(Release(), "cli");
        var publish = Assert.Single(cli.Split('\n'), l => l.Contains("dotnet publish"));
        Assert.Contains("-r ${{ matrix.rid }}", publish);
        Assert.Contains("--self-contained", publish);
        Assert.Contains("-p:TreatWarningsAsErrors=true", publish);
        Assert.Contains("| tee publish.log", publish);
        Assert.Contains("bash tools/release/check-aot-warnings.sh publish.log", cli);
    }

    [Fact]
    public void Workflow_BinaryAndArchivesAreNamedChunkFerry()
    {
        var cli = Job(Release(), "cli");
        Assert.Contains("out/chunkferry.exe", cli);
        Assert.Contains("out/chunkferry", cli);
        Assert.Contains("chunkferry-${VERSION}-${RID}", cli);
        Assert.Contains("-symbols", cli);
        Assert.Contains("unsigned build", cli);
        Assert.DoesNotContain("ChunkFerry.CLI.exe", Release());
        Assert.DoesNotMatch(@"(?i)\bsigned-|-signed\b", Release());
        // Every symbol flavour is moved out of the main archive.
        foreach (var ext in new[] { "*.pdb", "*.dbg", "*.dSYM", "*.dwarf" })
            Assert.Contains(ext, cli);
    }

    [Fact]
    public void Workflow_SmokeStepRunsInEveryCliJob()
    {
        AssertSmokeStepUnconditional(Job(Release(), "cli"), "out/chunkferry");
        AssertSmokeStepUnconditional(Job(Ci(), "build-and-test"), "out-cli/chunkferry");
    }

    [Fact]
    public void CiWorkflow_IsCallableWithoutConcurrencyCollision()
    {
        var on = TopLevelSection(Ci(), "on");
        Assert.Contains("workflow_call:", on);
        var concurrency = TopLevelSection(Ci(), "concurrency");
        // A called workflow sees the caller's github.workflow; keying on it keeps Release's CI run and the
        // tag-push CI run in separate groups so neither cancels the other.
        Assert.Contains("${{ github.workflow }}", concurrency);
        // Only standalone CI cancels superseded runs; a run called by Release is never cancelled.
        Assert.Contains("cancel-in-progress: ${{ github.workflow == 'CI' }}", concurrency);
        Assert.Contains("cancel-in-progress: false", TopLevelSection(Release(), "concurrency"));
        // Tag pushes get CI only through release.yml's call.
        Assert.Contains("branches: ['**']", on);
        Assert.DoesNotContain("tags", on);
    }

    [Fact]
    public void SignHook_IsOptInAndUsesTheStubScripts()
    {
        var hook = Job(Release(), "sign-hook");
        Assert.Contains("vars.CHUNKFERRY_SIGN_HOOK == 'true'", hook);
        Assert.Contains("tools/release/sign-artifacts.sh", hook);
        Assert.Contains("tools/release/sign-artifacts.ps1", hook);
        var ps1 = File.ReadAllText(Path.Combine(RepoRoot(), "tools/release/sign-artifacts.ps1"));
        Assert.Contains("exit 1", ps1);
        Assert.Contains("signtool", ps1);
    }

    [Fact]
    public void SignScript_IsTrackedExecutableAndFailsWithInstructions()
    {
        AssertTrackedExecutable("tools/release/sign-artifacts.sh");
        Assert.SkipUnless(BashAvailable(), "bash is unavailable");
        var psi = new ProcessStartInfo("bash")
        {
            WorkingDirectory = RepoRoot(), RedirectStandardOutput = true,
        };
        // The stub prints to stderr; merge it into stdout so one synchronous read captures everything.
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("bash tools/release/sign-artifacts.sh 2>&1");
        using var p = Process.Start(psi)!;
        var output = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        Assert.Equal(1, p.ExitCode);
        Assert.Contains("codesign", output);
        Assert.Contains("notarytool", output);
        Assert.Contains("CHUNKFERRY_SIGN_HOOK", output);
    }

    private static (int ExitCode, string Stdout) RunScript(string script, params string[] arguments)
    {
        var (exitCode, raw) = RunScriptRaw(script, arguments);
        return (exitCode, raw.Replace("\r\n", "\n"));
    }

    /// <summary>Runs a script and returns its stdout exactly as written.</summary>
    private static (int ExitCode, string Stdout) RunScriptRaw(string script, params string[] arguments)
    {
        var psi = new ProcessStartInfo("bash")
        {
            WorkingDirectory = RepoRoot(), RedirectStandardOutput = true, RedirectStandardError = true,
        };
        psi.ArgumentList.Add(script);
        foreach (var argument in arguments) psi.ArgumentList.Add(argument);
        using var p = Process.Start(psi)!;
        var err = p.StandardError.ReadToEndAsync();
        var output = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        Assert.True(err.Result.Length == 0, $"{script} {string.Join(' ', arguments)} wrote to stderr: {err.Result}");
        return (p.ExitCode, output);
    }

    private static void AssertSmokeStepUnconditional(string job, string binary)
    {
        var steps = Steps(job);
        var smoke = Assert.Single(steps, s => s.Contains("quickstart-smoke"));
        Assert.Contains("bash tools/walkthrough/quickstart-smoke.sh", smoke);
        Assert.Contains("pwsh", smoke);
        Assert.Contains("tools/walkthrough/quickstart-smoke.ps1", smoke);
        Assert.Contains("CHUNKFERRY_CLI:", smoke);
        Assert.Contains(binary, smoke);
        Assert.DoesNotMatch(@"(?m)^\s+if:", smoke);
    }

    private static void AssertTrackedExecutable(string path)
    {
        string listing;
        try
        {
            using var git = Process.Start(new ProcessStartInfo("git", $"ls-files -s -- {path}")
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
            $"{path} must be tracked with mode 100755; got '{listing.Trim()}'");
    }

    // Lines of a top-level key's block (the key line included), up to the next top-level key.
    private static string TopLevelSection(string yaml, string key) => Block(yaml, $"{key}:", indent: 0);

    private static string Job(string yaml, string id) => Block(TopLevelSection(yaml, "jobs"), $"  {id}:", indent: 2);

    private static string[] JobIds(string yaml) =>
        Regex.Matches(TopLevelSection(yaml, "jobs"), @"(?m)^  ([\w-]+):\s*$").Select(m => m.Groups[1].Value).ToArray();

    // Splits a job into its steps (each starting at a "- " list item under "steps:").
    private static List<string> Steps(string job)
    {
        var lines = job.Split('\n');
        var start = Array.FindIndex(lines, l => l.TrimEnd() == "    steps:");
        Assert.True(start >= 0, "job has no steps");
        var steps = new List<string>();
        foreach (var line in lines.Skip(start + 1))
        {
            if (line.StartsWith("      - ", StringComparison.Ordinal)) steps.Add(line + "\n");
            else if (steps.Count > 0) steps[^1] += line + "\n";
        }
        return steps;
    }

    private static string Block(string yaml, string header, int indent)
    {
        var lines = yaml.Split('\n');
        var start = Array.FindIndex(lines, l => l.TrimEnd() == header || l.StartsWith(header + " ", StringComparison.Ordinal));
        Assert.True(start >= 0, $"'{header.Trim()}' not found");
        var end = start + 1;
        while (end < lines.Length && (lines[end].Trim().Length == 0 || Indent(lines[end]) > indent))
            end++;
        return string.Join('\n', lines[start..end]);
    }

    private static int Indent(string line) => line.Length - line.TrimStart(' ').Length;

    private static string Release() => Read(".github/workflows/release.yml");

    private static string Ci() => Read(".github/workflows/ci.yml");

    private static string Workflow(string file) => Read($".github/workflows/{file}");

    private static (string Name, string Yaml)[] AllWorkflows()
    {
        var names = Directory.EnumerateFiles(Path.Combine(RepoRoot(), ".github", "workflows"), "*.yml")
            .Select(Path.GetFileName).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(["ci.yml", "codeql.yml", "release.yml", "site.yml"], names);
        return names.Select(n => (n!, Workflow(n!))).ToArray();
    }

    private static string Read(string relative)
    {
        var path = Path.Combine(RepoRoot(), relative);
        Assert.True(File.Exists(path), $"{relative} is missing");
        var text = File.ReadAllText(path).Replace("\r\n", "\n");
        Assert.DoesNotContain("\t", text); // YAML forbids tab indentation
        return text;
    }

    private static bool BashAvailable()
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo("bash", "-c \"exit 0\"")
            {
                RedirectStandardOutput = true, RedirectStandardError = true,
            })!;
            p.WaitForExit();
            return p.ExitCode == 0;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    private static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "ChunkFerry.sln"))) return dir.FullName;
        throw new InvalidOperationException("ChunkFerry.sln not found above the test binaries.");
    }
}
