using ChunkFerry.CLI.TUI.Core;
using ChunkFerry.CLI.TUI.Panels;
using Spectre.Console.Rendering;

namespace ChunkFerry.CLI.TUI.Screens;

/// <summary>A build's progress and result.</summary>
public sealed class BuildScreen : IScreen
{
    private static readonly string[] Operations = [TuiOperations.Build];

    public TuiScreen Screen => TuiScreen.Build;

    public IRenderable Render(TuiState state) =>
        OperationPanel.Render(state, Operations, "Build", "No build yet. Press b to build a version.");

    public ITuiMessage? MapKey(ConsoleKeyInfo key, TuiState state)
    {
        if (KeyMatch.Plain(key, ConsoleKey.B)) return new OpenForm(FormKind.Build);
        if (KeyMatch.Plain(key, ConsoleKey.C) && state.Operation.IsRunning) return new CancelOperation();
        return null;
    }

    public IEnumerable<(string Key, string Label)> Actions(TuiState state) => [("b", "build"), ("c", "cancel"), ("Esc", "back")];
}
