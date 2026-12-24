using ChunkFerry.CLI.TUI.Screens;

namespace ChunkFerry.CLI.TUI.Core;

/// <summary>
/// Maps a key press to a message for the current state: an open form, dialog or filter line takes every key; then the
/// screen's own keys (<see cref="IScreen.MapKey"/>); then the global ones (Vim-style navigation, screen switching, quit).
/// Ctrl+C cancels the running operation, else closes what is open, else quits.
/// </summary>
public static class KeyDispatcher
{
    public static ITuiMessage? Dispatch(ConsoleKeyInfo key, TuiState state)
    {
        var control = key.Modifiers.HasFlag(ConsoleModifiers.Control);
        var shift = key.Modifiers.HasFlag(ConsoleModifiers.Shift);

        if (control && key.Key == ConsoleKey.C)
        {
            if (state.Operation.IsRunning) return new CancelOperation();
            if (state.Form is not null) return new FormCancel();
            if (state.Dialog is not null) return new DialogCancelled();
            if (state.Input is not null) return new ExitInputMode();
            return new RequestQuit();
        }

        if (state.Form is { } form) return FormKey(key, form, shift);
        if (state.Dialog is { } dialog) return DialogKey(key, dialog);
        if (state.Input is { } input) return InputKey(key, input);

        if (TuiScreens.Get(state.CurrentScreen).MapKey(key, state) is { } screenMessage) return screenMessage;

        if (control)
        {
            return key.Key switch
            {
                ConsoleKey.A => new SelectAll(),
                ConsoleKey.D => new PageDown(),
                ConsoleKey.U => new PageUp(),
                _ => null,
            };
        }

        if (shift)
        {
            return key.Key switch
            {
                ConsoleKey.Q => new GoToScreen(TuiScreen.Quickstart),
                ConsoleKey.K => new GoToScreen(TuiScreen.Keys),
                ConsoleKey.P => new GoToScreen(TuiScreen.PlayerTools),
                ConsoleKey.G => new NavigateLast(),
                ConsoleKey.Tab => new PreviousPanel(),
                _ => null,
            };
        }

        return key.Key switch
        {
            ConsoleKey.J or ConsoleKey.DownArrow => new NavigateDown(),
            ConsoleKey.K or ConsoleKey.UpArrow => new NavigateUp(),
            ConsoleKey.PageDown => new PageDown(),
            ConsoleKey.PageUp => new PageUp(),
            ConsoleKey.Home or ConsoleKey.G => new NavigateFirst(),
            ConsoleKey.End => new NavigateLast(),
            ConsoleKey.Tab or ConsoleKey.L or ConsoleKey.RightArrow => new NextPanel(),
            ConsoleKey.H or ConsoleKey.LeftArrow => new PreviousPanel(),
            ConsoleKey.Enter => new SelectItem(),
            ConsoleKey.Spacebar => new ToggleSelection(),
            ConsoleKey.R => new RefreshWorkspace(),
            ConsoleKey.Divide or ConsoleKey.Oem2 => new OpenFilter(),
            ConsoleKey.D1 => new GoToScreen(TuiScreen.Dashboard),
            ConsoleKey.D2 => new GoToScreen(TuiScreen.Versions),
            ConsoleKey.D3 => new GoToScreen(TuiScreen.Settings),
            ConsoleKey.D4 => new GoToScreen(TuiScreen.Keys),
            ConsoleKey.D5 => new GoToScreen(TuiScreen.PlayerTools),
            ConsoleKey.Escape => Escape(state),
            ConsoleKey.Q => new RequestQuit(),
            _ => null,
        };
    }

    private static ITuiMessage? Escape(TuiState state)
    {
        if (state.Error is not null) return new DismissError();
        if (!string.IsNullOrEmpty(state.FileList.Filter)) return new ClearFilter();
        if (state.ScreenHistory.Count > 0) return new GoBack();
        return new RequestQuit();
    }

    private static ITuiMessage? FormKey(ConsoleKeyInfo key, FormState form, bool shift)
    {
        switch (key.Key)
        {
            case ConsoleKey.Enter:
                return new FormSubmit();
            case ConsoleKey.Escape:
                return new FormCancel();
            case ConsoleKey.Tab:
                return new FormFocus(shift ? -1 : 1);
            case ConsoleKey.DownArrow:
                return new FormFocus(1);
            case ConsoleKey.UpArrow:
                return new FormFocus(-1);
        }

        var field = form.Fields[form.Focus];
        if (field.Kind is FieldKind.Toggle or FieldKind.Choice)
        {
            return key.Key switch
            {
                ConsoleKey.Spacebar or ConsoleKey.RightArrow => new FormToggle(1),
                ConsoleKey.LeftArrow => new FormToggle(-1),
                _ => null,
            };
        }

        if (key.Key == ConsoleKey.Backspace) return field.Text.Length > 0 ? new FormEdit(field.Text[..^1]) : null;
        return IsPrintable(key) ? new FormEdit(field.Text + key.KeyChar) : null;
    }

    private static ITuiMessage? DialogKey(ConsoleKeyInfo key, DialogState dialog) => dialog.Type switch
    {
        // Confirmations guard destructive actions: only `y` confirms; Enter cancels like the CLI's default No.
        DialogType.Confirm => key.Key switch
        {
            ConsoleKey.Y => new DialogConfirmed(),
            ConsoleKey.N or ConsoleKey.Escape or ConsoleKey.Enter => new DialogCancelled(),
            _ => null,
        },
        DialogType.Selection => key.Key switch
        {
            ConsoleKey.UpArrow or ConsoleKey.K => new DialogMove(-1),
            ConsoleKey.DownArrow or ConsoleKey.J => new DialogMove(1),
            ConsoleKey.Enter => new DialogConfirmed(),
            ConsoleKey.Escape => new CloseDialog(),
            _ => null,
        },
        _ => key.Key is ConsoleKey.Enter or ConsoleKey.Escape ? new CloseDialog() : null,
    };

    private static ITuiMessage? InputKey(ConsoleKeyInfo key, InputState input) => key.Key switch
    {
        ConsoleKey.Enter => new InputSubmitted(),
        ConsoleKey.Escape => new ExitInputMode(),
        ConsoleKey.Backspace => input.Text.Length > 0 ? new InputChanged(input.Text[..^1]) : null,
        _ => IsPrintable(key) ? new InputChanged(input.Text + key.KeyChar) : null,
    };

    private static bool IsPrintable(ConsoleKeyInfo key) => key.KeyChar != '\0' && !char.IsControl(key.KeyChar);
}
