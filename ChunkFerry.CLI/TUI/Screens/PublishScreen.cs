using ChunkFerry.CLI.TUI.Core;
using ChunkFerry.CLI.TUI.Panels;
using Spectre.Console.Rendering;

namespace ChunkFerry.CLI.TUI.Screens;

/// <summary>A publish's progress (per uploaded object) and result, signing status included.</summary>
public sealed class PublishScreen : IScreen
{
    private static readonly string[] Operations = [TuiOperations.Publish, TuiOperations.Republish, TuiOperations.Promote];

    public TuiScreen Screen => TuiScreen.Publish;

    public IRenderable Render(TuiState state) =>
        OperationPanel.Render(state, Operations, "Publish", "Nothing published in this session. Press p to publish.");

    public ITuiMessage? MapKey(ConsoleKeyInfo key, TuiState state)
    {
        if (KeyMatch.Plain(key, ConsoleKey.P)) return new OpenForm(FormKind.Publish);
        if (KeyMatch.Plain(key, ConsoleKey.C) && state.Operation.IsRunning) return new CancelOperation();
        return null;
    }

    public IEnumerable<(string Key, string Label)> Actions(TuiState state) => [("p", "publish"), ("c", "cancel"), ("Esc", "back")];
}
