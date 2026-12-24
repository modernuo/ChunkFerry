namespace ChunkFerry.CLI.Tests;

public class VersionOptionTests
{
    [Fact]
    public async Task CliVersionOption_PrintsPackageVersion()
    {
        var output = new StringWriter();
        var exit = await TestCli.RunAsync(["--version"], output, output, TestContext.Current.CancellationToken);

        Assert.Equal(0, exit);
        Assert.StartsWith("1.0.0", output.ToString().Trim());
    }
}
