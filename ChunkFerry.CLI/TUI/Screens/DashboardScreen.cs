using ChunkFerry.CLI.TUI.Core;
using ChunkFerry.CLI.TUI.Panels;
using Spectre.Console;
using Spectre.Console.Rendering;

namespace ChunkFerry.CLI.TUI.Screens;

/// <summary>The selected version's files (strategy overrides, exclusions) and details.</summary>
public sealed class DashboardScreen : IScreen
{
    public TuiScreen Screen => TuiScreen.Dashboard;

    public IRenderable Render(TuiState state)
    {
        if (!state.Workspace.Loaded) return Message("Loading the workspace...");
        if (!state.Workspace.Found)
            return Message($"No ChunkFerry workspace in {state.Workspace.Path} or its parent folders. Press Shift+Q for the quickstart.");

        return new Layout("Main").SplitColumns(
            new Layout("Files").Ratio(2).Update(FileListPanel.Render(state, state.ActivePanel == TuiPanel.FileList)),
            new Layout("Details").Ratio(1).Update(DetailsPanel.Render(state, state.ActivePanel == TuiPanel.Details)));
    }

    public ITuiMessage? MapKey(ConsoleKeyInfo key, TuiState state)
    {
        if (KeyMatch.Plain(key, ConsoleKey.S)) return new OpenStrategyDialog();
        if (KeyMatch.Plain(key, ConsoleKey.D)) return new RemoveFiles();
        if (KeyMatch.Plain(key, ConsoleKey.B)) return new OpenForm(FormKind.Build);
        if (KeyMatch.Plain(key, ConsoleKey.P)) return new OpenForm(FormKind.Publish);
        return null;
    }

    public IEnumerable<(string Key, string Label)> Actions(TuiState state) =>
    [
        ("j/k", "move"), ("Space", "select"), ("s", "strategy"), ("d", "exclude"), ("/", "filter"), ("b", "build"), ("p", "publish"),
    ];

    private static Panel Message(string text) =>
        new(new Markup(TuiText.Safe(text))) { Border = BoxBorder.Rounded, Padding = new Padding(2, 1), Expand = true };
}
