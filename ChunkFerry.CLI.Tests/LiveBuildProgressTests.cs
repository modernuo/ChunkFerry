using ChunkFerry.CLI.Build;
using ChunkFerry.SDK.Release;
using Spectre.Console;
using Spectre.Console.Testing;

namespace ChunkFerry.CLI.Tests;

/// <summary>The live build view prints source file names; a hostile name must not drive the terminal or forge lines.</summary>
public sealed class LiveBuildProgressTests
{
    [Fact]
    public void FileNames_AreSanitised_AndPrintedLiterally()
    {
        var esc = (char)27;
        var name = $"a{esc}[2Jb{(char)13}{(char)10}c [red]x[/].uop";
        using var console = new TestConsole().Width(120);

        console.Live(new Markup("")).Start(ctx =>
        {
            new LiveBuildProgress(ctx).Update(new ReleaseBuildProgress(ReleaseBuildPhase.Chunking, 1, 2, 0, 0, name));
        });

        var output = console.Output;
        Assert.DoesNotContain(esc, output);
        // Line breaks become spaces, and markup in a name is shown, not interpreted.
        Assert.Contains("a[2Jb c [red]x[/].uop", output);
    }
}
