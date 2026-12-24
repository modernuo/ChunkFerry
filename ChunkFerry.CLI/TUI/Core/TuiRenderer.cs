using ChunkFerry.CLI.TUI.Integration;
using ChunkFerry.CLI.TUI.Panels;
using ChunkFerry.CLI.TUI.Screens;
using Spectre.Console;
using Spectre.Console.Rendering;

namespace ChunkFerry.CLI.TUI.Core;

/// <summary>Composes the frame: status bar, error banner, the current screen, action bar, then any open overlay.</summary>
public sealed class TuiRenderer
{
    public IRenderable Render(TuiState state)
    {
        if (state.Terminal.IsTooSmall)
        {
            return new Panel(new Markup(
                $"[red]Terminal too small[/]\n\nCurrent: {state.Terminal.Width}x{state.Terminal.Height}\nMinimum: 60x15"))
            {
                Border = BoxBorder.Rounded,
                Padding = new Padding(2, 1),
            };
        }

        var screen = TuiScreens.Get(state.CurrentScreen);
        var rows = new List<Layout> { new Layout("StatusBar").Size(1).Update(StatusBar.Render(state)) };
        if (state.Error is { } error) rows.Add(new Layout("Error").Size(ErrorBannerPanel.Height).Update(ErrorBannerPanel.Render(error)));
        rows.Add(new Layout("Screen").Update(screen.Render(state)));
        rows.Add(new Layout("ActionBar").Size(1).Update(ActionBar.Render(state, screen.Actions(state))));

        return DialogOverlay.Apply(new Layout("Root").SplitRows([.. rows]), state);
    }
}
