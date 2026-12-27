using System.Text.Json;
using ChunkFerry.CLI.Services;
using ChunkFerry.CLI.Signing;

namespace ChunkFerry.CLI.Tests.Commands;

/// <summary><c>--json</c>: stdout holds exactly one envelope and nothing else; progress is silent; exit code = envelope.</summary>
public sealed class JsonOutputTests
{
    /// <summary>Every command line with the result type it returns (every command but <c>tui</c>, plus quickstart).</summary>
    public static TheoryData<string> EveryCommand =>
    [
        "init ws",
        "init ws --quickstart --source game --target dir:out",
        "init --clear-credentials",
        "status",
        "files set-strategy *.uop Delta",
        "files add Data/**",
        "files remove Mods/**",
        "versions cleanup --dry-run",
        "build --version 1.0.0",
        "publish",
        "promote --version 1.0.0 --from beta --to prod",
        "republish 1.0.0 --as 1.0.2",
        "keygen",
        "key export --out k.keybackup",
        "key import k.keybackup",
        "sign release",
        "patch --url https://cdn/ --install game",
        "repair --url https://cdn/ --install game",
        "scan --url https://cdn/ --install game",
        "verify --url https://cdn/ --install game",
    ];

    private static JsonElement SingleObject(string stdout)
    {
        var text = stdout.TrimEnd('\r', '\n');
        Assert.DoesNotContain('\n', text);
        using var doc = JsonDocument.Parse(text);
        Assert.Equal(JsonValueKind.Object, doc.RootElement.ValueKind);
        return doc.RootElement.Clone();
    }

    [Theory]
    [MemberData(nameof(EveryCommand))]
    public async Task Json_EveryCommand_WritesOneEnvelope_WithData(string commandLine)
    {
        var cli = new CliHarness();
        var args = commandLine.Split(' ');
        cli.Environment[SigningKeyStore.PasswordEnvVar] = "correct horse battery";

        Assert.Equal(0, await cli.RunAsync([.. args, "--json"]));

        var envelope = SingleObject(cli.Stdout.ToString());
        Assert.Equal(args[0] is "files" or "versions" or "key" ? $"{args[0]} {args[1]}" : args[0], envelope.GetProperty("command").GetString());
        Assert.True(envelope.GetProperty("ok").GetBoolean());
        Assert.Equal(0, envelope.GetProperty("exitCode").GetInt32());
        Assert.Equal(JsonValueKind.Object, envelope.GetProperty("data").ValueKind);
        Assert.Equal(JsonValueKind.Null, envelope.GetProperty("error").ValueKind);
        Assert.Equal(JsonValueKind.Array, envelope.GetProperty("warnings").ValueKind);
        Assert.Equal("", cli.Stderr.ToString());
    }

    [Fact]
    public async Task Json_Build_StdoutIsSingleObject_ProgressSilent()
    {
        var cli = new CliHarness { Services = new RecordingServices { ReportProgress = true } };

        Assert.Equal(0, await cli.RunAsync("build", "--version", "1.0.0", "--json"));

        var envelope = SingleObject(cli.Stdout.ToString());
        Assert.Equal("1.0.0", envelope.GetProperty("data").GetProperty("version").GetString());
        Assert.Equal("", cli.Stderr.ToString());
    }

    [Fact]
    public async Task Human_Build_ProgressGoesToStderr_NotStdout()
    {
        var cli = new CliHarness { Services = new RecordingServices { ReportProgress = true } };

        Assert.Equal(0, await cli.RunAsync("build", "--version", "1.0.0"));

        Assert.Contains("fake: working 1/2", cli.Stderr.ToString());
        Assert.Contains("a notice", cli.Stderr.ToString());
        Assert.DoesNotContain("working", cli.Stdout.ToString());
        Assert.Contains("Built prod/1.0.0", cli.Stdout.ToString());
    }

    [Fact]
    public async Task Json_ServiceFailure_ExitCodeMatchesEnvelope()
    {
        var cli = new CliHarness();
        cli.Services.Respond = (_, _) => ServiceResult<VerifyOutcome>.Fail(ExitCodes.VerificationFailed, "release.signatureInvalid", "bad signature", "check the key");

        Assert.Equal(ExitCodes.VerificationFailed, await cli.RunAsync("verify", "--url", "https://cdn/", "--install", "game", "--json"));

        var envelope = SingleObject(cli.Stdout.ToString());
        Assert.False(envelope.GetProperty("ok").GetBoolean());
        Assert.Equal(ExitCodes.VerificationFailed, envelope.GetProperty("exitCode").GetInt32());
        var error = envelope.GetProperty("error");
        Assert.Equal("release.signatureInvalid", error.GetProperty("code").GetString());
        Assert.Equal("check the key", error.GetProperty("hint").GetString());
        Assert.Equal(JsonValueKind.Null, error.GetProperty("inner").ValueKind);
        Assert.Equal("", cli.Stderr.ToString());
    }

    [Fact]
    public async Task MissingRequiredOption_Exit2_NoPrompt_InJsonMode()
    {
        var cli = new CliHarness();
        cli.Host = cli.Terminal(); // a prompt would throw

        Assert.Equal(ExitCodes.Usage, await cli.RunAsync("build", "--json"));

        Assert.Empty(cli.Services.Requests);
        var envelope = SingleObject(cli.Stdout.ToString());
        Assert.Equal("usage.invalid", envelope.GetProperty("error").GetProperty("code").GetString());
        Assert.Contains("--version", envelope.GetProperty("error").GetProperty("message").GetString());
    }

    [Theory]
    [InlineData("status", "--bogus", "--json")]
    [InlineData("--json", "frobnicate")]
    [InlineData("republish", "--json")]
    [InlineData("--json")]
    public async Task Json_UsageErrors_OneEnvelope_Exit2(params string[] args)
    {
        var cli = new CliHarness();

        Assert.Equal(ExitCodes.Usage, await cli.RunAsync(args));

        var envelope = SingleObject(cli.Stdout.ToString());
        Assert.Equal(ExitCodes.Usage, envelope.GetProperty("exitCode").GetInt32());
        Assert.StartsWith("usage.", envelope.GetProperty("error").GetProperty("code").GetString());
        Assert.Equal("", cli.Stderr.ToString());
    }

    [Fact]
    public async Task Json_NullDataAndInnerAreWritten_NotOmitted()
    {
        var cli = new CliHarness();
        cli.Services.Respond = (_, _) => ServiceResult<QuickstartResult>.Fail(ExitCodes.Network, "quickstart.publishFailed", "publish failed")
            with { Error = new ServiceError("quickstart.publishFailed", "publish failed", null, "storage.unreachable") };

        Assert.Equal(ExitCodes.Network, await cli.RunAsync("init", "--quickstart", "--source", "g", "--target", "dir:o", "--json"));

        var envelope = SingleObject(cli.Stdout.ToString());
        Assert.Equal(JsonValueKind.Null, envelope.GetProperty("data").ValueKind);
        Assert.Equal("storage.unreachable", envelope.GetProperty("error").GetProperty("inner").GetString());
        Assert.Equal(JsonValueKind.Null, envelope.GetProperty("error").GetProperty("hint").ValueKind);
    }

    [Fact]
    public async Task Human_ErrorInner_IsShown()
    {
        var cli = new CliHarness();
        cli.Services.Respond = (_, _) => ServiceResult<QuickstartResult>.Fail(ExitCodes.Network, "quickstart.publishFailed", "publish failed")
            with { Error = new ServiceError("quickstart.publishFailed", "publish failed", "run again", "storage.unreachable") };

        Assert.Equal(ExitCodes.Network, await cli.RunAsync("init", "--quickstart", "--source", "g", "--target", "dir:o"));

        var stderr = cli.Stderr.ToString();
        Assert.Contains("error: publish failed", stderr);
        Assert.Contains("cause: storage.unreachable", stderr);
        Assert.Contains("hint: run again", stderr);
    }

    [Fact]
    public async Task Human_ControlCharactersInData_AreStripped()
    {
        var cli = new CliHarness();
        cli.Services.Respond = (_, _) => ServiceResult<SignResult>.Success(new SignResult(["evil\u001b[2J.sig"], ["k\u0007"]));

        Assert.Equal(0, await cli.RunAsync("sign", "x"));

        var stdout = cli.Stdout.ToString();
        Assert.Contains("evil[2J.sig", stdout);
        Assert.DoesNotContain('\u001b', stdout);
        Assert.DoesNotContain('\u0007', stdout);
    }
}
