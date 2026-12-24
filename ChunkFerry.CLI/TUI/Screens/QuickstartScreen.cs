using ChunkFerry.CLI.TUI.Core;
using ChunkFerry.CLI.TUI.Panels;
using Spectre.Console;
using Spectre.Console.Rendering;

namespace ChunkFerry.CLI.TUI.Screens;

/// <summary>First run: init, keygen, build and publish in one step (<c>init --quickstart</c>), then the launcher snippet.</summary>
public sealed class QuickstartScreen : IScreen
{
    private static readonly string[] Operations = [TuiOperations.Quickstart];

    public TuiScreen Screen => TuiScreen.Quickstart;

    public IRenderable Render(TuiState state)
    {
        var ws = state.Workspace;
        var intro = !ws.Found
            ? $"No ChunkFerry workspace in {ws.Path}. Quickstart creates one, generates a signing key, builds your game files and publishes them."
            : ws.HasPublishedVersion
                ? "This workspace already has a published version."
                : "This workspace has nothing published yet. Quickstart reuses it, generates a signing key if needed, builds and publishes.";

        return new Layout("Main").SplitRows(
            new Layout("Intro").Size(5).Update(new Panel(new Rows(
                    new Markup(TuiText.Safe(intro)),
                    new Markup(ws.QuickstartOffered ? "[yellow]Enter[/] [dim]open the quickstart form[/]" : "")))
                { Header = new PanelHeader(" Quickstart "), Border = BoxBorder.Rounded, Padding = new Padding(2, 0), Expand = true }),
            new Layout("Result").Update(OperationPanel.Render(state, Operations, "Result", "Not run yet.")));
    }

    public ITuiMessage? MapKey(ConsoleKeyInfo key, TuiState state)
    {
        if (KeyMatch.Plain(key, ConsoleKey.Enter) && state.Workspace.QuickstartOffered) return new OpenForm(FormKind.Quickstart);
        if (KeyMatch.Plain(key, ConsoleKey.C) && state.Operation.IsRunning) return new CancelOperation();
        return null;
    }

    public IEnumerable<(string Key, string Label)> Actions(TuiState state) =>
        state.Workspace.QuickstartOffered ? [("Enter", "quickstart"), ("Esc", "back")] : [("Esc", "back")];
}
