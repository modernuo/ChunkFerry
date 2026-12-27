using ChunkFerry.CLI.TUI.Core;
using ChunkFerry.CLI.TUI.Panels;
using Spectre.Console;
using Spectre.Console.Rendering;

namespace ChunkFerry.CLI.TUI.Screens;

/// <summary>Channels and their versions: build, promote, republish, clean up.</summary>
public sealed class VersionsScreen : IScreen
{
    public TuiScreen Screen => TuiScreen.Versions;

    public IRenderable Render(TuiState state) =>
        new Layout("Main").SplitColumns(
            new Layout("Channels").Ratio(1).Update(ChannelsPanel.Render(state, state.ActivePanel == TuiPanel.Channels)),
            new Layout("Versions").Ratio(2).Update(VersionsPanel.Render(state, state.ActivePanel == TuiPanel.Versions)));

    public ITuiMessage? MapKey(ConsoleKeyInfo key, TuiState state)
    {
        if (KeyMatch.Plain(key, ConsoleKey.N)) return new OpenForm(FormKind.Build);
        if (KeyMatch.Plain(key, ConsoleKey.P)) return new OpenForm(FormKind.Promote);
        if (KeyMatch.Shifted(key, ConsoleKey.R)) return new OpenForm(FormKind.Republish);
        if (KeyMatch.Plain(key, ConsoleKey.X)) return new CleanupVersions();
        return null;
    }

    public IEnumerable<(string Key, string Label)> Actions(TuiState state) =>
    [
        ("Tab", "panel"), ("Enter", "open"), ("n", "build"), ("p", "promote"), ("R", "republish"), ("x", "clean up"),
    ];
}
