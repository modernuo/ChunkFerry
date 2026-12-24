namespace ChunkFerry.CLI.Tests;

/// <summary>User-supplied paths reach human output; brackets must print literally, control characters never at all.</summary>
public sealed class MarkupEscapingTests
{
    [Fact]
    public async Task Status_MissingManifestWithBracketsInPath_PrintsCleanError()
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();

        var exit = await TestCli.RunAsync(["status", "--manifest", "[Shard]/nope.json"], stdout, stderr,
            TestContext.Current.CancellationToken);

        Assert.NotEqual(0, exit);
        Assert.Contains("[Shard]", stderr.ToString());
        Assert.DoesNotContain("   at ", stderr.ToString());
    }

    [Fact]
    public async Task Status_ManifestPathWithEscapeSequence_ControlCharactersRemoved()
    {
        var stderr = new StringWriter();

        await TestCli.RunAsync(["status", "--manifest", "\u001b[31mred\u0007/nope.json"], new StringWriter(), stderr,
            TestContext.Current.CancellationToken);

        Assert.Contains("[31mred/nope.json", stderr.ToString());
        Assert.DoesNotContain('\u001b', stderr.ToString());
        Assert.DoesNotContain('\u0007', stderr.ToString());
    }
}
