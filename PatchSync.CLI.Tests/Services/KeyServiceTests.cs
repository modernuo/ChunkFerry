using PatchSync.CLI.Publishing;
using PatchSync.CLI.Services;
using PatchSync.CLI.Signing;
using PatchSync.Common.Manifest;
using PatchSync.Common.Signing;

namespace PatchSync.CLI.Tests.Services;

/// <summary>keygen and sign through <see cref="KeyService"/> (P7 T4), plus the folder publish target.</summary>
public sealed class KeyServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "patchsync_ksvc_" + Guid.NewGuid().ToString("N"));
    private readonly KeyService _service = new();

    public KeyServiceTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private KeygenResult NewKey(string name)
    {
        var result = _service.Keygen(new KeygenRequest(Path.Combine(_root, name), Plaintext: true));
        Assert.True(result.Ok, result.Error?.Message);
        return result.Data!;
    }

    [Fact]
    public void DefaultKeyPath_InTheWorkspace_ElseRelative()
    {
        var workspace = Path.Combine(Path.GetTempPath(), "ws");

        Assert.Equal(Path.Combine(workspace, KeyService.DefaultKeyFile), KeyService.DefaultKeyPath(workspace));
        Assert.Equal(KeyService.DefaultKeyFile, KeyService.DefaultKeyPath(null));
        Assert.Equal(KeyService.DefaultKeyFile, KeyService.DefaultKeyPath(""));
    }

    [Fact]
    public void Keygen_WritesKeyAndPub_RefusesOverwriteWithoutForce()
    {
        var path = Path.Combine(_root, "keys dir é", "release.key");

        var first = _service.Keygen(new KeygenRequest(path, Plaintext: true));

        Assert.True(first.Ok, first.Error?.Message);
        var key = first.Data!;
        Assert.Equal(Path.GetFullPath(path), key.PrivatePath);
        Assert.Equal(key.PrivatePath + ".pub.pem", key.PublicPemPath);
        Assert.False(key.DpapiProtected);
        using (var loaded = SigningKeyStore.Load(key.PrivatePath))
            Assert.Equal(key.KeyId, loaded.KeyId);
        var trusted = TrustedKey.FromPem(File.ReadAllText(key.PublicPemPath));
        Assert.Equal(key.KeyId, trusted.KeyId);
        Assert.Equal(Convert.ToBase64String(trusted.Spki.Span), key.PublicKeyBase64);
        Assert.DoesNotContain("PRIVATE", key.PublicKeyBase64);

        var privateBefore = File.ReadAllBytes(key.PrivatePath);
        var again = _service.Keygen(new KeygenRequest(path, Plaintext: true));

        Assert.Equal(ExitCodes.Failure, again.ExitCode);
        Assert.Equal("keygen.exists", again.Error!.Code);
        Assert.Equal(privateBefore, File.ReadAllBytes(key.PrivatePath));

        var forced = _service.Keygen(new KeygenRequest(path, Force: true, Plaintext: true));

        Assert.True(forced.Ok, forced.Error?.Message);
        Assert.NotEqual(key.KeyId, forced.Data!.KeyId);
        Assert.Equal(forced.Data.KeyId, TrustedKey.FromPem(File.ReadAllText(key.PublicPemPath)).KeyId);
    }

    [Fact]
    public void Keygen_PublicKeyAlreadyThere_RefusedWithoutForce()
    {
        var path = Path.Combine(_root, "k.key");
        File.WriteAllText(path + ".pub.pem", "someone else's key");

        var result = _service.Keygen(new KeygenRequest(path, Plaintext: true));

        Assert.Equal("keygen.exists", result.Error!.Code);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task Sign_Add_AppendsSecondSignature()
    {
        var a = NewKey("a.key");
        var b = NewKey("b.key");
        var file = Path.Combine(_root, "release", "manifest.json");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, """{"version":"1.0.0"}""");

        var first = await _service.SignAsync(new SignRequest(file, [a.PrivatePath]), Ct);
        var second = await _service.SignAsync(new SignRequest(file, [b.PrivatePath], Add: true), Ct);

        Assert.True(first.Ok, first.Error?.Message);
        Assert.True(second.Ok, second.Error?.Message);
        Assert.Equal([file + ".sig"], second.Data!.Signed);
        Assert.Equal([b.KeyId], second.Data.KeyIds);
        var entries = SignatureEnvelope.Parse(File.ReadAllBytes(file + ".sig"));
        Assert.Equal([a.KeyId, b.KeyId], entries.Select(e => e.KeyId));
        foreach (var key in new[] { a, b })
            SignatureEnvelopeVerifier.Verify(File.ReadAllBytes(file), File.ReadAllBytes(file + ".sig"),
                [TrustedKey.FromPem(File.ReadAllText(key.PublicPemPath))]);
    }

    [Fact]
    public async Task Sign_NoTargets_Exit1()
    {
        var key = NewKey("a.key");
        var dir = Path.Combine(_root, "empty");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "other.json"), "{}");

        var result = await _service.SignAsync(new SignRequest(dir, [key.PrivatePath]), Ct);

        Assert.Equal(ExitCodes.Failure, result.ExitCode);
        Assert.Equal("sign.noTargets", result.Error!.Code);
    }

    [Fact]
    public async Task Sign_KeyCannotLoad_Exit3()
    {
        var file = Path.Combine(_root, "manifest.json");
        File.WriteAllText(file, "{}");

        var result = await _service.SignAsync(new SignRequest(file, [Path.Combine(_root, "missing.key")]), Ct);

        Assert.Equal(ExitCodes.NotConfigured, result.ExitCode);
        Assert.Equal("signing.keyUnavailable", result.Error!.Code);
        Assert.False(File.Exists(file + ".sig"));
    }

    [Fact]
    public async Task Sign_PathMissing_Exit1()
    {
        var result = await _service.SignAsync(new SignRequest(Path.Combine(_root, "nope"), []), Ct);

        Assert.Equal(ExitCodes.Failure, result.ExitCode);
        Assert.Equal("sign.pathNotFound", result.Error!.Code);
    }

    // ---- LocalDirectorySink ----

    [Fact]
    public async Task LocalDirectorySink_RefusesPathsOutsideItsFolder()
    {
        var sink = new LocalDirectorySink(Path.Combine(_root, "cdn"));

        await Assert.ThrowsAsync<UnsafeManifestPathException>(() =>
            sink.UploadBytesAsync("../escape.json", [1], "application/json", "no-cache", Ct));
        await Assert.ThrowsAsync<UnsafeManifestPathException>(() => sink.StatAsync("/abs/x", Ct));
        Assert.False(File.Exists(Path.Combine(_root, "escape.json")));
    }

    [Fact]
    public async Task LocalDirectorySink_RoundTripsObjects()
    {
        var sink = new LocalDirectorySink(Path.Combine(_root, "cdn"));

        Assert.Null(await sink.StatAsync("prod/channel.json", Ct));
        await sink.UploadBytesAsync("prod/channel.json", [1, 2, 3], "application/json", "no-cache", Ct);

        Assert.Equal(3, (await sink.StatAsync("prod/channel.json", Ct))!.Value.Size);
        Assert.Equal([1, 2, 3], await sink.ReadAsync("prod/channel.json", 10, Ct));
        await Assert.ThrowsAsync<IOException>(() => sink.ReadAsync("prod/channel.json", 2, Ct));
    }
}
