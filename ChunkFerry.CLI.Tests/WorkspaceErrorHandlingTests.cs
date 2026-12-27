using ChunkFerry.CLI.Workspace;

namespace ChunkFerry.CLI.Tests;

/// <summary>
/// No workspace, a corrupt <c>chunkferry.workspace.json</c>, or one that fails validation at load (here: an invalid
/// <c>defaults.managed</c> glob) gives a clean error and exit 3 from every workspace command, never a stack trace.
/// </summary>
public sealed class WorkspaceErrorHandlingTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "chunkferry_wserr_" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    public static TheoryData<string> WorkspaceCommands =>
    [
        "status",
        "build --version 1.0.0",
        "publish",
        "promote --from beta --version 1.0.0 --to prod --force",
        "republish 1.0.0 --as 1.0.2",
    ];

    private async Task<(int Exit, string Stdout, string Stderr)> RunAsync(string commandLine)
    {
        var args = commandLine.Split(' ');
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var exit = await TestCli.RunAsync([.. args, "--workspace", _root], stdout, stderr, TestContext.Current.CancellationToken);
        return (exit, stdout.ToString(), stderr.ToString());
    }

    [Theory]
    [MemberData(nameof(WorkspaceCommands))]
    public async Task InvalidManagedConfig_CleanMessage_ExitThree(string commandLine)
    {
        var ct = TestContext.Current.CancellationToken;
        var manager = await ReleaseTestHelper.InitWorkspaceAsync(_root, "prod", "beta");
        var config = await manager.LoadConfigAsync(ct);
        // '[' is not glob syntax; it is also Spectre markup, so the message must print verbatim.
        config.Defaults!.Managed = new ManagedConfig { Preset = "vanilla-uo", Exclude = ["[abc]"] };
        await manager.SaveConfigAsync(config, ct);

        var (exit, _, stderr) = await RunAsync(commandLine);

        Assert.Equal(3, exit);
        Assert.Contains("Invalid managed config", stderr);
        Assert.Contains("[abc]", stderr);
        Assert.DoesNotContain("   at ", stderr);
    }

    [Theory]
    [MemberData(nameof(WorkspaceCommands))]
    public async Task CorruptConfig_ExitThree_NamesTheFile(string commandLine)
    {
        Directory.CreateDirectory(_root);
        await File.WriteAllTextAsync(Path.Combine(_root, WorkspaceManager.WorkspaceConfigFileName), "{ not json",
            TestContext.Current.CancellationToken);

        var (exit, _, stderr) = await RunAsync(commandLine);

        Assert.Equal(3, exit);
        Assert.Contains(WorkspaceManager.WorkspaceConfigFileName, stderr);
        Assert.DoesNotContain("   at ", stderr);
    }

    [Theory]
    [MemberData(nameof(WorkspaceCommands))]
    public async Task NoWorkspace_ExitThree_NamesFolder_SaysInit(string commandLine)
    {
        Directory.CreateDirectory(_root);

        var (exit, _, stderr) = await RunAsync(commandLine);

        Assert.Equal(3, exit);
        Assert.Contains(_root, stderr);
        Assert.Contains("chunkferry init", stderr);
        Assert.DoesNotContain("   at ", stderr);
    }
}
