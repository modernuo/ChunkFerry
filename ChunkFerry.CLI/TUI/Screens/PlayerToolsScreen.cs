using ChunkFerry.CLI.TUI.Core;
using ChunkFerry.CLI.TUI.Panels;
using Spectre.Console;
using Spectre.Console.Rendering;

namespace ChunkFerry.CLI.TUI.Screens;

/// <summary>
/// What a player's launcher does, against any channel URL: <c>scan</c>, <c>verify</c>, <c>repair</c>, <c>patch</c>.
/// Releases are verified against the trusted keys given; without one they are used unverified (shown as a warning).
/// </summary>
public sealed class PlayerToolsScreen : IScreen
{
    private static readonly string[] Operations = ["scan", "verify", "repair", "patch"];

    public TuiScreen Screen => TuiScreen.PlayerTools;

    public IRenderable Render(TuiState state)
    {
        var rows = new List<IRenderable>();
        if (state.SavedForms.TryGetValue(FormKind.PlayerTools, out var form))
        {
            rows.Add(new Markup($"[dim]Channel:[/] {TuiText.Safe(form["url"].Text)}"));
            rows.Add(new Markup($"[dim]Install:[/] {TuiText.Safe(form["install"].Text)}"));
            rows.Add(new Markup(form["allowUnsigned"].On ? "[red]Signature check disabled (insecure)[/]"
                : string.IsNullOrWhiteSpace(form["trustedKeys"].Text) ? "[yellow]No trusted key: add one, or allow unsigned releases[/]"
                : $"[dim]Trusted keys:[/] {TuiText.Safe(form["trustedKeys"].Text)}"));
        }
        else
        {
            rows.Add(new Markup("[dim]Press Enter to choose an action, a channel URL, an install folder and the trusted keys.[/]"));
        }

        return new Layout("Main").SplitRows(
            new Layout("Request").Size(5).Update(new Panel(new Rows(rows))
                { Header = new PanelHeader(" Player tools "), Border = BoxBorder.Rounded, Padding = new Padding(2, 0), Expand = true }),
            new Layout("Result").Update(OperationPanel.Render(state, Operations, "Result", "Not run yet.")));
    }

    public ITuiMessage? MapKey(ConsoleKeyInfo key, TuiState state)
    {
        if (KeyMatch.Plain(key, ConsoleKey.Enter)) return new OpenForm(FormKind.PlayerTools);
        if (KeyMatch.Plain(key, ConsoleKey.C) && state.Operation.IsRunning) return new CancelOperation();
        return null;
    }

    public IEnumerable<(string Key, string Label)> Actions(TuiState state) => [("Enter", "run"), ("c", "cancel"), ("Esc", "back")];
}
