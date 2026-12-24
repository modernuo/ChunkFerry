using ChunkFerry.CLI.TUI.Core;
using Spectre.Console;
using Spectre.Console.Rendering;

namespace ChunkFerry.CLI.TUI.Panels;

/// <summary>Bottom line: the keys that work now.</summary>
public static class ActionBar
{
    public static IRenderable Render(TuiState state, IEnumerable<(string Key, string Label)> screenActions)
    {
        IEnumerable<(string Key, string Label)> actions;
        if (state.Form is not null)
            actions = [("Enter", "submit"), ("Tab/↑↓", "field"), ("Space", "toggle"), ("Esc", "cancel")];
        else if (state.Dialog is { Type: DialogType.Confirm })
            actions = [("y", "yes"), ("n/Esc/Enter", "no")];
        else if (state.Dialog is { Type: DialogType.Selection })
            actions = [("↑↓", "choose"), ("Enter", "apply"), ("Esc", "cancel")];
        else if (state.Dialog is not null)
            actions = [("Enter", "close")];
        else if (state.Input is not null)
            actions = [("Enter", "done"), ("Esc", "close")];
        else
        {
            var common = new List<(string, string)>();
            if (state.Operation.IsRunning) common.Add(("Ctrl+C", "cancel"));
            if (state.Workspace.QuickstartOffered) common.Add(("Q", "quickstart"));
            common.Add(("r", "refresh"));
            if (state.Error is not null) common.Add(("Esc", "dismiss error"));
            common.Add(("q", "quit"));
            actions = screenActions.Concat(common);
        }

        return new Markup(string.Join("  ", actions.Select(a => $"[yellow]{Markup.Escape(a.Key)}[/] [dim]{Markup.Escape(a.Label)}[/]")));
    }
}
