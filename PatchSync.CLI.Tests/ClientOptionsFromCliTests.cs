using PatchSync.CLI.Signing;
using PatchSync.Common.Signing;
using PatchSync.SDK.Client;
using PatchSync.SDK.Net;

namespace PatchSync.CLI.Tests;

/// <summary><see cref="CliTrust.Build"/>: the client commands' --trusted-key / --insecure-no-verify flags.</summary>
public sealed class ClientOptionsFromCliTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"patchsync_clitrust_{Guid.NewGuid():N}");
    private static readonly RetryPolicy Retry = new() { MaxAttempts = 2 };

    public ClientOptionsFromCliTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private string WritePublicKey(string name, out string keyId, bool der = false)
    {
        using var key = SigningKey.Generate();
        keyId = key.KeyId;
        var path = Path.Combine(_dir, name);
        if (der) File.WriteAllBytes(path, key.PublicKey.Spki.ToArray());
        else File.WriteAllText(path, key.ExportPublicKeyPem());
        return path;
    }

    [Fact]
    public void Build_WithKey_RequiresSignature()
    {
        var path = WritePublicKey("a.pub.pem", out var keyId);

        var options = CliTrust.Build([path], insecureNoVerify: false, Retry);

        Assert.True(options.RequireSignature);
        Assert.Equal(keyId, Assert.Single(options.TrustedKeys).KeyId);
        Assert.Same(Retry, options.Retry);
        using var client = new PatchSyncClient(new PatchSync.SDK.Storage.LocalStorageProvider(_dir), options); // constructs: keys present
    }

    [Fact]
    public void Build_SeveralKeys_PemAndDer_AllTrusted()
    {
        var a = WritePublicKey("a.pub.pem", out var aId);
        var b = WritePublicKey("b.der", out var bId, der: true);

        var options = CliTrust.Build([a, b], insecureNoVerify: false, Retry);

        Assert.Equal([aId, bId], options.TrustedKeys.Select(k => k.KeyId));
        Assert.True(options.RequireSignature);
    }

    [Fact]
    public void Build_InsecureFlag_DisablesRequirement()
    {
        var path = WritePublicKey("a.pub.pem", out _);

        Assert.False(CliTrust.Build([path], insecureNoVerify: true, Retry).RequireSignature);
        Assert.False(CliTrust.Build([], insecureNoVerify: true, Retry).RequireSignature);
    }

    [Fact]
    public void Build_BadKeyFile_ThrowsArgumentException_NamingThePath()
    {
        var garbage = Path.Combine(_dir, "garbage.pem");
        File.WriteAllText(garbage, "not a key");
        var missing = Path.Combine(_dir, "missing.pem");
        var huge = Path.Combine(_dir, "huge.pem");
        File.WriteAllBytes(huge, new byte[TrustedKey.MaxPemLength + 1]);
        using var priv = SigningKey.Generate();
        var privatePem = Path.Combine(_dir, "private.pem");
        File.WriteAllText(privatePem, priv.ExportPrivateKeyPem());

        foreach (var path in new[] { garbage, missing, huge, privatePem })
        {
            var ex = Assert.Throws<ArgumentException>(() => CliTrust.Build([path], insecureNoVerify: false, Retry));
            Assert.Contains(path, ex.Message);
            Assert.DoesNotContain("PRIVATE KEY-----", ex.Message);
        }
    }

    [Fact]
    public void Build_NoKeysNoFlag_OptsOutOfTheSdkDefaultExplicitly()
    {
        // The SDK requires a signature by default (a keyless client would throw); the CLI's keyless, flagless run stays
        // unverified as before (with the trust.unverified warning), so it must opt out itself.
        Assert.True(new PatchClientOptions().RequireSignature);

        var options = CliTrust.Build([], insecureNoVerify: false, Retry);

        Assert.Empty(options.TrustedKeys);
        Assert.False(options.RequireSignature);
        Assert.Null(options.ManifestVerifier);
        using var client = new PatchSyncClient(new PatchSync.SDK.Storage.LocalStorageProvider(_dir), options); // constructs: no keys needed
    }
}
