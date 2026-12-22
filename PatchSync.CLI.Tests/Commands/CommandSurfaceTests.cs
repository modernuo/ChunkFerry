using System.CommandLine;
using System.Reflection;
using System.Text.Json;
using PatchSync.CLI.Commands;
using PatchSync.CLI.Services;

namespace PatchSync.CLI.Tests.Commands;

/// <summary>The D13 command table, removed commands, parse errors, help and the documented exit codes.</summary>
public sealed class CommandSurfaceTests
{
    /// <summary>D13's commands plus <c>files</c> and <c>versions</c> (kept as maintenance commands, P7 R-32).</summary>
    private static readonly string[] Surface =
        ["init", "status", "files", "versions", "build", "publish", "promote", "rollback", "keygen", "sign", "patch", "repair", "scan",
         "verify", "tui"];

    private static RootCommand Root() =>
        CliBuilder.Create(new RecordingServices(), new StringWriter(), new StringWriter(), _ => null);

    [Fact]
    public void Surface_RootCommandNames_Exactly()
    {
        var root = Root();
        var names = root.Subcommands.Select(c => c.Name).ToList();

        Assert.Equal(Surface.Order(), names.Order());
        Assert.Equal(Surface, CliBuilder.CommandNames);
        Assert.Equal(["add", "remove", "set-strategy"], root.Subcommands.Single(c => c.Name == "files").Subcommands.Select(c => c.Name).Order());
        Assert.Equal(["cleanup"], root.Subcommands.Single(c => c.Name == "versions").Subcommands.Select(c => c.Name));
        Assert.DoesNotContain(names, CliBuilder.RemovedCommands.ContainsKey);
    }

    /// <summary>
    /// The binary is <c>patchsync(.exe)</c>: System.CommandLine's help usage line uses the executable name, so the
    /// assembly name must be the same name the envelopes, hints and docs use.
    /// </summary>
    [Fact]
    public void ExecutableName_IsPatchsync()
    {
        Assert.Equal(CliBuilder.RootName, typeof(CliBuilder).Assembly.GetName().Name);
        Assert.Equal("patchsync", CliBuilder.RootName);
    }

    [Fact]
    public void Surface_GlobalOptionsAreRecursive()
    {
        var root = Root();
        foreach (var name in new[] { "--workspace", "--json", "--non-interactive" })
        {
            var option = Assert.Single(root.Options, o => o.Name == name);
            Assert.True(option.Recursive, name);
        }
    }

    [Theory]
    [InlineData("upload")]
    [InlineData("info")]
    [InlineData("cdn")]
    [InlineData("fonts")]
    public async Task RemovedCommands_Exit2(string command)
    {
        var cli = new CliHarness();

        Assert.Equal(ExitCodes.Usage, await cli.RunAsync(command));

        Assert.Empty(cli.Services.Requests);
        var stderr = cli.Stderr.ToString();
        Assert.Contains($"'{command}' was removed", stderr);
        Assert.Contains("hint: ", stderr);
        Assert.Equal("", cli.Stdout.ToString());
    }

    [Theory]
    [InlineData("upload")]
    [InlineData("cdn")]
    public async Task RemovedCommands_Json_OneUsageEnvelope(string command)
    {
        var cli = new CliHarness();

        Assert.Equal(ExitCodes.Usage, await cli.RunAsync(command, "--json"));

        using var doc = JsonDocument.Parse(cli.Stdout.ToString());
        Assert.Equal("usage.removedCommand", doc.RootElement.GetProperty("error").GetProperty("code").GetString());
        Assert.Equal(ExitCodes.Usage, doc.RootElement.GetProperty("exitCode").GetInt32());
        Assert.Equal("", cli.Stderr.ToString());
    }

    [Theory]
    [InlineData("frobnicate")]
    [InlineData("status", "--no-such-option")]
    [InlineData("build", "--version")]
    [InlineData("scan", "--url", "u", "--install", "i", "--fail-if-outdated", "maybe")]
    [InlineData("build", "--output", "out", "--version", "1.0")]
    [InlineData("build", "--base-url", "https://x", "--version", "1.0")]
    public async Task ParseErrors_Exit2_NoServiceCall(params string[] args)
    {
        var cli = new CliHarness();

        Assert.Equal(ExitCodes.Usage, await cli.RunAsync(args));

        Assert.Empty(cli.Services.Requests);
        Assert.StartsWith("error: ", cli.Stderr.ToString());
    }

    [Theory]
    [InlineData("--help")]
    [InlineData("build", "--help")]
    [InlineData("patch", "-h")]
    public async Task Help_Exit0_ToStdout(params string[] args)
    {
        var cli = new CliHarness();

        Assert.Equal(ExitCodes.Success, await cli.RunAsync(args));

        Assert.Contains("Usage:", cli.Stdout.ToString());
        Assert.Empty(cli.Services.Requests);
    }

    [Fact]
    public async Task Help_HidesAliases()
    {
        var cli = new CliHarness();

        await cli.RunAsync("build", "--help");
        await cli.RunAsync("patch", "--help");

        var help = cli.Stdout.ToString();
        Assert.Contains("--source", help);
        Assert.Contains("--install", help);
        Assert.DoesNotContain("--input", help);
        Assert.DoesNotContain("--path", help);
    }

    [Fact]
    public async Task NoArgs_NoTerminal_PrintsHelp_Exit0()
    {
        var cli = new CliHarness();

        Assert.Equal(ExitCodes.Success, await cli.RunAsync());

        var help = cli.Stdout.ToString();
        foreach (var name in Surface) Assert.Contains(name, help);
    }

    [Fact]
    public async Task NoArgs_Terminal_LaunchesTui_WithWorkspaceFlag()
    {
        var cli = new CliHarness();
        string? launched = "not launched";
        cli.Host = cli.Terminal() with { LaunchTui = (_, ws, _) => { launched = ws; return Task.FromResult(0); } };

        Assert.Equal(ExitCodes.Success, await cli.RunAsync());
        Assert.Null(launched);

        Assert.Equal(ExitCodes.Success, await cli.RunAsync("-w", "some/ws"));
        Assert.Equal("some/ws", launched);
    }

    [Fact]
    public async Task NoArgs_Terminal_CiTrue_PrintsHelpInstead()
    {
        var cli = new CliHarness();
        cli.Host = cli.Terminal() with { LaunchTui = (_, _, _) => throw new InvalidOperationException("TUI launched") };
        cli.Environment["CI"] = "true";

        Assert.Equal(ExitCodes.Success, await cli.RunAsync());
        Assert.Contains("Usage:", cli.Stdout.ToString());
    }

    [Fact]
    public void ExitCodes_AreDocumented()
    {
        var reference = File.ReadAllText(Path.Combine(RepoRoot(), "docs", "cli-reference.md"));

        foreach (var field in typeof(ExitCodes).GetFields(BindingFlags.Public | BindingFlags.Static))
        {
            Assert.Contains($"`{field.Name}`", reference);
            Assert.Contains($"| {field.GetValue(null)} |", reference);
        }
    }

    [Fact]
    public void EveryVisibleOption_IsDocumented()
    {
        var reference = File.ReadAllText(Path.Combine(RepoRoot(), "docs", "cli-reference.md"));

        var commands = Root().Subcommands.SelectMany(c => c.Subcommands.Select(sub => ($"{c.Name} {sub.Name}", sub)).Prepend((c.Name, c)));
        foreach (var (name, command) in commands)
        {
            Assert.Contains($"`patchsync {name}", reference);
            foreach (var option in command.Options.Where(o => !o.Hidden))
                Assert.True(reference.Contains($"`{option.Name}", StringComparison.Ordinal), $"{name} {option.Name} is not documented");
        }
    }

    [Fact]
    public void Services_NeverWriteToTheConsole()
    {
        var services = Path.Combine(RepoRoot(), "PatchSync.CLI", "Services");
        var offenders = Directory.EnumerateFiles(services, "*.cs", SearchOption.AllDirectories)
            .Where(f => File.ReadAllLines(f).Any(line =>
                !line.TrimStart().StartsWith("//", StringComparison.Ordinal)
                && (line.Contains("Spectre", StringComparison.Ordinal) || line.Contains("AnsiConsole", StringComparison.Ordinal)
                    || line.Contains("Console.", StringComparison.Ordinal))))
            .Select(f => Path.GetRelativePath(services, f))
            .ToList();

        Assert.Empty(offenders);
    }

    internal static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "PatchSync.sln"))) return dir.FullName;
        }

        throw new InvalidOperationException("PatchSync.sln not found above the test output folder.");
    }
}
