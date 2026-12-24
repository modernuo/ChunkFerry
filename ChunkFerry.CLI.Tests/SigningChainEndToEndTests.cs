using ChunkFerry.CLI.Commands;
using ChunkFerry.CLI.Signing;
using ChunkFerry.CLI.Workspace;
using ChunkFerry.Common.Signing;
using ChunkFerry.Tests.Infrastructure;
using Spectre.Console;

namespace ChunkFerry.CLI.Tests;

/// <summary>
/// The whole signing chain with no shortcut: key files saved by the key store, a signed workspace build, publish to an
/// upload target, the uploaded objects served over HTTP, and the CLI patch command trusting a public key file.
/// </summary>
/// <remarks>Publish reads CHUNKFERRY_SIGNING_KEY and both commands write through the global console: run alone.</remarks>
[Collection(SigningEnvironmentCollection.Name)]
public sealed class SigningChainEndToEndTests : IDisposable
{
    private const string Version = "1.0.0";
    private const string ManifestObject = "prod/versions/" + Version + "/manifest.json.zst";

    private static readonly (string Path, byte[] Data)[] Files =
    [
        ("client.exe", ReleaseTestHelper.Random(250_000, 11)),
        ("data/art.mul", ReleaseTestHelper.Random(180_000, 12)),
    ];

    private readonly string _root = Path.Combine(Path.GetTempPath(), "chunkferry_signchain_" + Guid.NewGuid().ToString("N"));
    private readonly string? _savedEnv = Environment.GetEnvironmentVariable(SigningKeyStore.EnvVar);
    private readonly IAnsiConsole _savedConsole = AnsiConsole.Console;
    private readonly StringWriter _output = new();
    private readonly TextWriter _writer;

    public SigningChainEndToEndTests()
    {
        Directory.CreateDirectory(_root);
        Environment.SetEnvironmentVariable(SigningKeyStore.EnvVar, null);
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
        AnsiConsole.Console = _savedConsole;
        Environment.SetEnvironmentVariable(SigningKeyStore.EnvVar, _savedEnv);
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    /// <summary>
    /// Generates one signing key per name, saved as plaintext PEM in the workspace, and configures the first as
    /// <c>keyPath</c> and the rest as <c>additionalKeyPaths</c>. Returns the keys' public PEM files, in order.
    /// </summary>
    private async Task<(WorkspaceManager Workspace, string[] PublicKeys, string[] KeyIds)> SignedWorkspaceAsync(params string[] keyNames)
    {
        var workspace = await ReleaseTestHelper.InitWorkspaceAsync(Path.Combine(_root, "ws"), "prod");
        var publicKeys = new string[keyNames.Length];
        var keyIds = new string[keyNames.Length];
        for (var i = 0; i < keyNames.Length; i++)
        {
            using var key = SigningKey.Generate();
            SigningKeyStore.Save(Path.Combine(workspace.WorkspacePath, keyNames[i]), key, plaintext: true);
            publicKeys[i] = WritePublicKey(key, keyNames[i] + ".pub.pem");
            keyIds[i] = key.KeyId;
        }

        var config = await workspace.LoadConfigAsync();
        config.Signing = new SigningConfig { KeyPath = keyNames[0], AdditionalKeyPaths = [.. keyNames[1..]] };
        await workspace.SaveConfigAsync(config);
        return (workspace, publicKeys, keyIds);
    }

    private string WritePublicKey(SigningKey key, string name)
    {
        var path = Path.Combine(_root, "trust", name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, key.ExportPublicKeyPem());
        return path;
    }

    /// <summary>Builds <see cref="Files"/> as <see cref="Version"/>, publishes it, and writes the uploaded objects to a CDN root.</summary>
    private async Task<string> BuildAndPublishAsync(WorkspaceManager workspace)
    {
        await ReleaseTestHelper.BuildAsync(workspace, "prod", Version, ReleaseTestHelper.WriteTree(Path.Combine(_root, "in"), Files));
        var target = new RecordingTarget();
        var published = await ReleaseTestHelper.PublishAsync(workspace, "prod", Version, target);
        Assert.True(published.Ok, published.Error?.Message);
        _signers = published.Data!.KeyIds;
        Assert.Contains(target.Log, e => e.Path == ManifestObject + ".sig");
        Assert.Contains(target.Log, e => e.Path == "prod/channel.json.sig");

        var cdnRoot = Path.Combine(_root, "cdn");
        target.WriteTo(cdnRoot);
        return cdnRoot;
    }

    private static string[] PatchArgs(string url, string install, string trustedKey) =>
        ["--url", url, "--install", install, "--trusted-key", trustedKey];

    private void AssertInstalled(string install)
    {
        foreach (var (path, data) in Files)
            Assert.Equal(data, File.ReadAllBytes(Path.Combine(install, path.Replace('/', Path.DirectorySeparatorChar))));
    }

    /// <summary>Every file under <paramref name="dir"/> with its bytes and write time.</summary>
    private static Dictionary<string, (byte[] Data, DateTime Modified)> Snapshot(string dir) =>
        Directory.GetFiles(dir, "*", SearchOption.AllDirectories)
            .ToDictionary(f => Path.GetRelativePath(dir, f), f => (File.ReadAllBytes(f), File.GetLastWriteTimeUtc(f)));

    /// <summary>The key ids the last publish signed with.</summary>
    private IReadOnlyList<string> _signers = [];

    private string TakeOutput()
    {
        lock (_output)
        {
            var text = string.Join(' ', _output.ToString().Split((char[])[' ', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries));
            _output.GetStringBuilder().Clear();
            return text;
        }
    }

    [Fact]
    public async Task Keygen_Build_Publish_Patch_Verifies_AndTamperedManifestIsRefused()
    {
        var ct = TestContext.Current.CancellationToken;
        var (workspace, publicKeys, keyIds) = await SignedWorkspaceAsync("signing.key");
        var cdnRoot = await BuildAndPublishAsync(workspace);
        TakeOutput();
        Assert.Equal([keyIds[0]], _signers);

        var cdn = new FakeCdn(cdnRoot, CdnRangeMode.MultiRange);
        await using var host = new LoopbackCdnHost(cdn);
        var url = new Uri(host.BaseUrl, "prod/").ToString();
        var install = Path.Combine(_root, "install");

        Assert.Equal(0, await TestCli.RunAsync("patch", PatchArgs(url, install, publicKeys[0]), _writer, ct));
        AssertInstalled(install);
        Assert.Contains($"Signature verified against trusted key(s) {keyIds[0]}", TakeOutput());
        Assert.Contains(cdn.Requests, r => r.Path == "prod/channel.json.sig");
        Assert.Contains(cdn.Requests, r => r.Path == ManifestObject + ".sig");

        // An install that is already current needs only the signed channel.json: it holds the verified release itself.
        var manifestRequests = cdn.Requests.Count(r => r.Path == ManifestObject);
        Assert.Equal(0, await TestCli.RunAsync("patch", PatchArgs(url, install, publicKeys[0]), _writer, ct));
        Assert.Equal(manifestRequests, cdn.Requests.Count(r => r.Path == ManifestObject));
        TakeOutput();
        File.Delete(Path.Combine(install, ".chunkferry", "release.bin")); // from here it needs the manifest

        // One flipped byte in the uploaded manifest: refused before the install is touched.
        var before = Snapshot(install);
        var manifest = Path.Combine(cdnRoot, "prod", "versions", Version, "manifest.json.zst");
        var bytes = File.ReadAllBytes(manifest);
        bytes[bytes.Length / 2] ^= 0x01;
        File.WriteAllBytes(manifest, bytes);

        Assert.Equal(4, await TestCli.RunAsync("patch", PatchArgs(url, install, publicKeys[0]), _writer, ct));
        var output = TakeOutput();
        Assert.Contains("Signature check of manifest.json.zst failed (Invalid)", output);
        Assert.Contains("the release may have been tampered with", output);
        var after = Snapshot(install);
        Assert.Equal(before.Keys.Order(), after.Keys.Order());
        foreach (var (path, (data, modified)) in before)
        {
            Assert.Equal(data, after[path].Data);
            Assert.Equal(modified, after[path].Modified);
        }
    }

    [Fact]
    public async Task Rotation_TwoWorkspaceKeys_ClientTrustingOnlyTheNewKey_Patches_UnrelatedKeyIsRefused()
    {
        var ct = TestContext.Current.CancellationToken;
        var (workspace, publicKeys, keyIds) = await SignedWorkspaceAsync("old.key", "new.key");
        var cdnRoot = await BuildAndPublishAsync(workspace);
        TakeOutput();
        Assert.Equal(keyIds, _signers);
        Assert.Equal(keyIds, SignatureEnvelope.Parse(File.ReadAllBytes(Path.Combine(cdnRoot, "prod", "versions", Version, "manifest.json.zst.sig")))
            .Select(e => e.KeyId));

        var cdn = new FakeCdn(cdnRoot, CdnRangeMode.MultiRange);
        await using var host = new LoopbackCdnHost(cdn);
        var url = new Uri(host.BaseUrl, "prod/").ToString();

        var install = Path.Combine(_root, "install");
        Assert.Equal(0, await TestCli.RunAsync("patch", PatchArgs(url, install, publicKeys[1]), _writer, ct));
        AssertInstalled(install);
        Assert.Contains($"Signature verified against trusted key(s) {keyIds[1]}", TakeOutput());

        using var unrelated = SigningKey.Generate();
        var refused = Path.Combine(_root, "refused");
        Assert.Equal(4, await TestCli.RunAsync("patch", PatchArgs(url, refused, WritePublicKey(unrelated, "unrelated.pub.pem")), _writer, ct));
        var output = TakeOutput();
        Assert.Contains("Signature check of channel.json failed (NoTrustedSignature)", output);
        Assert.Contains("signed by an untrusted key", output);
        Assert.False(Directory.Exists(refused));
    }
}
