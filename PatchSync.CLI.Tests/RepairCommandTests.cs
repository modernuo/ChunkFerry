using System.Text.Json;
using PatchSync.CLI.Build;
using PatchSync.CLI.Cdn;
using PatchSync.CLI.Commands;
using PatchSync.CLI.Workspace;
using PatchSync.Common.Manifest;
using PatchSync.SDK.Install;
using PatchSync.Tests.Infrastructure;
using Spectre.Console;

namespace PatchSync.CLI.Tests;

/// <summary>
/// <c>patchsync repair</c> against a real HTTP endpoint: restores damage, keeps player-modified files unless
/// <c>--restore-modified</c>, and maps bad arguments to exit code 2 without touching the install.
/// </summary>
/// <remarks>The commands write through the process-wide AnsiConsole, so this class runs alone.</remarks>
[Collection(SigningEnvironmentCollection.Name)]
public sealed class RepairCommandTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "patchsync_cli_repair_" + Guid.NewGuid().ToString("N"));
    private readonly IAnsiConsole _originalConsole = AnsiConsole.Console;
    private readonly StringWriter _output = new();
    private readonly TextWriter _writer;

    public RepairCommandTests()
    {
        // Results go to these writers (stdout and stderr together); help goes through AnsiConsole.
        _writer = TextWriter.Synchronized(_output);
        AnsiConsole.Console = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.No,
            ColorSystem = ColorSystemSupport.NoColors,
            Interactive = InteractionSupport.No,
            Out = new AnsiConsoleOutput(TextWriter.Synchronized(_output)),
        });
    }

    public void Dispose()
    {
        AnsiConsole.Console = _originalConsole;
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    private string TakeOutput()
    {
        lock (_output)
        {
            var text = _output.ToString();
            _output.GetStringBuilder().Clear();
            return text;
        }
    }

    private static readonly (string Path, byte[] Data)[] Files =
    [
        ("a.bin", ReleaseTestHelper.Random(300_000, 1)),
        ("data/b.bin", ReleaseTestHelper.Random(120_000, 2)),
        ("settings.ini", "volume=5"u8.ToArray()),
    ];

    /// <summary>Builds 1.0 (settings.ini is UpdateIfNotModified) and lays it out as published under {cdn}/prod/.</summary>
    private async Task<string> PublishAsync()
    {
        var ws = await ReleaseTestHelper.InitWorkspaceAsync(Path.Combine(_root, "ws"), "prod");
        await ReleaseTestHelper.BuildAsync(ws, "prod", "1.0", ReleaseTestHelper.WriteTree(Path.Combine(_root, "in"), Files));
        var edit = await new FileOperationsService(ws).SetStrategyAsync("prod", "1.0", "settings.ini", UpdateStrategy.UpdateIfNotModified);
        Assert.True(edit.Success, edit.Message);

        var cdnRoot = Path.Combine(_root, "cdn");
        var versionDir = ws.GetVersionPath("prod", "1.0");
        foreach (var file in Directory.GetFiles(versionDir, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(cdnRoot, "prod", "versions", "1.0", Path.GetRelativePath(versionDir, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }
        File.WriteAllText(Path.Combine(cdnRoot, "prod", "channel.json"), JsonSerializer.Serialize(new ChannelJson
        {
            ChannelId = "prod",
            Current = new ChannelVersionInfo { Version = "1.0", ManifestUrl = "versions/1.0/manifest.json" },
        }, WorkspaceJsonContext.Default.ChannelJson));
        return cdnRoot;
    }

    private static string InstallPath(string install, string path) =>
        Path.Combine(install, path.Replace('/', Path.DirectorySeparatorChar));

    private static void AssertInstalled(string install)
    {
        foreach (var (path, data) in Files)
            Assert.Equal(data, File.ReadAllBytes(InstallPath(install, path)));
    }

    [Fact]
    public async Task Repair_RestoresDeletedFile_ExitZero()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = new LoopbackCdnHost(new FakeCdn(await PublishAsync(), CdnRangeMode.MultiRange));
        var url = new Uri(host.BaseUrl, "prod/").ToString();
        var install = Path.Combine(_root, "install");

        Assert.Equal(0, await TestCli.RunAsync("patch", ["--url", url, "--install", install], _writer, ct));
        File.Delete(InstallPath(install, "data/b.bin"));
        TakeOutput();

        Assert.Equal(0, await TestCli.RunAsync("repair", ["--url", url, "--install", install], _writer, ct));

        var output = TakeOutput();
        Assert.Contains("Verified 3 managed files", output);
        Assert.Contains("Repaired 1", output);
        Assert.Contains("data/b.bin", output);
        Assert.Contains("Kept 0 player-modified", output);
        Assert.Contains("Deleted 0", output);
        AssertInstalled(install);
    }

    [Fact]
    public async Task Repair_PlayerModifiedFile_KeptWithReason_RestoredWithFlag()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = new LoopbackCdnHost(new FakeCdn(await PublishAsync(), CdnRangeMode.MultiRange));
        var url = new Uri(host.BaseUrl, "prod/").ToString();
        var install = Path.Combine(_root, "install");

        Assert.Equal(0, await TestCli.RunAsync("patch", ["--url", url, "--install", install], _writer, ct));
        var settings = InstallPath(install, "settings.ini");
        File.WriteAllText(settings, "volume=11");
        TakeOutput();

        Assert.Equal(0, await TestCli.RunAsync("repair", ["--url", url, "--install", install], _writer, ct));
        var output = TakeOutput();
        Assert.Contains("Kept 1 player-modified", output);
        Assert.Contains("settings.ini", output);
        Assert.Contains("modified by the player", output);
        Assert.Contains("--restore-modified", output);
        Assert.Equal("volume=11", File.ReadAllText(settings));

        Assert.Equal(0, await TestCli.RunAsync("repair", ["--url", url, "--install", install, "--restore-modified"], _writer, ct));
        output = TakeOutput();
        Assert.Contains("Repaired 1", output);
        Assert.Contains("settings.ini", output);
        Assert.Contains("Installation repaired.", output);
        AssertInstalled(install);
    }

    [Fact]
    public async Task Repair_InvalidUrl_ExitTwo_NoStateDirCreated()
    {
        var ct = TestContext.Current.CancellationToken;
        var install = Path.Combine(_root, "install");
        Directory.CreateDirectory(install);

        Assert.Equal(2, await TestCli.RunAsync("repair", ["--url", "ftp://example.invalid/prod/", "--install", install], _writer, ct));

        Assert.Contains("Invalid URL", TakeOutput());
        Assert.False(Directory.Exists(Path.Combine(install, InstallLayout.StateDirectory)));
        Assert.Empty(Directory.EnumerateFileSystemEntries(install));
    }

    [Fact]
    public async Task Repair_MissingInstallRoot_ExitTwo_CreatesNothing()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = new LoopbackCdnHost(new FakeCdn(await PublishAsync(), CdnRangeMode.MultiRange));
        var url = new Uri(host.BaseUrl, "prod/").ToString();
        var install = Path.Combine(_root, "not-installed");

        Assert.Equal(2, await TestCli.RunAsync("repair", ["--url", url, "--install", install], _writer, ct));

        var output = TakeOutput();
        Assert.Contains("Installation not found", output);
        Assert.Contains("use patch to install", output);
        Assert.False(Directory.Exists(install));
    }

    [Fact]
    public async Task Repair_MissingRequiredOption_ExitTwo()
    {
        var ct = TestContext.Current.CancellationToken;
        Assert.Equal(2, await TestCli.RunAsync("repair", ["--install", Path.Combine(_root, "x")], _writer, ct));
        Assert.Contains("--url", TakeOutput());
    }
}
