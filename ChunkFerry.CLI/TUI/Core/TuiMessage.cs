using ChunkFerry.CLI.Services;
using ChunkFerry.Common.Manifest;

namespace ChunkFerry.CLI.TUI.Core;

/// <summary>Everything that changes the TUI state: key actions and service-operation events. Plain data.</summary>
public interface ITuiMessage;

#region Navigation

public sealed record NavigateDown : ITuiMessage;

public sealed record NavigateUp : ITuiMessage;

public sealed record NavigateFirst : ITuiMessage;

public sealed record NavigateLast : ITuiMessage;

public sealed record PageDown : ITuiMessage;

public sealed record PageUp : ITuiMessage;

public sealed record NextPanel : ITuiMessage;

public sealed record PreviousPanel : ITuiMessage;

public sealed record GoToScreen(TuiScreen Screen) : ITuiMessage;

public sealed record GoBack : ITuiMessage;

#endregion

#region Selection and files

/// <summary>Enter on a list: a version in the Versions screen opens its files; a channel moves to its versions.</summary>
public sealed record SelectItem : ITuiMessage;

public sealed record ToggleSelection : ITuiMessage;

public sealed record SelectAll : ITuiMessage;

public sealed record ClearSelection : ITuiMessage;

/// <summary>Opens the strategy choice for the selected file(s).</summary>
public sealed record OpenStrategyDialog : ITuiMessage;

/// <summary>Overrides the strategy of the selected file(s) in the selected version (<c>files set-strategy</c>).</summary>
public sealed record ChangeStrategy(UpdateStrategy NewStrategy) : ITuiMessage;

/// <summary>Asks to exclude the selected file(s) from the next build (<c>files remove</c>).</summary>
public sealed record RemoveFiles : ITuiMessage;

/// <summary>Reloads the workspace status and the selected version's files.</summary>
public sealed record RefreshWorkspace : ITuiMessage;

/// <summary>Asks to delete old local version folders of the channel (<c>versions cleanup</c>).</summary>
public sealed record CleanupVersions : ITuiMessage;

#endregion

#region Filter

public sealed record OpenFilter : ITuiMessage;

public sealed record ClearFilter : ITuiMessage;

public sealed record InputChanged(string Text) : ITuiMessage;

public sealed record InputSubmitted : ITuiMessage;

public sealed record ExitInputMode : ITuiMessage;

#endregion

#region Dialogs and forms

public sealed record CloseDialog : ITuiMessage;

public sealed record DialogConfirmed : ITuiMessage;

public sealed record DialogCancelled : ITuiMessage;

public sealed record DialogMove(int Delta) : ITuiMessage;

public sealed record OpenForm(FormKind Kind) : ITuiMessage;

/// <summary>The focused text field's new text.</summary>
public sealed record FormEdit(string Text) : ITuiMessage;

public sealed record FormFocus(int Delta) : ITuiMessage;

/// <summary>Flips the focused toggle, or moves the focused choice by <paramref name="Delta"/>.</summary>
public sealed record FormToggle(int Delta = 1) : ITuiMessage;

public sealed record FormSubmit : ITuiMessage;

public sealed record FormCancel : ITuiMessage;

/// <summary>Runs <paramref name="Command"/> (what a confirm dialog dispatches).</summary>
public sealed record RunCommand(ServiceCommand Command) : ITuiMessage;

#endregion

#region Operations

/// <summary>Ctrl+C or the screen's cancel key: cancels the running operation.</summary>
public sealed record CancelOperation : ITuiMessage;

/// <summary>The runner started <paramref name="Operation"/>.</summary>
/// <param name="RunId">The runner's id for this call (positive); its <see cref="OperationCompleted"/> carries the same.</param>
public sealed record OperationStarted(string Operation, DateTime StartedAt, long RunId = 0) : ITuiMessage;

/// <summary>Progress the running service reported.</summary>
public sealed record OperationProgress(OwnerEvent Event) : ITuiMessage;

/// <summary>The running service returned (or was cancelled, or threw: then a failed result).</summary>
/// <param name="Summary">The CLI's human rendering of <paramref name="Result"/>'s data, one entry per line.</param>
/// <param name="RunId">
/// The id of the call (as in its <see cref="OperationStarted"/>), or <see cref="RefusedRunId"/> for a call the runner
/// refused because another one was running (it never started).
/// </param>
public sealed record OperationCompleted(string Operation, ServiceResult<object> Result, IReadOnlyList<string> Summary, long RunId = 0)
    : ITuiMessage
{
    public const long RefusedRunId = -1;
}

#endregion

#region Lifecycle

/// <summary>A raw key press; <see cref="TuiApplication"/> maps it with <see cref="KeyDispatcher"/> against the current state.</summary>
public sealed record KeyPressed(ConsoleKeyInfo Key) : ITuiMessage;

public sealed record RequestQuit : ITuiMessage;

public sealed record TerminalResized(int Width, int Height) : ITuiMessage;

public sealed record ClearStatus : ITuiMessage;

/// <summary>Esc: hides the error banner.</summary>
public sealed record DismissError : ITuiMessage;

public sealed record ShowStatus(string Message, StatusType Type = StatusType.Info) : ITuiMessage;

#endregion

public enum StatusType
{
    Info,
    Success,
    Warning,
    Error,
}

public enum TuiScreen
{
    Dashboard,
    Versions,
    Build,
    Settings,
    Publish,
    Quickstart,
    Keys,
    PlayerTools,
}

public enum TuiPanel
{
    FileList,
    Details,
    Channels,
    Versions,
}
