using ChunkFerry.CLI.Services;
using ChunkFerry.CLI.Tests.Commands;
using ChunkFerry.CLI.TUI.Core;
using Spectre.Console.Testing;

namespace ChunkFerry.CLI.Tests.Tui;

/// <summary>Drives the TUI without a console: key presses go through the real dispatcher, reducer and service runner.</summary>
internal static class TuiTestKit
{
    public const string WorkspacePath = "/ws";

    public static ConsoleKeyInfo Key(ConsoleKey key, bool shift = false, bool control = false, char? ch = null) =>
        new(ch ?? DefaultChar(key, shift), key, shift, alt: false, control);

    public static ConsoleKeyInfo Char(char c)
    {
        var key = char.IsAsciiLetter(c) ? Enum.Parse<ConsoleKey>(char.ToUpperInvariant(c).ToString())
            : char.IsAsciiDigit(c) ? ConsoleKey.D0 + (c - '0')
            : c == ' ' ? ConsoleKey.Spacebar
            : ConsoleKey.Oem1; // any other printable: the dispatcher only looks at KeyChar in text fields
        return new ConsoleKeyInfo(c, key, char.IsAsciiLetterUpper(c), alt: false, control: false);
    }

    /// <summary>An app over <paramref name="services"/> whose first status load has finished.</summary>
    public static async Task<TuiApplication> StartAsync(IOwnerServices services)
    {
        var app = new TuiApplication(services, WorkspacePath);
        await app.RunUntilIdleAsync();
        return app;
    }

    public static Task PressAsync(TuiApplication app, ConsoleKeyInfo key)
    {
        app.Post(new KeyPressed(key));
        return app.RunUntilIdleAsync();
    }

    public static Task PressAsync(TuiApplication app, ConsoleKey key, bool shift = false, bool control = false) =>
        PressAsync(app, Key(key, shift, control));

    /// <summary>Types <paramref name="text"/> into the focused form field.</summary>
    public static async Task TypeAsync(TuiApplication app, string text)
    {
        foreach (var c in text) await PressAsync(app, Char(c));
    }

    /// <summary>Clears the focused text field, then types <paramref name="text"/>.</summary>
    public static async Task ReplaceAsync(TuiApplication app, string text)
    {
        var form = app.State.Form ?? throw new InvalidOperationException("No form is open.");
        for (var i = form.Fields[form.Focus].Text.Length; i > 0; i--) await PressAsync(app, ConsoleKey.Backspace);
        await TypeAsync(app, text);
    }

    /// <summary>Moves the form focus to the field <paramref name="key"/>.</summary>
    public static async Task FocusAsync(TuiApplication app, string key)
    {
        for (var i = 0; i < 20 && app.State.Form is { } form && form.Fields[form.Focus].Key != key; i++)
            await PressAsync(app, ConsoleKey.Tab);
        Assert.Equal(key, app.State.Form!.Fields[app.State.Form.Focus].Key);
    }

    /// <summary>The state after the sample status and file listing loaded (RecordingServices' samples).</summary>
    public static TuiState Populated()
    {
        var state = TuiState.Initial(WorkspacePath, "test store");
        state = Complete(state, new LoadStatusCommand(new StatusRequest(WorkspacePath, IncludeVersions: true)), RecordingServices.StatusSample);
        return Complete(state, new LoadFilesCommand(new StatusRequest(WorkspacePath, "prod", FilesOfVersion: "1.0.0")), RecordingServices.StatusSample);
    }

    /// <summary>Runs <paramref name="command"/> through the reducer as if the service returned <paramref name="data"/>.</summary>
    public static TuiState Complete(TuiState state, ServiceCommand command, object data, params ServiceWarning[] warnings)
    {
        state = state with { Operation = new OperationState { Command = command } };
        return TuiUpdate.Update(state, new OperationCompleted(command.Operation,
            new ServiceResult<object>(true, ExitCodes.Success, data, null, warnings), [])).State;
    }

    /// <summary>Renders <paramref name="state"/> on an 80x24 test console.</summary>
    public static string Render(TuiState state, int width = 80, int height = 24)
    {
        using var console = new TestConsole().Width(width).Height(height);
        console.Write(new TuiRenderer().Render(state with { Terminal = new TerminalSize(width, height) }));
        return console.Output;
    }

    private static char DefaultChar(ConsoleKey key, bool shift) => key switch
    {
        >= ConsoleKey.A and <= ConsoleKey.Z => (char)((shift ? 'A' : 'a') + (key - ConsoleKey.A)),
        >= ConsoleKey.D0 and <= ConsoleKey.D9 => (char)('0' + (key - ConsoleKey.D0)),
        ConsoleKey.Enter => '\r',
        ConsoleKey.Escape => '\u001b',
        ConsoleKey.Spacebar => ' ',
        ConsoleKey.Tab => '\t',
        ConsoleKey.Backspace => '\b',
        _ => '\0',
    };
}
