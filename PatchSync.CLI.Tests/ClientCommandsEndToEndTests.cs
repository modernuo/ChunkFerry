using System.Text.Json;
using PatchSync.CLI.Cdn;
using PatchSync.CLI.Commands;
using PatchSync.CLI.Signing;
using PatchSync.CLI.Workspace;
using PatchSync.Common.Signing;
using PatchSync.SDK.Install;
using PatchSync.Tests.Infrastructure;
using Spectre.Console;

namespace PatchSync.CLI.Tests;

/// <summary>
/// The CLI's patch / scan / verify / repair commands against a real HTTP endpoint: version from channel.json, engine v2,
/// exit codes (P7 table), and repair fixing in-place damage that verify finds and the chunk cache would otherwise hide.
/// </summary>
public sealed class ClientCommandsEndToEndTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "patchsync_cli_e2e_" + Guid.NewGuid().ToString("N"));
    private readonly IAnsiConsole _originalConsole = AnsiConsole.Console;
    private readonly StringWriter _output = new();
    private readonly TextWriter _writer;

    public ClientCommandsEndToEndTests()
    {
        // The commands write their results to these writers (stdout and stderr together); help goes through AnsiConsole.
        _writer = TextWriter.Synchronized(_output);
        // The commands write through AnsiConsole; capture it (no colours, no live progress) for the assertions.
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
    ];

    /// <summary>Builds 1.0 and lays it out as published: {cdn}/prod/channel.json and {cdn}/prod/versions/1.0/.</summary>
    private async Task<string> PublishAsync()
    {
        var ws = await ReleaseTestHelper.InitWorkspaceAsync(Path.Combine(_root, "ws"), "prod");
        await ReleaseTestHelper.BuildAsync(ws, "prod", "1.0", ReleaseTestHelper.WriteTree(Path.Combine(_root, "in"), Files));
        var cdnRoot = Path.Combine(_root, "cdn");
        var versionDir = ws.GetVersionPath("prod", "1.0");
        foreach (var file in Directory.GetFiles(versionDir, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(cdnRoot, "prod", "versions", "1.0", Path.GetRelativePath(versionDir, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }
        ReleaseTestHelper.WriteChannelJson(Path.Combine(cdnRoot, "prod"), "prod", "1.0");
        return cdnRoot;
    }

    private void AssertInstalled(string install)
    {
        foreach (var (path, data) in Files)
            Assert.Equal(data, File.ReadAllBytes(Path.Combine(install, path.Replace('/', Path.DirectorySeparatorChar))));
    }

    [Fact]
    public async Task Patch_Scan_Verify_Fix_RoundTrip()
    {
        var ct = TestContext.Current.CancellationToken;
        var cdn = new FakeCdn(await PublishAsync(), CdnRangeMode.MultiRange);
        await using var host = new LoopbackCdnHost(cdn);
        var url = new Uri(host.BaseUrl, "prod/").ToString();
        var install = Path.Combine(_root, "install");
        string[] Args(params string[] extra) => ["--allow-unsigned", "--url", url, "--path", install, .. extra];

        Assert.Equal(0, await TestCli.RunAsync("patch", Args("--multi-range", "true"), _writer, ct));
        AssertInstalled(install);
        Assert.Equal("1.0", (await InstallState.LoadAsync(install, ct)).State.Version);
        Assert.Equal(0, await TestCli.RunAsync("scan", Args(), _writer, ct)); // up to date

        // An old mtime makes a.bin's cache entry non-racy, so the next (no-op) patch caches its chunk list.
        var a = Path.Combine(install, "a.bin");
        var mtime = DateTime.UtcNow.AddHours(-1);
        File.SetLastWriteTimeUtc(a, mtime);
        Assert.Equal(0, await TestCli.RunAsync("patch", Args("--version", "1.0"), _writer, ct));

        // Damage in place, same size and mtime: only a full hash sees it.
        using (var fs = new FileStream(a, FileMode.Open, FileAccess.Write))
            fs.Write(ReleaseTestHelper.Random(500, 9));
        File.SetLastWriteTimeUtc(a, mtime);

        Assert.Equal(0, await TestCli.RunAsync("scan", Args(), _writer, ct)); // the cache hides it from the plan
        TakeOutput();
        Assert.Equal(6, await TestCli.RunAsync("verify", Args(), _writer, ct));
        var verify = TakeOutput();
        Assert.Contains("MISMATCH  a.bin", verify);
        Assert.Contains("hint: Run repair", verify);
        Assert.Equal(0, await TestCli.RunAsync("repair", Args(), _writer, ct));
        Assert.Contains("Installation repaired.", TakeOutput());
        AssertInstalled(install);
        Assert.Equal(0, await TestCli.RunAsync("verify", Args(), _writer, ct));
        Assert.Contains("All 2 files match 1.0.", TakeOutput());
    }

    [Fact]
    public async Task Errors_MapToDocumentedExitCodes()
    {
        var ct = TestContext.Current.CancellationToken;
        var cdn = new FakeCdn(await PublishAsync(), CdnRangeMode.MultiRange);
        await using var host = new LoopbackCdnHost(cdn);
        var url = new Uri(host.BaseUrl, "prod/").ToString();
        var install = Path.Combine(_root, "install");
        Directory.CreateDirectory(install);

        Assert.Equal(1, await TestCli.RunAsync("scan", ["--allow-unsigned", "--url", url, "--path", install, "--version", "9.9"], _writer, ct));
        Assert.Contains("no such release", TakeOutput()); // 404 for versions/9.9/manifest.json
        Assert.Equal(2, await TestCli.RunAsync("patch", ["--allow-unsigned", "--url", url, "--path", install, "--version", "../1.0"], _writer, ct));
        Assert.Contains("Invalid version '../1.0'", TakeOutput());
        Assert.Equal(1, await TestCli.RunAsync("patch", ["--allow-unsigned", "--url", host.BaseUrl.ToString(), "--path", install], _writer, ct));
        Assert.Contains("No channel.json", TakeOutput());
        using (InstallLock.Acquire(install))
            Assert.Equal(1, await TestCli.RunAsync("patch", ["--allow-unsigned", "--url", url, "--path", install], _writer, ct));
        Assert.Contains("is using this install", TakeOutput());
        Assert.False(File.Exists(Path.Combine(install, "a.bin")));
    }

    [Fact]
    public async Task Patch_ReleaseFailsToLoad_DoesNotCreateInstallDirectory()
    {
        var ct = TestContext.Current.CancellationToken;
        var cdn = new FakeCdn(await PublishAsync(), CdnRangeMode.MultiRange);
        await using var host = new LoopbackCdnHost(cdn);
        var url = new Uri(host.BaseUrl, "prod/").ToString();
        var install = Path.Combine(_root, "never-created");

        Assert.Equal(1, await TestCli.RunAsync("patch", ["--allow-unsigned", "--url", url, "--path", install, "--version", "9.9"], _writer, ct));
        Assert.Contains("no such release", TakeOutput());
        Assert.False(Directory.Exists(install));

        Assert.Equal(0, await TestCli.RunAsync("patch", ["--allow-unsigned", "--url", url, "--path", install], _writer, ct));
        AssertInstalled(install);
    }

    /// <summary>Signs prod/channel.json and prod/versions/1.0/manifest.json under <paramref name="cdnRoot"/> with <paramref name="key"/>.</summary>
    private static void SignPublished(string cdnRoot, SigningKey key)
    {
        ArtifactSigner.SignFile(Path.Combine(cdnRoot, "prod", "channel.json"), [key], add: false);
        ArtifactSigner.SignFile(Path.Combine(cdnRoot, "prod", "versions", "1.0", "manifest.json"), [key], add: false);
    }

    private string WriteTrustedKey(SigningKey key, string name)
    {
        var path = Path.Combine(_root, name);
        Directory.CreateDirectory(_root);
        File.WriteAllText(path, key.ExportPublicKeyPem());
        return path;
    }

    [Fact]
    public async Task TrustedKey_SignedRelease_Patches()
    {
        var ct = TestContext.Current.CancellationToken;
        using var key = SigningKey.Generate();
        var cdnRoot = await PublishAsync();
        SignPublished(cdnRoot, key);
        var cdn = new FakeCdn(cdnRoot, CdnRangeMode.MultiRange);
        await using var host = new LoopbackCdnHost(cdn);
        var url = new Uri(host.BaseUrl, "prod/").ToString();
        var install = Path.Combine(_root, "install");
        var trusted = WriteTrustedKey(key, "trusted.pub.pem");

        Assert.Equal(0, await TestCli.RunAsync("patch", ["--url", url, "--path", install, "--trusted-key", trusted], _writer, ct));
        AssertInstalled(install);
        Assert.Contains($"Signature verified against trusted key(s) {key.KeyId}", Flat(TakeOutput()));
        Assert.Contains(cdn.Requests, r => r.Path == "prod/channel.json.sig");
        Assert.Contains(cdn.Requests, r => r.Path == "prod/versions/1.0/manifest.json.sig");

        Assert.Equal(0, await TestCli.RunAsync("scan", ["--url", url, "--path", install, "--trusted-key", trusted], _writer, ct));
        Assert.Equal(0, await TestCli.RunAsync("verify", ["--url", url, "--path", install, "--trusted-key", trusted], _writer, ct));
    }

    [Fact]
    public async Task TrustedKey_UnsignedRelease_RefusedBeforeInstallIsTouched()
    {
        var ct = TestContext.Current.CancellationToken;
        using var key = SigningKey.Generate();
        var cdn = new FakeCdn(await PublishAsync(), CdnRangeMode.MultiRange);
        await using var host = new LoopbackCdnHost(cdn);
        var url = new Uri(host.BaseUrl, "prod/").ToString();
        var install = Path.Combine(_root, "never-created");
        var trusted = WriteTrustedKey(key, "trusted.pub.pem");

        Assert.Equal(4, await TestCli.RunAsync("patch", ["--url", url, "--path", install, "--trusted-key", trusted], _writer, ct));
        var output = Flat(TakeOutput());
        Assert.Contains("The release is not signed (channel.json.sig missing)", output);
        Assert.Contains("Signature check of channel.json failed (Missing); fetching again", output);
        Assert.False(Directory.Exists(install));
        // Re-fetched once (a publish may be in progress) before failing.
        Assert.Equal(2, cdn.Requests.Count(r => r.Path == "prod/channel.json.sig"));

        // With --version, channel.json is not read: the manifest's own signature is required.
        Assert.Equal(4, await TestCli.RunAsync("patch", ["--url", url, "--path", install, "--version", "1.0", "--trusted-key", trusted], _writer, ct));
        var versionOutput = Flat(TakeOutput());
        Assert.Contains("The release is not signed (versions/1.0/manifest.json.sig missing)", versionOutput);
        Assert.Contains("Signature check of manifest.json failed (Missing); fetching again", versionOutput);
        Assert.False(Directory.Exists(install));
    }

    [Fact]
    public async Task TrustedKey_UntrustedSigner_And_Tampered_ClearMessages()
    {
        var ct = TestContext.Current.CancellationToken;
        using var signer = SigningKey.Generate();
        using var other = SigningKey.Generate();
        var cdnRoot = await PublishAsync();
        SignPublished(cdnRoot, signer);
        var cdn = new FakeCdn(cdnRoot, CdnRangeMode.MultiRange);
        await using var host = new LoopbackCdnHost(cdn);
        var url = new Uri(host.BaseUrl, "prod/").ToString();
        var install = Path.Combine(_root, "install");
        Directory.CreateDirectory(install);

        Assert.Equal(4, await TestCli.RunAsync("scan", ["--url", url, "--path", install, "--trusted-key", WriteTrustedKey(other, "other.pub.pem")], _writer, ct));
        var untrusted = Flat(TakeOutput());
        Assert.Contains("signed by an untrusted key", untrusted);
        Assert.Contains(signer.KeyId, untrusted);

        // Tamper with the signed manifest after signing (same length, one byte changed).
        var manifest = Path.Combine(cdnRoot, "prod", "versions", "1.0", "manifest.json");
        var bytes = File.ReadAllBytes(manifest);
        bytes[^1] = bytes[^1] == (byte)'\n' ? (byte)' ' : (byte)'\n';
        File.WriteAllBytes(manifest, bytes);
        Assert.Equal(4, await TestCli.RunAsync("scan", ["--url", url, "--path", install, "--trusted-key", WriteTrustedKey(signer, "signer.pub.pem")], _writer, ct));
        Assert.Contains("the release may have been tampered with", Flat(TakeOutput()));
    }

    [Fact]
    public async Task TrustedKey_SignatureMissingOnFirstFetch_RefetchedOnce()
    {
        var ct = TestContext.Current.CancellationToken;
        using var key = SigningKey.Generate();
        var cdnRoot = await PublishAsync();
        SignPublished(cdnRoot, key);
        var cdn = new FakeCdn(cdnRoot, CdnRangeMode.MultiRange);
        var sigRequests = 0;
        // The publish window: manifest.json is up, its .sig is not yet.
        cdn.Faults = (r, _) => r.Path == "prod/versions/1.0/manifest.json.sig" && Interlocked.Increment(ref sigRequests) == 1
            ? new CdnFault.Status(System.Net.HttpStatusCode.NotFound)
            : null;
        await using var host = new LoopbackCdnHost(cdn);
        var url = new Uri(host.BaseUrl, "prod/").ToString();
        var install = Path.Combine(_root, "install");

        Assert.Equal(0, await TestCli.RunAsync("patch", ["--url", url, "--path", install, "--trusted-key", WriteTrustedKey(key, "k.pub.pem")], _writer, ct));
        AssertInstalled(install);
        Assert.Equal(2, sigRequests);
        Assert.Equal(2, cdn.Requests.Count(r => r.Path == "prod/channel.json"));
    }

    [Fact]
    public async Task NoTrustedKey_FailsClosed_AllowUnsigned_PrintsWarning()
    {
        var ct = TestContext.Current.CancellationToken;
        using var key = SigningKey.Generate();
        var cdn = new FakeCdn(await PublishAsync(), CdnRangeMode.MultiRange);
        await using var host = new LoopbackCdnHost(cdn);
        var url = new Uri(host.BaseUrl, "prod/").ToString();
        var install = Path.Combine(_root, "install");

        foreach (var command in new[] { "patch", "repair", "scan", "verify" })
        {
            Assert.Equal(3, await TestCli.RunAsync(command, ["--url", url, "--path", install], _writer, ct));
            Assert.Contains("No --trusted-key given", Flat(TakeOutput()));
        }
        Assert.Empty(cdn.Requests);
        Assert.False(Directory.Exists(install));

        Assert.Equal(0, await TestCli.RunAsync("patch", ["--allow-unsigned", "--url", url, "--path", install], _writer, ct));
        Assert.Contains("--allow-unsigned", Flat(TakeOutput()));
        Assert.DoesNotContain(cdn.Requests, r => r.Path.EndsWith(".sig", StringComparison.Ordinal));

        // --allow-unsigned wins over a trusted key: the unsigned release loads, with a warning.
        Assert.Equal(0, await TestCli.RunAsync("patch",
            ["--url", url, "--path", install, "--trusted-key", WriteTrustedKey(key, "k.pub.pem"), "--allow-unsigned"], _writer, ct));
        Assert.Contains("--allow-unsigned", Flat(TakeOutput()));
        Assert.DoesNotContain(cdn.Requests, r => r.Path.EndsWith(".sig", StringComparison.Ordinal));

        Assert.Equal(3, await TestCli.RunAsync("patch", ["--url", url, "--path", install, "--trusted-key", Path.Combine(_root, "nope.pem")], _writer, ct));
        Assert.Contains("nope.pem", Flat(TakeOutput()));
    }

    [Fact]
    public async Task InstallOption_AndPathAliases_AcceptedByAllFourCommands()
    {
        var ct = TestContext.Current.CancellationToken;
        var cdn = new FakeCdn(await PublishAsync(), CdnRangeMode.MultiRange);
        await using var host = new LoopbackCdnHost(cdn);
        var url = new Uri(host.BaseUrl, "prod/").ToString();
        var install = Path.Combine(_root, "install");

        // --install is the option; --path and -p are hidden aliases (R-14).
        Assert.Equal(0, await TestCli.RunAsync("patch", ["--allow-unsigned", "--url", url, "--install", install], _writer, ct));
        AssertInstalled(install);
        Assert.Equal(0, await TestCli.RunAsync("scan", ["--allow-unsigned", "--url", url, "--install", install], _writer, ct));
        Assert.Equal(0, await TestCli.RunAsync("verify", ["--allow-unsigned", "--url", url, "--install", install], _writer, ct));
        Assert.Equal(0, await TestCli.RunAsync("repair", ["--allow-unsigned", "--url", url, "--install", install], _writer, ct));
        Assert.Equal(0, await TestCli.RunAsync("scan", ["--allow-unsigned", "--url", url, "-p", install], _writer, ct));
        Assert.Equal(2, await TestCli.RunAsync("scan", ["--allow-unsigned", "--url", url], _writer, ct));
        Assert.Contains("Missing required option: --install", TakeOutput());

        foreach (var command in new[] { "patch", "scan", "verify", "repair" })
        {
            Assert.Equal(0, await TestCli.RunAsync(command, ["--allow-unsigned", "--url", url, "--install", install], _writer, ct));
            Assert.Equal(0, await TestCli.RunAsync(command, ["--allow-unsigned", "--url", url, "--path", install], _writer, ct));
            Assert.Equal(0, await TestCli.RunAsync(command, ["--allow-unsigned", "--url", url, "-p", install], _writer, ct));
        }
        AssertInstalled(install);
    }

    /// <summary>The console wraps long lines: the output with every run of whitespace collapsed to one space.</summary>
    private static string Flat(string text) =>
        string.Join(' ', text.Split((char[])[' ', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries));
}
