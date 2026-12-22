using System.Text;
using PatchSync.CLI.Commands;
using PatchSync.CLI.Signing;
using PatchSync.Common.Signing;

namespace PatchSync.CLI.Tests;

public class SignCommandTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"patchsync_sign_{Guid.NewGuid():N}");

    public SignCommandTests() => Directory.CreateDirectory(Path.Combine(_dir, "v", "1.0"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private string Manifest => Path.Combine(_dir, "v", "1.0", "manifest.json");
    private string Channel => Path.Combine(_dir, "channel.json");

    private string WriteManifest(string text = "{\"a\":1}\r\n")
    {
        File.WriteAllBytes(Manifest, Encoding.UTF8.GetBytes(text));
        return Manifest;
    }

    private static void AssertVerifies(string file, params SigningKey[] trusted) =>
        SignatureEnvelopeVerifier.Verify(File.ReadAllBytes(file), File.ReadAllBytes(file + ".sig"), trusted.Select(k => k.PublicKey).ToArray());

    [Fact]
    public void SignTree_WritesSigForManifestAndChannelJson()
    {
        WriteManifest();
        File.WriteAllText(Channel, "{}");
        File.WriteAllText(Path.Combine(_dir, "other.json"), "{}");
        using var key = SigningKey.Generate();

        var written = ArtifactSigner.SignTree(_dir, [key], add: false);

        Assert.Equal(2, written.Count);
        AssertVerifies(Manifest, key);
        AssertVerifies(Channel, key);
        Assert.False(File.Exists(Path.Combine(_dir, "other.json.sig")));
    }

    [Fact]
    public void SignFile_SignsExactBytes()
    {
        var file = WriteManifest("{\n  \"a\": 1\n}\r\n");
        using var key = SigningKey.Generate();
        ArtifactSigner.SignFile(file, [key], add: false);
        AssertVerifies(file, key);

        var bytes = File.ReadAllBytes(file);
        bytes[^3] ^= 1;
        File.WriteAllBytes(file, bytes);
        Assert.Throws<ManifestSignatureException>(() => AssertVerifies(file, key));
    }

    [Fact]
    public void SignFile_TwoKeys_ProducesTwoEntries_EachTrustedAlone()
    {
        var file = WriteManifest();
        using var a = SigningKey.Generate();
        using var b = SigningKey.Generate();
        ArtifactSigner.SignFile(file, [a, b], add: false);

        Assert.Equal(2, SignatureEnvelope.Parse(File.ReadAllBytes(file + ".sig")).Count);
        AssertVerifies(file, a);
        AssertVerifies(file, b);
    }

    [Fact]
    public void SignFile_Add_AppendsSecondKey_KeepsFirst()
    {
        var file = WriteManifest();
        using var a = SigningKey.Generate();
        using var b = SigningKey.Generate();
        ArtifactSigner.SignFile(file, [a], add: false);
        ArtifactSigner.SignFile(file, [b], add: true);

        Assert.Equal(2, SignatureEnvelope.Parse(File.ReadAllBytes(file + ".sig")).Count);
        AssertVerifies(file, a);
        AssertVerifies(file, b);
    }

    [Fact]
    public void SignFile_Add_SameKeyTwice_DoesNotDuplicate()
    {
        var file = WriteManifest();
        using var a = SigningKey.Generate();
        ArtifactSigner.SignFile(file, [a], add: true);
        ArtifactSigner.SignFile(file, [a], add: true);
        Assert.Single(SignatureEnvelope.Parse(File.ReadAllBytes(file + ".sig")));
    }

    [Fact]
    public void SignFile_Add_BeyondEightEntries_FailsClearly_AndLeavesSigUntouched()
    {
        var file = WriteManifest();
        var keys = Enumerable.Range(0, 8).Select(_ => SigningKey.Generate()).ToList();
        try
        {
            ArtifactSigner.SignFile(file, keys, add: false);
            var before = File.ReadAllBytes(file + ".sig");
            using var extra = SigningKey.Generate();
            var ex = Assert.Throws<InvalidOperationException>(() => ArtifactSigner.SignFile(file, [extra], add: true));
            Assert.Contains("limit", ex.Message);
            Assert.Equal(before, File.ReadAllBytes(file + ".sig"));
        }
        finally { keys.ForEach(k => k.Dispose()); }
    }

    [Fact]
    public void SignFile_Add_MalformedExistingSig_FailsWithoutOverwriting()
    {
        var file = WriteManifest();
        File.WriteAllText(file + ".sig", "not json");
        using var a = SigningKey.Generate();
        Assert.Throws<InvalidDataException>(() => ArtifactSigner.SignFile(file, [a], add: true));
        Assert.Equal("not json", File.ReadAllText(file + ".sig"));
    }

    [Fact]
    public void SignFile_NoAdd_ReplacesExisting()
    {
        var file = WriteManifest();
        using var a = SigningKey.Generate();
        using var b = SigningKey.Generate();
        ArtifactSigner.SignFile(file, [a], add: false);
        ArtifactSigner.SignFile(file, [b], add: false);

        AssertVerifies(file, b);
        Assert.Throws<ManifestSignatureException>(() => AssertVerifies(file, a));
    }

    [Fact]
    public void SignTree_NoTargets_ReturnsEmpty_AndCommandExits1()
    {
        using var key = SigningKey.Generate();
        Assert.Empty(ArtifactSigner.SignTree(_dir, [key], add: false));

        var keyFile = Path.Combine(_dir, "k.pem");
        SigningKeyStore.Save(keyFile, key, plaintext: true);
        var err = new StringWriter();
        Assert.Equal(1, TestCli.RunAsync(["sign", _dir, "--key", keyFile], new StringWriter(), err, TestContext.Current.CancellationToken)
            .GetAwaiter().GetResult());
        Assert.Contains("No manifest.json or channel.json", err.ToString());
    }

    [Fact]
    public void SignFile_FailureMidWrite_LeavesPreviousSigIntact_AndNoTempFile()
    {
        var file = WriteManifest();
        using var a = SigningKey.Generate();
        using var b = SigningKey.Generate();
        ArtifactSigner.SignFile(file, [a], add: false);
        var before = File.ReadAllBytes(file + ".sig");

        Assert.Throws<IOException>(() => ArtifactSigner.SignFile(file, [b], add: false,
            (_, _, _) => throw new IOException("simulated rename failure")));

        Assert.Equal(before, File.ReadAllBytes(file + ".sig"));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(file)!, "*.tmp"));
    }

    [Fact]
    public void SignFile_TempCleanupDenied_KeepsTheOriginalError()
    {
        var file = WriteManifest();
        using var a = SigningKey.Generate();
        string? temp = null;
        try
        {
            // A read-only temp file cannot be deleted on Windows (UnauthorizedAccessException); elsewhere a read-only
            // directory does the same. Either way the rename failure is what the caller sees.
            var ex = Assert.Throws<IOException>(() => ArtifactSigner.SignFile(file, [a], add: false, (source, _, _) =>
            {
                temp = source;
                File.SetAttributes(source, FileAttributes.ReadOnly);
                if (!OperatingSystem.IsWindows())
                    File.SetUnixFileMode(Path.GetDirectoryName(source)!, UnixFileMode.UserRead | UnixFileMode.UserExecute);
                throw new IOException("simulated rename failure");
            }));
            Assert.Equal("simulated rename failure", ex.Message);
        }
        finally
        {
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(Path.GetDirectoryName(file)!, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            if (temp is not null && File.Exists(temp))
            {
                File.SetAttributes(temp, FileAttributes.Normal);
                File.Delete(temp);
            }
        }
    }

    [Fact]
    public void SignFile_TargetIsDirectory_Fails_AndLeavesNoTempFile()
    {
        var file = WriteManifest();
        Directory.CreateDirectory(file + ".sig");
        using var a = SigningKey.Generate();
        Assert.ThrowsAny<Exception>(() => ArtifactSigner.SignFile(file, [a], add: false));
        Assert.True(Directory.Exists(file + ".sig"));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(file)!, "*.tmp"));
    }

    [Fact]
    public void Command_RepeatedKeyOptions_SignWithBothAndPrintKeyIdsOnly()
    {
        var file = WriteManifest();
        using var a = SigningKey.Generate();
        using var b = SigningKey.Generate();
        var ka = Path.Combine(_dir, "a.key");
        var kb = Path.Combine(_dir, "b.key");
        SigningKeyStore.Save(ka, a, plaintext: true);
        SigningKeyStore.Save(kb, b, plaintext: true);

        var output = new StringWriter();
        Assert.Equal(0, TestCli.RunAsync(["sign", "--key", ka, "-k", kb, file], output, new StringWriter(), TestContext.Current.CancellationToken)
            .GetAwaiter().GetResult());
        Assert.Contains(a.KeyId, output.ToString());
        Assert.Contains(b.KeyId, output.ToString());
        Assert.DoesNotContain("PRIVATE", output.ToString());
        AssertVerifies(file, a);
        AssertVerifies(file, b);
    }
}
