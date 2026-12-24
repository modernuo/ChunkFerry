using ChunkFerry.CLI.TUI.Core;
using Spectre.Console.Rendering;

namespace ChunkFerry.CLI.TUI.Screens;

/// <summary>
/// One screen: a pure <c>state -> renderable</c> (the area between the status and action bars) plus its key-to-message
/// mapping. Screens hold no logic beyond mapping and layout: every action is a message, every service call a command.
/// </summary>
public interface IScreen
{
    TuiScreen Screen { get; }

    IRenderable Render(TuiState state);

    /// <summary>The message for a key this screen handles; null leaves it to the global keys.</summary>
    ITuiMessage? MapKey(ConsoleKeyInfo key, TuiState state);

    /// <summary>The keys shown in the action bar.</summary>
    IEnumerable<(string Key, string Label)> Actions(TuiState state);
}

public static class TuiScreens
{
    public static IReadOnlyList<IScreen> All { get; } =
    [
        new DashboardScreen(), new VersionsScreen(), new BuildScreen(), new SettingsScreen(), new PublishScreen(),
        new QuickstartScreen(), new KeysScreen(), new PlayerToolsScreen(),
    ];

    public static IScreen Get(TuiScreen screen) => All.First(s => s.Screen == screen);
}

/// <summary>Key tests for <see cref="IScreen.MapKey"/>.</summary>
public static class KeyMatch
{
    private const ConsoleModifiers Any = ConsoleModifiers.Shift | ConsoleModifiers.Control | ConsoleModifiers.Alt;

    /// <summary>The key without Shift, Ctrl or Alt.</summary>
    public static bool Plain(ConsoleKeyInfo key, ConsoleKey expected) => key.Key == expected && (key.Modifiers & Any) == 0;

    /// <summary>The key with Shift only.</summary>
    public static bool Shifted(ConsoleKeyInfo key, ConsoleKey expected) =>
        key.Key == expected && (key.Modifiers & Any) == ConsoleModifiers.Shift;
}
