using System.Text.Json;
using ChunkFerry.CLI.Services;
using ChunkFerry.CLI.Services.Output;

namespace ChunkFerry.CLI.Tests.Services;

public sealed class ResultWriterTests
{
    private readonly StringWriter _stdout = new();
    private readonly StringWriter _stderr = new();

    private ResultWriter Writer(bool json) => new(_stdout, _stderr, json);

    private static void Human(TextWriter output, string data) => output.WriteLine(data);

    [Fact]
    public void Json_Success_WritesSingleObjectToStdoutOnly()
    {
        var exit = Writer(json: true).Write("status", ServiceResult<string>.Success("ready"), Human);

        Assert.Equal(ExitCodes.Success, exit);
        Assert.Empty(_stderr.ToString());

        using var doc = JsonDocument.Parse(_stdout.ToString());
        var root = doc.RootElement;
        Assert.Equal(JsonValueKind.Object, root.ValueKind);
        Assert.Equal(
            ["command", "ok", "exitCode", "data", "error", "warnings"],
            root.EnumerateObject().Select(p => p.Name).ToArray());
        Assert.Equal("status", root.GetProperty("command").GetString());
        Assert.True(root.GetProperty("ok").GetBoolean());
        Assert.Equal(0, root.GetProperty("exitCode").GetInt32());
        Assert.Equal("ready", root.GetProperty("data").GetString());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("error").ValueKind);
        Assert.Equal(0, root.GetProperty("warnings").GetArrayLength());

        // One line, not indented.
        Assert.Single(_stdout.ToString().TrimEnd().Split('\n'));
    }

    [Fact]
    public void Json_Failure_ContainsErrorCodeAndExitCode()
    {
        var result = ServiceResult<string>.Fail(ExitCodes.NotConfigured, "workspace.notFound", "no workspace in C:\\x", "run chunkferry init");

        var exit = Writer(json: true).Write("status", result, Human);

        Assert.Equal(ExitCodes.NotConfigured, exit);
        Assert.Empty(_stderr.ToString());

        using var doc = JsonDocument.Parse(_stdout.ToString());
        var root = doc.RootElement;
        Assert.False(root.GetProperty("ok").GetBoolean());
        Assert.Equal(3, root.GetProperty("exitCode").GetInt32());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("data").ValueKind);
        var error = root.GetProperty("error");
        Assert.Equal("workspace.notFound", error.GetProperty("code").GetString());
        Assert.Equal("no workspace in C:\\x", error.GetProperty("message").GetString());
        Assert.Equal("run chunkferry init", error.GetProperty("hint").GetString());
        Assert.Equal(["code", "message", "hint", "inner"], error.EnumerateObject().Select(p => p.Name).ToArray());
        Assert.Equal(JsonValueKind.Null, error.GetProperty("inner").ValueKind);
    }

    [Fact]
    public void Json_Failure_WithInnerCode_SerializesInner()
    {
        var result = new ServiceResult<string>(false, ExitCodes.Usage, null,
            new ServiceError("quickstart.stepFailed", "stopped at build", null, "build.versionPattern"), []);

        Writer(json: true).Write("quickstart", result, Human);

        using var doc = JsonDocument.Parse(_stdout.ToString());
        var error = doc.RootElement.GetProperty("error");
        Assert.Equal("quickstart.stepFailed", error.GetProperty("code").GetString());
        Assert.Equal("build.versionPattern", error.GetProperty("inner").GetString());
    }

    [Fact]
    public void Json_Mode_ProgressWritesNothingToStdout()
    {
        var writer = Writer(json: true);

        writer.Progress.Report(new OwnerProgress("publish", "upload", 1, 10, "chunks/ab.bin"));
        writer.Progress.Report(new OwnerNotice("publish", "slow network", Warning: true));

        Assert.Empty(_stdout.ToString());
        Assert.Empty(_stderr.ToString());
    }

    [Fact]
    public void Human_Progress_WritesToStderrOnly()
    {
        var writer = Writer(json: false);

        writer.Progress.Report(new OwnerProgress("publish", "upload", 1, 10, "chunks/ab.bin"));
        writer.Progress.Report(new OwnerNotice("publish", "slow network", Warning: true));

        Assert.Empty(_stdout.ToString());
        var err = _stderr.ToString();
        Assert.Contains("upload", err);
        Assert.Contains("1/10", err);
        Assert.Contains("chunks/ab.bin", err);
        Assert.Contains("warning: slow network", err);
    }

    [Fact]
    public void Human_Failure_WritesMessageAndHintToStderr_ReturnsExitCode()
    {
        var result = ServiceResult<string>.Fail(ExitCodes.VerificationFailed, "signature.invalid", "manifest signature is invalid", "check --trusted-key");

        var exit = Writer(json: false).Write("patch", result, Human);

        Assert.Equal(ExitCodes.VerificationFailed, exit);
        Assert.Empty(_stdout.ToString());
        var err = _stderr.ToString();
        Assert.Contains("manifest signature is invalid", err);
        Assert.Contains("check --trusted-key", err);
    }

    [Fact]
    public void Human_Success_WritesDataToStdoutAndWarningsToStderr()
    {
        var result = ServiceResult<string>.Success("built 1.0.0", new ServiceWarning("signing.unsigned", "release is unsigned"));

        var exit = Writer(json: false).Write("build", result, Human);

        Assert.Equal(ExitCodes.Success, exit);
        Assert.Equal("built 1.0.0", _stdout.ToString().TrimEnd());
        Assert.Contains("release is unsigned", _stderr.ToString());
        Assert.DoesNotContain("unsigned", _stdout.ToString());
    }

    [Fact]
    public void Human_MessageWithBrackets_PrintsVerbatim()
    {
        var result = ServiceResult<string>.Fail(ExitCodes.Failure, "io.error", "cannot read [Shard]/[red]x[/]", "fix [b]it[/b]");

        Writer(json: false).Write("build", result, Human);
        Writer(json: false).Write("build", ServiceResult<string>.Success("[green]ok[/]", new ServiceWarning("w", "[bold]w[/]")), Human);

        var err = _stderr.ToString();
        Assert.Contains("cannot read [Shard]/[red]x[/]", err);
        Assert.Contains("fix [b]it[/b]", err);
        Assert.Contains("[bold]w[/]", err);
        Assert.Contains("[green]ok[/]", _stdout.ToString());
    }

    [Fact]
    public void Json_Warnings_AreArrayNotStdoutNoise()
    {
        var result = ServiceResult<string>.Success(
            "done",
            new ServiceWarning("trust.unverified", "release signature not verified"),
            new ServiceWarning("no-base-hash", "kept modified file", "client.exe"));

        Writer(json: true).Write("patch", result, Human);

        Assert.Empty(_stderr.ToString());
        using var doc = JsonDocument.Parse(_stdout.ToString());
        var warnings = doc.RootElement.GetProperty("warnings");
        Assert.Equal(JsonValueKind.Array, warnings.ValueKind);
        Assert.Equal(2, warnings.GetArrayLength());
        Assert.Equal("trust.unverified", warnings[0].GetProperty("code").GetString());
        Assert.Equal("release signature not verified", warnings[0].GetProperty("message").GetString());
        Assert.Equal("no-base-hash", warnings[1].GetProperty("code").GetString());
        Assert.Equal("client.exe", warnings[1].GetProperty("path").GetString());
    }

    [Fact]
    public void Fail_WithSuccessExitCode_Throws()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => ServiceResult<string>.Fail(ExitCodes.Success, "x", "y"));
    }

    [Theory]
    [InlineData("a\u001b[31mb", "a[31mb")]
    [InlineData("line1\r\nfake: line2", "line1 fake: line2")]
    [InlineData("a\nb\rc", "a b c")]
    [InlineData("tab\there", "tab\there")]
    [InlineData("c1\u009bx", "c1x")]
    public void Plain_OneLine_NoControlsOrLineBreaks(string input, string expected)
    {
        Assert.Equal(expected, ResultWriter.Plain(input));
        Assert.Equal(input.Replace("\u001b", "").Replace("\u009b", ""), ResultWriter.Plain(input, keepLineBreaks: true));
    }

    [Fact]
    public void Human_Warning_WithLineBreak_StaysOneLine()
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        new ResultWriter(stdout, stderr, json: false).Write("x",
            ServiceResult<string>.Success("ok", new ServiceWarning("w", "bad\nerror: forged")), (w, _) => w.Write("data\nline2"));

        Assert.Equal("warning: bad error: forged" + Environment.NewLine, stderr.ToString());
        Assert.Equal("data\nline2", stdout.ToString());
    }
}
