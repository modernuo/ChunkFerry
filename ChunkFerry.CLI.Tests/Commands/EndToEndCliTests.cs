using System.Text.Json;
using ChunkFerry.CLI.Tests;

namespace ChunkFerry.CLI.Tests.Commands;

/// <summary>Quickstart, patch and verify through the real command layer (real services, folder target, no network).</summary>
public sealed class EndToEndCliTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "chunkferry_cli_e2e2_" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    private static async Task<JsonElement> RunJsonAsync(int expectedExit, CancellationToken ct, params string[] args)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var exit = await TestCli.RunAsync(args, stdout, stderr, ct);
        Assert.True(exit == expectedExit, $"exit {exit} for `{string.Join(' ', args)}`: {stdout}{stderr}");
        using var doc = JsonDocument.Parse(stdout.ToString()); // stdout is exactly one JSON document
        Assert.Equal(expectedExit == 0, doc.RootElement.GetProperty("ok").GetBoolean());
        return doc.RootElement.Clone();
    }

    [Theory]
    [InlineData("--name", "Example")]
    [InlineData("--channels", "prod,preview")]
    [InlineData("--endpoint", "https://s3.example.org", "--bucket", "game", "--public-url", "https://cdn.example.org")]
    public async Task Quickstart_WithWorkspaceSettings_NextBuildUsesSavedSource(params string[] settings)
    {
        var ct = TestContext.Current.CancellationToken;
        var workspace = Path.Combine(_root, "workspace");
        var source = Directory.CreateDirectory(Path.Combine(_root, "game")).FullName;
        var target = "dir:" + Path.Combine(_root, "cdn");
        File.WriteAllText(Path.Combine(source, "readme.txt"), "first");

        await RunJsonAsync(0, ct, ["init", workspace, "--quickstart", .. settings, "--source", source, "--target", target, "--json"]);
        File.WriteAllText(Path.Combine(source, "update.txt"), "next");
        var build = await RunJsonAsync(0, ct, "build", "-w", workspace, "-v", "1.0.1", "--json");

        var data = build.GetProperty("data");
        Assert.Equal(source, data.GetProperty("inputPath").GetString());
        Assert.Equal(2, data.GetProperty("files").GetInt32());
        Assert.True(data.GetProperty("signed").GetBoolean());
    }

    [Fact]
    public async Task Quickstart_Then_Patch_Then_Verify_ThroughCliBuilder()
    {
        var ct = TestContext.Current.CancellationToken;
        var workspace = Path.Combine(_root, "workspace with space");
        var source = Path.Combine(_root, "source");
        var cdn = Path.Combine(_root, "cdn");
        var install = Path.Combine(_root, "install");
        Directory.CreateDirectory(Path.Combine(source, "data"));
        File.WriteAllBytes(Path.Combine(source, "a.bin"), ReleaseTestHelper.Random(200_000, 11));
        File.WriteAllBytes(Path.Combine(source, "data", "b.bin"), ReleaseTestHelper.Random(80_000, 12));
        File.WriteAllText(Path.Combine(source, "readme.txt"), "hello");

        var init = await RunJsonAsync(0, ct, "init", workspace, "--quickstart", "--source", source, "--target", "dir:" + cdn, "--json");
        var data = init.GetProperty("data");
        var channelUrl = data.GetProperty("channelUrl").GetString()!;
        var keyPath = data.GetProperty("keyPath").GetString()!;
        var publicKeyFile = keyPath + ".pub.pem";
        Assert.True(File.Exists(publicKeyFile));

        string[] player = ["--url", channelUrl, "--install", install, "--trusted-key", publicKeyFile, "--json"];
        var patch = await RunJsonAsync(0, ct, ["patch", .. player]);
        var payload = Directory.GetFiles(install, "*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(install, f).Replace(Path.DirectorySeparatorChar, '/'))
            .Where(f => !f.StartsWith(".chunkferry", StringComparison.Ordinal)).Order().ToArray();
        Assert.Equal(["a.bin", "data/b.bin", "readme.txt"], payload);
        Assert.Equal("1.0.0", patch.GetProperty("data").GetProperty("version").GetString());

        var verify = await RunJsonAsync(0, ct, ["verify", .. player]);
        Assert.Equal(3, verify.GetProperty("data").GetProperty("passed").GetInt32());

        File.WriteAllText(Path.Combine(install, "readme.txt"), "damaged");
        await RunJsonAsync(6, ct, ["verify", .. player]); // IntegrityMismatch
    }
}
