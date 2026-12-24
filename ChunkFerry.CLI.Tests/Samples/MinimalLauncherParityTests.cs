using System.Net;
using ChunkFerry.CLI.Cdn;
using ChunkFerry.CLI.Services;
using ChunkFerry.CLI.Tests.Services;
using ChunkFerry.Common.Signing;

namespace ChunkFerry.CLI.Tests.Samples;

/// <summary>samples/MinimalLauncher maps every client exception to the exit code the CLI uses for it.</summary>
public sealed class MinimalLauncherParityTests
{
    /// <summary>
    /// The CLI's own failure table, minus <see cref="ReleaseVersionException"/> (the CLI's wrapper for --version and
    /// channel.json errors; the sample sees the SDK's exceptions underneath it).
    /// </summary>
    public static TheoryData<Exception> ClientFailures()
    {
        var data = new TheoryData<Exception>();
        foreach (var row in PlayerToolsServiceTests.Failures())
        {
            var ex = (Exception)row.Data.Item1;
            if (ex is not ReleaseVersionException) data.Add(ex);
        }
        data.Add(new ManifestSignatureException(SignatureFailure.Invalid, "bad signature")); // -> 4 in both
        data.Add(new ManifestSignatureException(SignatureFailure.Missing, "no signature"));
        return data;
    }

    [Theory]
    [MemberData(nameof(ClientFailures))]
    public void Sample_ExitCode_MatchesCli(Exception ex)
    {
        var (cliExit, _) = PlayerToolsService.MapFailure(ex, "patch", CancellationToken.None);
        var (sampleExit, message) = MinimalLauncher.Program.DescribeFailure(ex, CancellationToken.None);

        Assert.Equal(cliExit, sampleExit);
        Assert.False(string.IsNullOrWhiteSpace(message));
    }

    [Fact]
    public void Sample_Cancelled_MatchesCli()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var ex = new OperationCanceledException(cts.Token);

        Assert.Equal(ExitCodes.Cancelled, PlayerToolsService.MapFailure(ex, "patch", cts.Token).ExitCode);
        Assert.Equal(ExitCodes.Cancelled, MinimalLauncher.Program.DescribeFailure(ex, cts.Token).ExitCode);
    }

    [Fact]
    public void Sample_ManifestSignature_Is4()
    {
        var ex = new ManifestSignatureException(SignatureFailure.NoTrustedSignature, "untrusted");
        Assert.Equal(ExitCodes.VerificationFailed, MinimalLauncher.Program.DescribeFailure(ex, CancellationToken.None).ExitCode);
        Assert.Equal(ExitCodes.VerificationFailed, PlayerToolsService.MapFailure(ex, "patch", CancellationToken.None).ExitCode);
    }

    /// <summary>
    /// The one documented difference (samples/MinimalLauncher/README.md): a 403 on channel.json. The CLI's resolver
    /// knows the file and reports "no channel.json" (exit 1); the sample only sees the HTTP 403 from
    /// GetCurrentReleaseAsync and reports a download failure (exit 5), as both do for a 403 on any other file.
    /// </summary>
    [Fact]
    public void Sample_ChannelJson403_Is5_WhereTheCliSays1()
    {
        var forbidden = new HttpRequestException("403", null, HttpStatusCode.Forbidden);

        Assert.Equal(ExitCodes.Network, MinimalLauncher.Program.DescribeFailure(forbidden, CancellationToken.None).ExitCode);
        Assert.Equal(ExitCodes.Network, PlayerToolsService.MapFailure(forbidden, "patch", CancellationToken.None).ExitCode);
        var cliChannel403 = new ReleaseVersionException(ReleaseVersionFailure.ChannelNotFound, "No channel.json at the URL (403).", forbidden);
        Assert.Equal(ExitCodes.Failure, PlayerToolsService.MapFailure(cliChannel403, "patch", CancellationToken.None).ExitCode);
    }

    [Fact]
    public void Sample_ExitCodeConstants_MatchCli()
    {
        Assert.Equal(ExitCodes.Success, MinimalLauncher.Program.Success);
        Assert.Equal(ExitCodes.Failure, MinimalLauncher.Program.Failure);
        Assert.Equal(ExitCodes.Usage, MinimalLauncher.Program.Usage);
        Assert.Equal(ExitCodes.NotConfigured, MinimalLauncher.Program.NotConfigured);
        Assert.Equal(ExitCodes.VerificationFailed, MinimalLauncher.Program.VerificationFailed);
        Assert.Equal(ExitCodes.Network, MinimalLauncher.Program.Network);
        Assert.Equal(ExitCodes.Cancelled, MinimalLauncher.Program.Cancelled);
    }
}
