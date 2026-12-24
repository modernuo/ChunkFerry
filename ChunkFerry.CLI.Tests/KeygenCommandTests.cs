using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using ChunkFerry.CLI.Commands;
using ChunkFerry.CLI.Signing;
using ChunkFerry.Common.Signing;

namespace ChunkFerry.CLI.Tests;

// Sets CHUNKFERRY_SIGNING_KEY, which builds and publishes read: run alone.
[Collection(SigningEnvironmentCollection.Name)]
public class KeygenCommandTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"chunkferry_keygen_{Guid.NewGuid():N}");

    public KeygenCommandTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private string P(string name) => Path.Combine(_dir, name);

    private static int Run(string path, bool force, bool plaintext, out string output)
    {
        var sw = new StringWriter();
        string[] args = ["keygen", "--out", path, .. force ? ["--force"] : Array.Empty<string>(), .. plaintext ? ["--plaintext"] : Array.Empty<string>()];
        var code = TestCli.RunAsync(args, sw, new StringWriter(), TestContext.Current.CancellationToken).GetAwaiter().GetResult();
        output = sw.ToString();
        return code;
    }

    [Fact]
    public void Plaintext_WritesPem_PublicParses_KeyIdMatches_RoundTrips()
    {
        var path = P("k.key");
        Assert.Equal(0, Run(path, false, true, out var output));

        Assert.StartsWith("-----BEGIN PRIVATE KEY-----", File.ReadAllText(path));
        Assert.False(SigningKeyStore.IsDpapiProtected(path));
        var pub = TrustedKey.FromPem(File.ReadAllText(path + ".pub.pem"));
        Assert.Contains(pub.KeyId, output);
        using var loaded = SigningKeyStore.Load(path);
        Assert.Equal(pub.KeyId, loaded.KeyId);
    }

    [Fact]
    public void Dpapi_RoundTrips_AndHeaderIsDetected()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "DPAPI is Windows-only");
        var path = P("d.key");
        using var key = SigningKey.Generate();
        SigningKeyStore.Save(path, key, plaintext: false);

        Assert.True(SigningKeyStore.IsDpapiProtected(path));
        var raw = File.ReadAllBytes(path);
        Assert.DoesNotContain("PRIVATE KEY", Encoding.ASCII.GetString(raw));
        using var loaded = SigningKeyStore.Load(path);
        Assert.Equal(key.KeyId, loaded.KeyId);
    }

    [Fact]
    public void Dpapi_CorruptPayload_And_HeaderOnly_ThrowInvalidData()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "DPAPI is Windows-only");
        var path = P("c.key");
        using var key = SigningKey.Generate();
        SigningKeyStore.Save(path, key, plaintext: false);
        var raw = File.ReadAllBytes(path);
        raw[^5] ^= 0xFF;
        File.WriteAllBytes(path, raw);
        var ex = Assert.Throws<InvalidDataException>(() => SigningKeyStore.Load(path));
        Assert.Contains("could not be decrypted", ex.Message);

        File.WriteAllBytes(path, SigningKeyStore.DpapiHeader.ToArray());
        Assert.Throws<InvalidDataException>(() => SigningKeyStore.Load(path));
    }

    [Fact]
    public void Force_FailedWrite_KeepsOldKey_AndLeavesNoTempFiles()
    {
        var path = P("f.key");
        using var old = SigningKey.Generate();
        SigningKeyStore.Save(path, old, plaintext: true);
        var before = File.ReadAllBytes(path);
        using var fresh = SigningKey.Generate();
        if (OperatingSystem.IsWindows())
        {
            // Target is held open without sharing, so the final move fails.
            using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
                Assert.ThrowsAny<Exception>(() => SigningKeyStore.Save(path, fresh, plaintext: true, overwrite: true));
        }
        else
        {
            // POSIX renames ignore open handles; a read-only directory makes the write fail instead.
            var mode = File.GetUnixFileMode(_dir);
            File.SetUnixFileMode(_dir, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            try
            {
                if (Environment.UserName == "root") Assert.Skip("root ignores directory permissions");
                Assert.ThrowsAny<Exception>(() => SigningKeyStore.Save(path, fresh, plaintext: true, overwrite: true));
            }
            finally
            {
                File.SetUnixFileMode(_dir, mode);
            }
        }
        Assert.Equal(before, File.ReadAllBytes(path));
        Assert.Equal(["f.key"], Directory.GetFiles(_dir).Select(Path.GetFileName).Where(n => n!.StartsWith("f.key") || n.StartsWith(".f.key")));
    }

    [Fact]
    public void EnvVar_HoldingAPath_GivesHint()
    {
        var old = Environment.GetEnvironmentVariable(SigningKeyStore.EnvVar);
        try
        {
            Environment.SetEnvironmentVariable(SigningKeyStore.EnvVar, "C:/some/path.key");
            var ex = Assert.Throws<InvalidDataException>(() => SigningKeyStore.LoadFromEnvironment());
            Assert.Contains("PEM text", ex.Message);
        }
        finally { Environment.SetEnvironmentVariable(SigningKeyStore.EnvVar, old); }
    }

    [Fact]
    public void Dpapi_IsTheWindowsDefault_ForKeygen()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "DPAPI is Windows-only");
        Assert.Equal(0, Run(P("w.key"), false, false, out _));
        Assert.True(SigningKeyStore.IsDpapiProtected(P("w.key")));
    }

    [Fact]
    [UnsupportedOSPlatform("windows")]
    public void Unix_FileMode_Is0600()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Unix file modes");
        var path = P("u.key");
        Assert.Equal(0, Run(path, false, false, out _));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
    }

    [Fact]
    [UnsupportedOSPlatform("windows")]
    public void Unix_Load_WarnsWhenModeIsWiderThan0600()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Unix file modes");
        var path = P("w.key");
        using var key = SigningKey.Generate();
        SigningKeyStore.Save(path, key, plaintext: true);
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead);

        var warn = new StringWriter();
        using var _ = SigningKeyStore.Load(path, warn);
        Assert.Contains("should be 600", warn.ToString());
    }

    [Fact]
    public void RefusesOverwrite_WithoutForce_ThenSucceedsWithForce()
    {
        var path = P("o.key");
        Assert.Equal(0, Run(path, false, true, out _));
        var before = File.ReadAllBytes(path);

        Assert.Equal(1, Run(path, false, true, out _));
        Assert.Equal(before, File.ReadAllBytes(path));

        Assert.Equal(0, Run(path, true, true, out _));
        Assert.NotEqual(before, File.ReadAllBytes(path));
    }

    [Fact]
    public void Save_NeverOverwrites_WithoutOverwriteFlag()
    {
        var path = P("s.key");
        File.WriteAllText(path, "x");
        using var key = SigningKey.Generate();
        Assert.Throws<IOException>(() => SigningKeyStore.Save(path, key, plaintext: true));
        Assert.Equal("x", File.ReadAllText(path));
    }

    [Fact]
    public void Resolve_PrefersPath_ThenEnvPem()
    {
        var path = P("r.key");
        using var fileKey = SigningKey.Generate();
        using var envKey = SigningKey.Generate();
        SigningKeyStore.Save(path, fileKey, plaintext: true);

        var old = Environment.GetEnvironmentVariable(SigningKeyStore.EnvVar);
        try
        {
            Environment.SetEnvironmentVariable(SigningKeyStore.EnvVar, envKey.ExportPrivateKeyPem());
            using var fromEnv = SigningKeyStore.LoadFromEnvironment()!;
            Assert.Equal(envKey.KeyId, fromEnv.KeyId);
            using var resolvedEnv = SigningKeyStore.Resolve(null);
            Assert.Equal(envKey.KeyId, resolvedEnv.KeyId);
            using var resolvedPath = SigningKeyStore.Resolve(path);
            Assert.Equal(fileKey.KeyId, resolvedPath.KeyId);
        }
        finally
        {
            Environment.SetEnvironmentVariable(SigningKeyStore.EnvVar, old);
        }
    }

    [Fact]
    public void Resolve_Throws_WhenNothingConfigured()
    {
        var old = Environment.GetEnvironmentVariable(SigningKeyStore.EnvVar);
        try
        {
            Environment.SetEnvironmentVariable(SigningKeyStore.EnvVar, null);
            Assert.Null(SigningKeyStore.LoadFromEnvironment());
            var ex = Assert.Throws<InvalidOperationException>(() => SigningKeyStore.Resolve(null));
            Assert.Contains(SigningKeyStore.EnvVar, ex.Message);
        }
        finally
        {
            Environment.SetEnvironmentVariable(SigningKeyStore.EnvVar, old);
        }
    }

    [Fact]
    public void Output_ContainsKeyId_ButNoPrivateKeyMaterial()
    {
        Assert.Equal(0, Run(P("p.key"), false, true, out var output));
        using var key = SigningKeyStore.Load(P("p.key"));
        Assert.Contains(key.KeyId, output);
        Assert.DoesNotContain("PRIVATE KEY", output);
    }
}
