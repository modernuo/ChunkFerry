using ChunkFerry.CLI.TUI.Core;
using Spectre.Console;
using Spectre.Console.Rendering;

namespace ChunkFerry.CLI.TUI.Panels;

/// <summary>Top line: project, channel and version, the screen tabs, the running operation and the status message.</summary>
public static class StatusBar
{
    private static readonly (TuiScreen Screen, string Label)[] Tabs =
    [
        (TuiScreen.Dashboard, "1:Files"), (TuiScreen.Versions, "2:Versions"), (TuiScreen.Settings, "3:Settings"),
        (TuiScreen.Keys, "4:Keys"), (TuiScreen.PlayerTools, "5:Player"),
    ];

    public static IRenderable Render(TuiState state)
    {
        var ws = state.Workspace;
        var parts = new List<string>
        {
            ws.Found ? $"[aqua]{TuiText.Safe(ws.ProjectName)}[/]" : "[yellow]no workspace[/]",
        };

        if (ws.Found)
        {
            parts.Add($"[dim]|[/] {TuiText.Safe(ws.CurrentChannel)}");
            if (!string.IsNullOrEmpty(ws.CurrentVersion)) parts.Add($"[dim]|[/] [green]{TuiText.Safe(ws.CurrentVersion)}[/]");
        }

        parts.Add("[dim]|[/] " + string.Join(" ", Tabs.Select(t =>
            t.Screen == state.CurrentScreen ? $"[aqua underline]{t.Label}[/]" : $"[dim]{t.Label}[/]")));

        if (state.Operation.IsRunning)
        {
            var progress = state.Operation.Progress is { Total: > 0 } p ? $" {p.Done}/{p.Total}" : "";
            parts.Add($"[dim]|[/] [blue]{TuiText.Safe(state.Operation.Name)}{progress}...[/]");
        }

        if (state.Status is { IsExpired: false } status)
        {
            var style = status.Type switch
            {
                StatusType.Success => "green",
                StatusType.Warning => "yellow",
                StatusType.Error => "red",
                _ => "dim",
            };
            parts.Add($"[dim]|[/] [{style}]{TuiText.Safe(status.Text)}[/]");
        }

        return new Markup(string.Join(" ", parts));
    }
}
