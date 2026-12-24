using ChunkFerry.CLI.TUI.Core;
using Spectre.Console;
using Spectre.Console.Rendering;

namespace ChunkFerry.CLI.TUI.Panels;

/// <summary>The last failure: the operation, its exit code (what the CLI would exit with), the message and the hint.</summary>
public static class ErrorBannerPanel
{
    public const int Height = 4;

    public static IRenderable Render(ErrorBanner error)
    {
        var lines = new List<IRenderable>
        {
            new Markup($"[red bold]{TuiText.Safe(error.Operation)} failed[/] [dim](exit {error.ExitCode}: {TuiText.ExitCodeName(error.ExitCode)}, {TuiText.Safe(error.Code)})[/] {TuiText.Safe(error.Message)}"),
        };
        if (error.Inner is not null) lines.Add(new Markup($"[dim]cause:[/] {TuiText.Safe(error.Inner)}"));
        if (error.Hint is not null) lines.Add(new Markup($"[dim]hint:[/] {TuiText.Safe(error.Hint)}"));
        return new Panel(new Rows(lines)) { Border = BoxBorder.Heavy, BorderStyle = new Style(Color.Red), Padding = new Padding(1, 0) };
    }
}
