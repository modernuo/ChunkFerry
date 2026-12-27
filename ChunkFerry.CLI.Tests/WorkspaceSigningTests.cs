using ChunkFerry.CLI.Services;
using System.Text.Json;
using ChunkFerry.CLI.Build;
using ChunkFerry.CLI.Commands;
using ChunkFerry.CLI.Signing;
using ChunkFerry.CLI.Workspace;
using ChunkFerry.Common.Manifest;
using ChunkFerry.Common.Release;
using ChunkFerry.Common.Signing;
using ChunkFerry.SDK.Release;
using ChunkFerry.SDK.Storage;

namespace ChunkFerry.CLI.Tests;

/// <summary>Tests that set <see cref="SigningKeyStore.EnvVar"/> run alone: the variable is process-wide.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class SigningEnvironmentCollection
{
    public const string Name = "SigningEnvironment";
}

/// <summary>A test verifier: what a signing client does, over the loader's storage (manifest path + ".sig").</summary>
internal sealed class TestSignatureVerifier(params TrustedKey[] trusted) : IManifestVerifier
{
    public async ValueTask VerifyAsync(ManifestVerificationContext context, CancellationToken ct)
    {
        await using var stream = await context.Storage.GetAsync(context.ManifestPath + ".sig", ct);
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer, ct);
        SignatureEnvelopeVerifier.Verify(context.ManifestBytes.Span, buffer.ToArray(), trusted);
    }
}

/// <summary>Workspace signing config (<see cref="WorkspaceSigning"/>), and build/promote/strategy-edit signature handling.</summary>
[Collection(SigningEnvironmentCollection.Name)]
public sealed class WorkspaceSigningTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "chunkferry_wssign_" + Guid.NewGuid().ToString("N"));
    private readonly string? _savedEnv = Environment.GetEnvironmentVariable(SigningKeyStore.EnvVar);

    public WorkspaceSigningTests()
    {
        Directory.CreateDirectory(_root);
        Environment.SetEnvironmentVariable(SigningKeyStore.EnvVar, null);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(SigningKeyStore.EnvVar, _savedEnv);
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    private static WorkspaceConfig Config(SigningConfig? signing) => new()
    {
        Project = new ProjectInfo { Name = "t", Id = "t" },
        Signing = signing,
    };

    private string SaveKey(string relativePath, out string keyId)
    {
        using var key = SigningKey.Generate();
        keyId = key.KeyId;
        SigningKeyStore.Save(Path.Combine(_root, relativePath), key, plaintext: true);
        return relativePath;
    }

    private string SavePublicKey(string relativePath, string keyRelativePath)
    {
        using var key = SigningKeyStore.Load(Path.Combine(_root, keyRelativePath));
        File.WriteAllText(Path.Combine(_root, relativePath), key.ExportPublicKeyPem());
        return relativePath;
    }

    [Fact]
    public void ResolveKeys_ReadsPathRelativeToWorkspace()
    {
        var path = SaveKey("keys/signing.key", out var id);
        var extra = SaveKey("keys/next.key", out var nextId);

        using var keys = WorkspaceSigning.ResolveKeys(Config(new SigningConfig { KeyPath = path, AdditionalKeyPaths = [extra] }), _root);

        Assert.True(keys.IsSigned);
        Assert.Equal([id, nextId], keys.KeyIds);
        Assert.Equal([id, nextId], keys.TrustedKeys.Select(k => k.KeyId));
    }

    [Fact]
    public void ResolveKeys_FallsBackToEnvVar()
    {
        using var envKey = SigningKey.Generate();
        Environment.SetEnvironmentVariable(SigningKeyStore.EnvVar, envKey.ExportPrivateKeyPem());

        // No signing section at all, and a section without keyPath: both use the variable.
        using (var keys = WorkspaceSigning.ResolveKeys(Config(null), _root))
            Assert.Equal([envKey.KeyId], keys.KeyIds);
        using (var keys = WorkspaceSigning.ResolveKeys(Config(new SigningConfig()), _root))
            Assert.Equal([envKey.KeyId], keys.KeyIds);
    }

    [Fact]
    public void ResolveKeys_ConfiguredButUnreadable_Throws()
    {
        // Missing file.
        var missing = Assert.Throws<WorkspaceException>(() =>
            WorkspaceSigning.ResolveKeys(Config(new SigningConfig { KeyPath = "nope.key" }), _root));
        Assert.Contains("nope.key", missing.Message);

        // Not a key.
        File.WriteAllText(Path.Combine(_root, "garbage.key"), "not a key");
        Assert.Throws<WorkspaceException>(() =>
            WorkspaceSigning.ResolveKeys(Config(new SigningConfig { KeyPath = "garbage.key" }), _root));

        // Configured, no keyPath, no environment variable: never falls back to unsigned.
        var none = Assert.Throws<WorkspaceException>(() => WorkspaceSigning.ResolveKeys(Config(new SigningConfig()), _root));
        Assert.Contains(SigningKeyStore.EnvVar, none.Message);

        // An additional key that cannot load fails too.
        var good = SaveKey("good.key", out _);
        Assert.Throws<WorkspaceException>(() =>
            WorkspaceSigning.ResolveKeys(Config(new SigningConfig { KeyPath = good, AdditionalKeyPaths = ["missing.key"] }), _root));
    }

    [Fact]
    public void ResolveKeys_NothingConfigured_ReturnsEmpty()
    {
        using var keys = WorkspaceSigning.ResolveKeys(Config(null), _root);
        Assert.False(keys.IsSigned);
        Assert.Empty(keys);
        Assert.Empty(keys.TrustedKeys);
    }

    [Fact]
    public void ResolveKeys_TrustedKeys_MustIncludeASigningKey()
    {
        var signing = SaveKey("a.key", out var aId);
        var other = SaveKey("b.key", out _);
        var trustedA = SavePublicKey("a.pub.pem", signing);
        var trustedB = SavePublicKey("b.pub.pem", other);

        using (var keys = WorkspaceSigning.ResolveKeys(
                   Config(new SigningConfig { KeyPath = signing, TrustedKeyPaths = [trustedA, trustedB] }), _root))
            Assert.Equal(2, keys.TrustedKeys.Count);

        var ex = Assert.Throws<WorkspaceException>(() =>
            WorkspaceSigning.ResolveKeys(Config(new SigningConfig { KeyPath = signing, TrustedKeyPaths = [trustedB] }), _root));
        Assert.Contains(aId, ex.Message);
        Assert.DoesNotContain("BEGIN", ex.Message);
    }

    [Fact]
    public async Task Build_WithKey_WritesManifestSig_ThatLoadsThroughManifestLoader()
    {
        var workspace = await ReleaseTestHelper.InitWorkspaceAsync(Path.Combine(_root, "ws"), "prod");
        using var key = SigningKey.Generate();
        SigningKeyStore.Save(Path.Combine(workspace.WorkspacePath, "signing.key"), key, plaintext: true);
        var config = await workspace.LoadConfigAsync(TestContext.Current.CancellationToken);
        config.Signing = new SigningConfig { KeyPath = "signing.key" };
        await workspace.SaveConfigAsync(config, TestContext.Current.CancellationToken);

        var input = ReleaseTestHelper.WriteTree(Path.Combine(_root, "src"), ("a.bin", ReleaseTestHelper.Random(100_000, 1)));
        var outcome = await ReleaseTestHelper.BuildAsync(workspace, "prod", "1.0.0", input);

        Assert.Equal([key.KeyId], outcome.SignedBy);
        var versionDir = workspace.GetVersionPath("prod", "1.0.0");
        Assert.True(File.Exists(Path.Combine(versionDir, "manifest.json.zst.sig")));

        var loaded = await ManifestLoader.LoadAsync(new LocalStorageProvider(versionDir), "", "1.0.0",
            new TestSignatureVerifier(key.PublicKey), CancellationToken.None);
        Assert.Equal("1.0.0", loaded.Manifest.Version);

        // A different trusted key is rejected by the same path.
        using var stranger = SigningKey.Generate();
        await Assert.ThrowsAsync<ManifestSignatureException>(() => ManifestLoader.LoadAsync(new LocalStorageProvider(versionDir), "",
            "1.0.0", new TestSignatureVerifier(stranger.PublicKey), CancellationToken.None));
    }

    [Fact]
    public async Task Build_Unsigned_RemovesStaleSigFromEarlierBuild()
    {
        var workspace = await ReleaseTestHelper.InitWorkspaceAsync(Path.Combine(_root, "ws"), "prod");
        var input = ReleaseTestHelper.WriteTree(Path.Combine(_root, "src"), ("a.bin", ReleaseTestHelper.Random(50_000, 2)));
        await ReleaseTestHelper.BuildAsync(workspace, "prod", "1.0.0", input);
        var sig = workspace.GetManifestPath("prod", "1.0.0") + ".sig";
        File.WriteAllText(sig, "[]");

        var outcome = await ReleaseTestHelper.BuildAsync(workspace, "prod", "1.0.0", input);

        Assert.Empty(outcome.SignedBy);
        Assert.False(File.Exists(sig));
    }

    [Fact]
    public async Task Build_ConfiguredKeyMissing_FailsBeforeBuilding()
    {
        var workspace = await ReleaseTestHelper.InitWorkspaceAsync(Path.Combine(_root, "ws"), "prod");
        var config = await workspace.LoadConfigAsync(TestContext.Current.CancellationToken);
        config.Signing = new SigningConfig { KeyPath = "missing.key" };
        await workspace.SaveConfigAsync(config, TestContext.Current.CancellationToken);
        var input = ReleaseTestHelper.WriteTree(Path.Combine(_root, "src"), ("a.bin", ReleaseTestHelper.Random(50_000, 3)));

        await Assert.ThrowsAsync<WorkspaceException>(() => ReleaseTestHelper.BuildAsync(workspace, "prod", "1.0.0", input));
        Assert.False(Directory.Exists(workspace.GetVersionPath("prod", "1.0.0")));
    }

    [Fact]
    public async Task Promote_And_StrategyEdit_RemoveStaleSig()
    {
        var workspace = await ReleaseTestHelper.InitWorkspaceAsync(Path.Combine(_root, "ws"), "prod");
        var input = ReleaseTestHelper.WriteTree(Path.Combine(_root, "src"),
            ("a.bin", ReleaseTestHelper.Random(50_000, 4)), ("config.ini", "x=1"u8.ToArray()));
        await ReleaseTestHelper.BuildAsync(workspace, "prod", "1.0.0", input);
        var manifestPath = workspace.GetManifestPath("prod", "1.0.0");
        var sig = manifestPath + ".sig";

        // Strategy edit rewrites the manifest: the signature is removed.
        File.WriteAllText(sig, "[]");
        var result = await new FileOperationsService(workspace)
            .SetStrategyAsync("prod", "1.0.0", "config.ini", UpdateStrategy.CreateOnly, "test", TestContext.Current.CancellationToken);
        Assert.True(result.Success, result.Message);
        Assert.False(File.Exists(sig));

        // Promote that does not change the version keeps the (still valid) signature.
        File.WriteAllText(sig, "[]");
        await ReleaseBuilder.RewriteAsync(Path.GetDirectoryName(manifestPath)!, "1.0.0", null, null, TestContext.Current.CancellationToken);
        Assert.True(File.Exists(sig));

        // Promote that rewrites the version removes it.
        await ReleaseBuilder.RewriteAsync(Path.GetDirectoryName(manifestPath)!, "1.0.1", null, null, TestContext.Current.CancellationToken);
        Assert.False(File.Exists(sig));
    }

    [Fact]
    public async Task WorkspaceGitignore_ExcludesKeyFiles()
    {
        var workspace = await ReleaseTestHelper.InitWorkspaceAsync(Path.Combine(_root, "ws"), "prod");
        var lines = File.ReadAllLines(Path.Combine(workspace.WorkspacePath, ".gitignore")).Select(l => l.Trim());
        Assert.Contains("*.key", lines);
    }
}
