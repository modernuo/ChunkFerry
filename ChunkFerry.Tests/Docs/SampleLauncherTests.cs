using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using ChunkFerry.Common.Manifest;
using ChunkFerry.Common.Release;
using ChunkFerry.Common.Signing;
using ChunkFerry.SDK.Engine;
using ChunkFerry.SDK.Install;
using ChunkFerry.SDK.Storage;
using ChunkFerry.Tests.Infrastructure;

namespace ChunkFerry.Tests.Docs;

/// <summary>
/// Runs samples/MinimalLauncher end to end against a signed release in a local channel folder (the CLI's quickstart
/// layout: <c>channel.json</c> + <c>versions/{version}/</c>, each signed).
/// </summary>
public sealed partial class SampleLauncherTests : IDisposable
{
    private const string Version = "1.0.0";

    private readonly ReleaseFixture _fx = new();
    private readonly SigningKey _key = SigningKey.Generate();
    private readonly string _install;

    public SampleLauncherTests() => _install = Path.Combine(_fx.Tree.Root, "install");

    public void Dispose()
    {
        _key.Dispose();
        _fx.Dispose();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string PublicKeyBase64 => Convert.ToBase64String(_key.PublicKey.Spki.Span);

    private string ManifestFile => Path.Combine(_fx.VersionDirectory(Version), "manifest.json.zst");

    private async Task PublishAsync(int files = 3, int size = 5000)
    {
        for (var i = 0; i < files; i++)
            _fx.Tree.Add($"data/file{i}.bin", TestTrees.Random(size, i + 1));
        _fx.Tree.Add("readme.txt", "hello\n"u8.ToArray());
        await _fx.BuildAsync(Version);
        var channel = Path.Combine(_fx.CdnRoot, "channel.json");
        File.WriteAllText(channel, Client.ChannelTests.Channel(Version, Client.ChannelTests.ManifestSha(_fx.VersionDirectory(Version))));
        Sign(channel);
        Sign(ManifestFile);
    }

    private void Sign(string path) =>
        File.WriteAllBytes(path + ".sig", SignatureEnvelope.Serialize([EnvelopeSigner.Sign(File.ReadAllBytes(path), _key)]));

    private async Task<(int ExitCode, string Output)> RunAsync(TextWriter? output = null, CancellationToken ct = default, params string[] extra)
    {
        var writer = output ?? new StringWriter();
        var code = await MinimalLauncher.Program.RunAsync([_fx.CdnRoot, _install, PublicKeyBase64, "--channel-id", "prod", .. extra], writer,
            ct == default ? Ct : ct);
        return (code, writer.ToString()!);
    }

    private void AssertTreeMatchesSource()
    {
        var source = Directory.GetFiles(_fx.Tree.Source, "*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(_fx.Tree.Source, f)).Order().ToArray();
        var installed = Directory.GetFiles(_install, "*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(_install, f))
            .Where(f => !f.StartsWith(".chunkferry", StringComparison.Ordinal)).Order().ToArray();
        Assert.Equal(source, installed);
        foreach (var file in source)
            Assert.Equal(File.ReadAllBytes(Path.Combine(_fx.Tree.Source, file)), File.ReadAllBytes(Path.Combine(_install, file)));
    }

    [Fact]
    public async Task SampleLauncher_PatchesFromLocalRelease()
    {
        await PublishAsync();

        var (code, output) = await RunAsync(ct: Ct);

        Assert.True(code == 0, output);
        Assert.Contains($"Updated to {Version}", output);
        AssertTreeMatchesSource();
    }

    [Fact]
    public async Task SampleLauncher_AcceptsFileUri_AndMultiRangeFlag()
    {
        await PublishAsync();
        var writer = new StringWriter();

        var code = await MinimalLauncher.Program.RunAsync(
            [new Uri(_fx.CdnRoot).AbsoluteUri, _install, PublicKeyBase64, "--multi-range"], writer, Ct);

        Assert.True(code == 0, writer.ToString());
        AssertTreeMatchesSource();
    }

    [Fact]
    public async Task SampleLauncher_SecondRun_IsUpToDate()
    {
        await PublishAsync();
        Assert.Equal(0, (await RunAsync(ct: Ct)).ExitCode);

        var (code, output) = await RunAsync(ct: Ct);

        Assert.True(code == 0, output);
        Assert.Contains($"Already up to date ({Version})", output);
        AssertTreeMatchesSource();
    }

    [Fact]
    public async Task SampleLauncher_TamperedManifestSignature_Returns4_AndWritesNothing()
    {
        await PublishAsync();
        var sig = File.ReadAllBytes(ManifestFile + ".sig");
        sig[sig.Length / 2] ^= 0x01;
        File.WriteAllBytes(ManifestFile + ".sig", sig);

        var (code, output) = await RunAsync(ct: Ct);

        Assert.Equal(4, code);
        Assert.Contains("update rejected: signature", output);
        Assert.False(Directory.Exists(_install)); // rejected before the install folder was touched
    }

    [Fact]
    public async Task SampleLauncher_UntrustedChannel_Returns4()
    {
        await PublishAsync();
        using var other = SigningKey.Generate();
        var writer = new StringWriter();

        var code = await MinimalLauncher.Program.RunAsync(
            [_fx.CdnRoot, _install, Convert.ToBase64String(other.PublicKey.Spki.Span)], writer, Ct);

        Assert.Equal(4, code);
        Assert.Contains("update rejected: signature", writer.ToString());
    }

    [Fact]
    public async Task SampleLauncher_Cancelled_Returns130_AndNextRunResumes()
    {
        await PublishAsync(files: 8, size: 40_000);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        // Cancel mid-download, the way Ctrl+C cancels the launcher's token. The download is far below the 16 MiB / 2 s
        // checkpoint thresholds; the engine checkpoints what was delivered when it is cancelled.
        var cancelling = new CancelOnProgress(cts, line => DownloadPercent().Match(line) is { Success: true } m &&
                                                           int.Parse(m.Groups[1].Value) is >= 30 and < 90);

        var (code, output) = await RunAsync(cancelling, cts.Token);

        Assert.True(code == 130, output);
        Assert.Contains("cancelled", output);
        Assert.DoesNotContain("Verifying", output); // stopped during the download

        var (rerun, rerunOutput) = await RunAsync(ct: Ct);

        Assert.True(rerun == 0, rerunOutput);
        var resumed = long.Parse(ResumedBytes().Match(rerunOutput).Groups[1].Value);
        Assert.True(resumed > 0, rerunOutput);
        AssertTreeMatchesSource();
    }

    [Fact]
    public async Task SampleLauncher_EmptyKeyList_FailsClosed_AndPatchesNothing()
    {
        await PublishAsync();
        var writer = new StringWriter();

        var ex = await Assert.ThrowsAsync<ArgumentException>(() =>
            MinimalLauncher.Program.UpdateAsync(_fx.CdnRoot, _install, [], "prod", multiRange: false, writer, Ct));

        Assert.False(Directory.Exists(_install)); // refused before anything was read or written
        Assert.Equal(3, MinimalLauncher.Program.DescribeFailure(ex, CancellationToken.None).ExitCode);
    }

    [Theory]
    [InlineData("""{"current":{"version":"../1.0.0"}}""")]
    [InlineData("""{"current":{}}""")]
    [InlineData("not json")]
    public async Task SampleLauncher_SignedButInvalidChannel_Returns4(string content)
    {
        await PublishAsync();
        var channel = Path.Combine(_fx.CdnRoot, "channel.json");
        File.WriteAllText(channel, content);
        Sign(channel);

        var (code, output) = await RunAsync(ct: Ct);

        Assert.True(code == 4, output);
        Assert.Contains("update rejected: invalid release: channel.json", output);
        Assert.False(Directory.Exists(_install));
    }

    [Fact]
    public async Task SampleLauncher_ChannelNamesMissingRelease_Returns1()
    {
        await PublishAsync();
        var channel = Path.Combine(_fx.CdnRoot, "channel.json");
        File.WriteAllText(channel, Client.ChannelTests.Channel("9.9.9"));
        Sign(channel);

        var (code, output) = await RunAsync(ct: Ct);

        Assert.True(code == 1, output);
        Assert.Contains("not found:", output);
    }

    [Fact]
    public async Task SampleLauncher_ChannelOfAnotherId_Returns4_AndWritesNothing()
    {
        await PublishAsync();
        var channel = Path.Combine(_fx.CdnRoot, "channel.json");
        File.WriteAllText(channel, Client.ChannelTests.Channel(Version, Client.ChannelTests.ManifestSha(_fx.VersionDirectory(Version)),
            channelId: "beta"));
        Sign(channel);

        var (code, output) = await RunAsync(ct: Ct);

        Assert.True(code == 4, output);
        Assert.Contains("is for channel 'beta'", output);
        Assert.False(Directory.Exists(_install));
    }

    [Fact]
    public async Task SampleLauncher_NoChannelAtPath_Returns1()
    {
        var (code, output) = await RunAsync(ct: Ct); // the CDN root exists but holds no channel.json

        Assert.True(code == 1, output);
        Assert.Contains("not found:", output);
    }

    [Fact]
    public async Task SampleLauncher_UpdateRefused_InstalledGameStaysPlayable()
    {
        await PublishAsync();
        Assert.Equal(0, (await RunAsync(ct: Ct)).ExitCode);
        File.WriteAllText(Path.Combine(_fx.CdnRoot, "channel.json"), Client.ChannelTests.Channel("6.6.6")); // not signed

        var (code, output) = await RunAsync(ct: Ct);

        Assert.True(code == 4, output);
        Assert.Contains($"You can still play: version {Version} is installed.", output);
        // Players are sent only to the address built into the launcher.
        Assert.Contains(MinimalLauncher.Program.OfficialDownloadPage, output);
        AssertTreeMatchesSource();
    }

    [Fact]
    public async Task SampleLauncher_ChannelUnavailable_InstalledGameStaysPlayable()
    {
        await PublishAsync();
        Assert.Equal(0, (await RunAsync(ct: Ct)).ExitCode);
        File.Delete(Path.Combine(_fx.CdnRoot, "channel.json"));

        var (code, output) = await RunAsync(ct: Ct);

        Assert.True(code == 1, output);
        Assert.Contains("You can still play", output);
        Assert.DoesNotContain(MinimalLauncher.Program.OfficialDownloadPage, output);
    }

    [Fact]
    public async Task SampleLauncher_NothingInstalled_DoesNotOfferPlay()
    {
        var (_, output) = await RunAsync(ct: Ct);

        Assert.DoesNotContain("You can still play", output);
        Assert.False(Directory.Exists(_install));
    }

    [Fact]
    public async Task SampleLauncher_HalfAppliedUpdate_DoesNotOfferPlay()
    {
        await PublishAsync();
        Assert.Equal(0, (await RunAsync(ct: Ct)).ExitCode);
        File.WriteAllText(InstallLayout.JournalPath(_install), "{}");
        File.Delete(Path.Combine(_fx.CdnRoot, "channel.json"));

        var (_, output) = await RunAsync(ct: Ct);

        Assert.DoesNotContain("You can still play", output);
    }

    [Fact]
    public async Task SampleLauncher_AnotherUpdateRunning_DoesNotOfferPlay()
    {
        await PublishAsync();
        Assert.Equal(0, (await RunAsync(ct: Ct)).ExitCode);
        using var held = InstallLock.Acquire(_install);

        var (code, output) = await RunAsync(ct: Ct);

        Assert.True(code == 1, output);
        Assert.DoesNotContain("You can still play", output);
    }

    public static TheoryData<Exception, int> Failures() => new()
    {
        { new HttpRequestException("404", null, HttpStatusCode.NotFound), 1 },
        { new FileNotFoundException("missing"), 1 },
        { new InstallLockedException("locked"), 1 },
        { new InvalidOperationException("boom"), 1 },
        { new ManifestSignatureException(SignatureFailure.Invalid, "bad"), 4 },
        { new ManifestVerificationException("bad"), 4 },
        { new InvalidReleaseException("bad"), 4 },
        { new UnsafeManifestPathException("../x", "dot segment"), 4 },
        { new PatchVerificationException("a.bin"), 4 },
        { new ChunkIntegrityException(3, "bad chunk"), 4 },
        { new PatchDownloadException(2, new IOException("reset")), 5 },
        { new HttpRequestException("reset"), 5 },
        { new RangeNotSatisfiedException("no 206"), 5 },
        { new TaskCanceledException("timeout"), 5 },
    };

    [Theory]
    [MemberData(nameof(Failures))]
    public void SampleLauncher_DescribeFailure_MapsLikeTheCli(Exception ex, int exitCode)
    {
        var (code, message) = MinimalLauncher.Program.DescribeFailure(ex, CancellationToken.None);

        Assert.Equal(exitCode, code);
        Assert.False(string.IsNullOrWhiteSpace(message));
    }

    [Fact]
    public async Task SampleLauncher_BadArguments_Returns2()
    {
        var writer = new StringWriter();
        Assert.Equal(2, await MinimalLauncher.Program.RunAsync(["only-one"], writer, Ct));
        Assert.Contains("usage:", writer.ToString());
    }

    [GeneratedRegex(@"(\d+) bytes resumed")]
    private static partial Regex ResumedBytes();

    [GeneratedRegex(@"^Downloading (\d+)")]
    private static partial Regex DownloadPercent();

    /// <summary>Records output and cancels <paramref name="cts"/> the first time a line matches <paramref name="when"/>.</summary>
    private sealed class CancelOnProgress(CancellationTokenSource cts, Func<string, bool> when) : StringWriter
    {
        private readonly Lock _gate = new();

        public override Encoding Encoding => Encoding.UTF8;

        public override void WriteLine(string? value)
        {
            lock (_gate) base.WriteLine(value);
            if (value is not null && when(value)) cts.Cancel();
        }

        public override string ToString()
        {
            lock (_gate) return base.ToString();
        }
    }
}
