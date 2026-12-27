using ChunkFerry.CLI.Services;
using ChunkFerry.CLI.Signing;
using ChunkFerry.Common.Signing;

namespace ChunkFerry.CLI.Tests.Services;

/// <summary><c>key export</c> and <c>key import</c> through <see cref="KeyService"/>.</summary>
public sealed class KeyBackupTests : IDisposable
{
    private const string Password = "correct horse battery";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "chunkferry_kbak_" + Guid.NewGuid().ToString("N"));
    private readonly KeyService _service = new();

    public KeyBackupTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string P(params string[] parts) => Path.Combine([_root, .. parts]);

    private KeygenResult NewKey(string path, bool plaintext = false)
    {
        var result = _service.Keygen(new KeygenRequest(path, Plaintext: plaintext));
        Assert.True(result.Ok, result.Error?.Message);
        return result.Data!;
    }

    private Task<ServiceResult<KeyBackupResult>> Export(string keyPath, string backup, string password = Password, bool force = false) =>
        _service.ExportAsync(new KeyExportRequest(_root, backup, password, keyPath, force), Ct);

    private Task<ServiceResult<KeygenResult>> Import(string backup, string? output, string password = Password, bool force = false,
        bool plaintext = false, string? workspace = null) =>
        _service.ImportAsync(new KeyImportRequest(workspace ?? _root, backup, password, output, force, plaintext), Ct);

    private async Task<KeygenResult> ExportNewKeyAsync(string backup)
    {
        var key = NewKey(P("old-pc", "release.key"));
        var exported = await Export(key.PrivatePath, backup);
        Assert.True(exported.Ok, exported.Error?.Message);
        return key;
    }

    [Fact]
    public async Task ExportThenImport_RestoresTheSameKey_WithItsPublicKey()
    {
        var backup = P("usb", "release.keybackup");
        var key = await ExportNewKeyAsync(backup);

        var restored = await Import(backup, P("new-pc", "release.key"));

        Assert.True(restored.Ok, restored.Error?.Message);
        Assert.Equal(key.KeyId, restored.Data!.KeyId);
        Assert.Equal(key.PublicKeyBase64, restored.Data.PublicKeyBase64);
        Assert.Equal(OperatingSystem.IsWindows(), restored.Data.DpapiProtected);
        using var loaded = SigningKeyStore.Load(restored.Data.PrivatePath);
        Assert.Equal(key.KeyId, loaded.KeyId);
        Assert.Equal(key.KeyId, TrustedKey.FromPem(File.ReadAllText(restored.Data.PublicPemPath)).KeyId);
    }

    [Fact]
    public async Task Export_WritesAnEncryptedPem_ThatOnlyThePasswordOpens()
    {
        var backup = P("usb", "release.keybackup");
        await ExportNewKeyAsync(backup);

        var text = File.ReadAllText(backup);
        Assert.StartsWith("-----BEGIN ENCRYPTED PRIVATE KEY-----", text);
        // Standard PKCS#8: readable without ChunkFerry, so a backup outlives this tool.
        using var ecdsa = System.Security.Cryptography.ECDsa.Create();
        ecdsa.ImportFromEncryptedPem(text, Password);
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(backup));
    }

    // The same accent as one character and as a letter plus a combining accent: keyboards differ between systems.
    [Theory]
    [InlineData("correct horse caf\u00E9", "correct horse cafe\u0301")]
    [InlineData("correct horse cafe\u0301", "correct horse caf\u00E9")]
    public async Task AccentedPassword_OpensTheBackup_InEitherEncoding(string exported, string typed)
    {
        var backup = P("usb", "release.keybackup");
        var key = NewKey(P("old-pc", "release.key"));
        Assert.True((await Export(key.PrivatePath, backup, exported)).Ok);

        // Not string.Normalize: it does nothing in the CLI, which has InvariantGlobalization.
        using (var ecdsa = System.Security.Cryptography.ECDsa.Create())
            ecdsa.ImportFromEncryptedPem(File.ReadAllText(backup), "correct horse cafe\u0301");
        var restored = await Import(backup, P("new-pc", "release.key"), typed);

        Assert.True(restored.Ok, restored.Error?.Message);
        Assert.Equal(key.KeyId, restored.Data!.KeyId);
    }

    [Fact]
    public void BackupEncryptedWithThePasswordAsTyped_StillOpens()
    {
        const string password = "correct horse caf\u00E9";
        using var ecdsa = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
        var parameters = new System.Security.Cryptography.PbeParameters(System.Security.Cryptography.PbeEncryptionAlgorithm.Aes256Cbc,
            System.Security.Cryptography.HashAlgorithmName.SHA256, 1000);
        File.WriteAllText(P("old.keybackup"), ecdsa.ExportEncryptedPkcs8PrivateKeyPem(password, parameters));

        using var key = KeyBackup.Decrypt(P("old.keybackup"), password);

        Assert.Equal(ecdsa.ExportSubjectPublicKeyInfo(), key.PublicKey.Spki.ToArray());
    }

    [Fact]
    public async Task Import_WrongPassword_Refused_WritesNothing()
    {
        var backup = P("usb", "release.keybackup");
        await ExportNewKeyAsync(backup);

        var result = await Import(backup, P("new-pc", "release.key"), "wrong horse battery");

        Assert.Equal("key.backupUnreadable", result.Error!.Code);
        Assert.Equal(ExitCodes.VerificationFailed, result.ExitCode);
        Assert.False(Directory.Exists(P("new-pc")));
    }

    [Theory]
    [InlineData("not a backup")]
    [InlineData("-----BEGIN ENCRYPTED PRIVATE KEY-----\nAAAA\n-----END ENCRYPTED PRIVATE KEY-----")]
    [InlineData("")]
    public async Task Import_NotABackup_Refused(string content)
    {
        File.WriteAllText(P("bad.keybackup"), content);

        var result = await Import(P("bad.keybackup"), P("k.key"));

        Assert.Equal("key.backupUnreadable", result.Error!.Code);
        Assert.False(File.Exists(P("k.key")));
    }

    [Fact]
    public async Task Import_MissingOrOversizedBackup_Refused()
    {
        Assert.Equal("key.backupUnreadable", (await Import(P("none.keybackup"), P("k.key"))).Error!.Code);

        File.WriteAllBytes(P("big.keybackup"), new byte[64 * 1024 + 1]);
        var result = await Import(P("big.keybackup"), P("k.key"));
        Assert.Equal("key.backupUnreadable", result.Error!.Code);
        Assert.Contains("65536", result.Error.Message);
    }

    [Fact]
    public async Task Export_ShortPassword_Refused()
    {
        var key = NewKey(P("release.key"));

        var result = await Export(key.PrivatePath, P("usb", "b.keybackup"), "elevenchars");

        Assert.Equal("key.passwordTooShort", result.Error!.Code);
        Assert.Equal(ExitCodes.Usage, result.ExitCode);
        Assert.False(File.Exists(P("usb", "b.keybackup")));
    }

    [Fact]
    public async Task Export_ExistingFile_KeptWithoutForce()
    {
        var key = NewKey(P("release.key"));
        File.WriteAllText(P("b.keybackup"), "another backup");

        var refused = await Export(key.PrivatePath, P("b.keybackup"));
        Assert.Equal("key.exists", refused.Error!.Code);
        Assert.Equal("another backup", File.ReadAllText(P("b.keybackup")));

        Assert.True((await Export(key.PrivatePath, P("b.keybackup"), force: true)).Ok);
    }

    [Theory]
    [InlineData("")]
    [InlineData(".pub.pem")]
    public async Task Export_OverTheKeyItself_RefusedEvenWithForce(string suffix)
    {
        var key = NewKey(P("release.key"));
        var before = File.ReadAllBytes(key.PrivatePath + suffix);

        var result = await Export(key.PrivatePath, key.PrivatePath + suffix, force: true);

        Assert.Equal("key.pathInvalid", result.Error!.Code);
        Assert.Equal(before, File.ReadAllBytes(key.PrivatePath + suffix));
    }

    [Fact]
    public async Task Export_BesideTheKey_WarnsThatBothAreLostTogether()
    {
        var key = NewKey(P("ws", "release.key"));

        var beside = await Export(key.PrivatePath, P("ws", "b.keybackup"));
        var elsewhere = await Export(key.PrivatePath, P("usb", "b.keybackup"));

        Assert.Equal("key.backupBesideKey", Assert.Single(beside.Warnings).Code);
        Assert.Empty(elsewhere.Warnings);
    }

    [Fact]
    public async Task Export_NoUsableKey_IsKeyUnavailable()
    {
        var result = await Export(P("missing.key"), P("b.keybackup"));

        Assert.Equal("signing.keyUnavailable", result.Error!.Code);
        Assert.Equal(ExitCodes.NotConfigured, result.ExitCode);
    }

    [Fact]
    public async Task Import_ExistingKey_KeptWithoutForce_ReplacedWithForce()
    {
        var backup = P("usb", "release.keybackup");
        var key = await ExportNewKeyAsync(backup);
        // A workspace copied from the old PC: its key file is there but this PC cannot decrypt it.
        Directory.CreateDirectory(P("new-pc"));
        File.WriteAllText(P("new-pc", "release.key"), "unreadable here");
        File.Copy(key.PublicPemPath, P("new-pc", "release.key.pub.pem"));

        var refused = await Import(backup, P("new-pc", "release.key"));
        Assert.Equal("key.exists", refused.Error!.Code);
        Assert.Equal("unreadable here", File.ReadAllText(P("new-pc", "release.key")));

        var forced = await Import(backup, P("new-pc", "release.key"), force: true);
        Assert.True(forced.Ok, forced.Error?.Message);
        using var loaded = SigningKeyStore.Load(P("new-pc", "release.key"));
        Assert.Equal(key.KeyId, loaded.KeyId);
    }

    [Fact]
    public async Task Import_OnlyTheMatchingPublicKeyIsThere_NeedsNoForce()
    {
        var backup = P("usb", "release.keybackup");
        var key = await ExportNewKeyAsync(backup);
        Directory.CreateDirectory(P("new-pc"));
        File.Copy(key.PublicPemPath, P("new-pc", "release.key.pub.pem"));

        Assert.True((await Import(backup, P("new-pc", "release.key"))).Ok);
    }

    [Fact]
    public async Task Import_OverAnotherKeyPair_RefusedEvenWithForce()
    {
        var backup = P("usb", "release.keybackup");
        await ExportNewKeyAsync(backup);
        var other = NewKey(P("new-pc", "release.key"));
        var before = File.ReadAllBytes(other.PrivatePath);

        var result = await Import(backup, other.PrivatePath, force: true);

        Assert.Equal("key.mismatch", result.Error!.Code);
        Assert.Contains(other.KeyId, result.Error.Message);
        Assert.Equal(before, File.ReadAllBytes(other.PrivatePath));
    }

    [Fact]
    public async Task Import_Plaintext_WritesAPortablePem()
    {
        var backup = P("usb", "release.keybackup");
        await ExportNewKeyAsync(backup);

        var result = await Import(backup, P("ci.key"), plaintext: true);

        Assert.False(result.Data!.DpapiProtected);
        Assert.StartsWith("-----BEGIN PRIVATE KEY-----", File.ReadAllText(P("ci.key")));
    }

    [Fact]
    public async Task NoPaths_UseTheWorkspacesConfiguredKey()
    {
        var workspace = P("shard");
        var init = await new WorkspaceService().InitAsync(new InitRequest(workspace, SigningKeyPath: "keys/shard.key"), null, Ct);
        Assert.True(init.Ok, init.Error?.Message);
        var key = NewKey(Path.Combine(workspace, "keys", "shard.key"));
        var backup = P("usb", "shard.keybackup");

        var exported = await _service.ExportAsync(new KeyExportRequest(Path.Combine(workspace, "channels"), backup, Password), Ct);

        Assert.True(exported.Ok, exported.Error?.Message);
        Assert.Equal((key.KeyId, key.PrivatePath), (exported.Data!.KeyId, exported.Data.KeyPath));

        File.Delete(key.PrivatePath);
        var restored = await Import(backup, output: null, workspace: workspace);
        Assert.True(restored.Ok, restored.Error?.Message);
        Assert.Equal(key.PrivatePath, restored.Data!.PrivatePath);
    }

    [Fact]
    public void Requests_NeverPrintThePassword()
    {
        Assert.DoesNotContain(Password, new KeyExportRequest(_root, "b", Password).ToString());
        Assert.DoesNotContain(Password, new KeyImportRequest(_root, "b", Password).ToString());
    }

    [Fact]
    public async Task SigningWithABackupFile_SaysToImportIt()
    {
        var backup = P("usb", "release.keybackup");
        await ExportNewKeyAsync(backup);

        var ex = Assert.Throws<InvalidDataException>(() => SigningKeyStore.Load(backup));

        Assert.Contains("chunkferry key import", ex.Message);
    }
}
