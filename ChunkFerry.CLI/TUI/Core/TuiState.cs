using ChunkFerry.CLI.Services;

namespace ChunkFerry.CLI.TUI.Core;

/// <summary>
/// The whole TUI state. Immutable: <see cref="TuiUpdate.Update"/> returns a new state for every message. Everything shown
/// comes from service results (<see cref="StatusResult"/>, operation outcomes); nothing here reads the disk.
/// </summary>
public sealed record TuiState
{
    public TuiScreen CurrentScreen { get; init; } = TuiScreen.Dashboard;

    public IReadOnlyList<TuiScreen> ScreenHistory { get; init; } = [];

    public TuiPanel ActivePanel { get; init; } = TuiPanel.FileList;

    public WorkspaceState Workspace { get; init; } = new();

    public FileListState FileList { get; init; } = new();

    /// <summary>The service operation in flight (at most one).</summary>
    public OperationState Operation { get; init; } = new();

    /// <summary>The last finished operation other than the background loads (status, files): what the screens show.</summary>
    public OperationOutcome? LastOutcome { get; init; }

    /// <summary>The last failure: shown under the status bar until the next operation starts or Esc dismisses it.</summary>
    public ErrorBanner? Error { get; init; }

    public FormState? Form { get; init; }

    /// <summary>The last submitted values of each form, so reopening it starts from them.</summary>
    public IReadOnlyDictionary<FormKind, FormState> SavedForms { get; init; } = new Dictionary<FormKind, FormState>();

    public DialogState? Dialog { get; init; }

    /// <summary>The file filter being typed.</summary>
    public InputState? Input { get; init; }

    public StatusMessage? Status { get; init; }

    /// <summary>Re-run after the owner enters missing credentials (a publish or republish that failed with <c>credentials.missing</c>).</summary>
    public ServiceCommand? PendingRetry { get; init; }

    /// <summary>The republish a preview was run for, waiting for the owner's confirmation.</summary>
    public RepublishRequest? PendingRepublish { get; init; }

    public TerminalSize Terminal { get; init; } = new(80, 24);

    public bool IsRunning { get; init; } = true;

    /// <summary>The state before the first status load of the folder at <paramref name="workspacePath"/>.</summary>
    /// <param name="credentialStore">Where publish credentials are stored (<see cref="Services.Credentials.ICredentialStore.Description"/>).</param>
    public static TuiState Initial(string workspacePath, string credentialStore) => new()
    {
        Workspace = new WorkspaceState { Path = workspacePath, CredentialStore = credentialStore },
    };
}

/// <summary>The workspace as the last <c>status</c> reported it, plus the channel and version the owner selected.</summary>
public sealed record WorkspaceState
{
    /// <summary>The folder the TUI works on: where it was opened, then the workspace root once found.</summary>
    public string Path { get; init; } = string.Empty;

    /// <summary>A status load finished (successfully or not).</summary>
    public bool Loaded { get; init; }

    /// <summary>A workspace exists at or above <see cref="Path"/>.</summary>
    public bool Found { get; init; }

    public string ProjectName { get; init; } = string.Empty;

    public string ProjectId { get; init; } = string.Empty;

    public IReadOnlyList<ChannelStatus> Channels { get; init; } = [];

    /// <summary>Built versions of every channel, newest first within a channel.</summary>
    public IReadOnlyList<VersionSummary> Versions { get; init; } = [];

    public string CurrentChannel { get; init; } = string.Empty;

    public string? CurrentVersion { get; init; }

    /// <summary>The highlighted row of the Versions panel (within <see cref="ChannelVersions"/>).</summary>
    public int VersionIndex { get; init; }

    public string CredentialStore { get; init; } = string.Empty;

    public ChannelStatus? Channel => Channels.FirstOrDefault(c => c.Id == CurrentChannel);

    public IReadOnlyList<VersionSummary> ChannelVersions => Versions.Where(v => v.Channel == CurrentChannel).ToList();

    public VersionSummary? CurrentVersionSummary =>
        Versions.FirstOrDefault(v => v.Channel == CurrentChannel && v.Version == CurrentVersion);

    public bool HasPublishedVersion => Channels.Any(c => c.CurrentVersion is not null);

    /// <summary>Quickstart is offered only for a folder without a workspace, or a workspace with nothing published.</summary>
    public bool QuickstartOffered => Loaded && (!Found || !HasPublishedVersion);
}

/// <summary>The files of the selected version (from <c>status --files</c>).</summary>
public sealed record FileListState
{
    /// <summary>The channel and version listed; null before the first listing.</summary>
    public string? Channel { get; init; }

    public string? Version { get; init; }

    public IReadOnlyList<FileEntry> AllFiles { get; init; } = [];

    public IReadOnlyList<FileEntry> FilteredFiles { get; init; } = [];

    public int SelectedIndex { get; init; }

    public int ScrollOffset { get; init; }

    public int VisibleCount { get; init; } = 20;

    public string Filter { get; init; } = string.Empty;

    public IReadOnlySet<string> SelectedPaths { get; init; } = new HashSet<string>();

    public FileEntry? SelectedFile =>
        SelectedIndex >= 0 && SelectedIndex < FilteredFiles.Count ? FilteredFiles[SelectedIndex] : null;

    /// <summary>The multi-selection, else the highlighted file.</summary>
    public IReadOnlyList<string> TargetPaths =>
        SelectedPaths.Count > 0 ? SelectedPaths.Order(StringComparer.Ordinal).ToList()
        : SelectedFile is { } file ? [file.Path]
        : [];

    public FileListState WithFilter(string filter)
    {
        var filtered = string.IsNullOrWhiteSpace(filter)
            ? AllFiles
            : AllFiles.Where(f => f.Path.Contains(filter, StringComparison.OrdinalIgnoreCase)).ToList();

        return this with
        {
            Filter = filter,
            FilteredFiles = filtered,
            SelectedIndex = Math.Min(SelectedIndex, Math.Max(0, filtered.Count - 1)),
            ScrollOffset = 0,
        };
    }
}

/// <summary>The running operation: what it is, since when, and the last progress it reported.</summary>
public sealed record OperationState
{
    /// <summary>The command being run; null when idle.</summary>
    public ServiceCommand? Command { get; init; }

    public DateTime? StartedAt { get; init; }

    /// <summary>The runner's id for the call, once <see cref="OperationStarted"/> arrived; 0 before.</summary>
    public long RunId { get; init; }

    public OwnerProgress? Progress { get; init; }

    /// <summary>The most recent notices (newest last, at most <see cref="MaxNotices"/>).</summary>
    public IReadOnlyList<OwnerNotice> Notices { get; init; } = [];

    public bool CancelRequested { get; init; }

    public const int MaxNotices = 5;

    public bool IsRunning => Command is not null;

    public string? Name => Command?.Operation;
}

/// <summary>A finished operation as the screens show it.</summary>
/// <param name="Summary">The CLI's human rendering of the result data (empty when there is none).</param>
public sealed record OperationOutcome(
    string Operation,
    bool Ok,
    int ExitCode,
    ServiceError? Error,
    IReadOnlyList<ServiceWarning> Warnings,
    IReadOnlyList<string> Summary);

/// <summary>A failed operation's error, with its exit code (what the same command would have exited with).</summary>
public sealed record ErrorBanner(string Operation, int ExitCode, string Code, string Message, string? Hint, string? Inner);

/// <summary>Which form is open; each builds one service request.</summary>
public enum FormKind
{
    Build,
    Publish,
    Promote,
    Republish,
    Quickstart,
    Storage,
    Credentials,
    Keygen,
    Sign,
    PlayerTools,
}

public enum FieldKind
{
    Text,

    /// <summary>Text that is never shown (a secret key).</summary>
    Secret,

    /// <summary>Yes/no, toggled with Space.</summary>
    Toggle,

    /// <summary>One of <see cref="FormField.Choices"/>, cycled with Space or Left/Right.</summary>
    Choice,
}

public sealed record FormField(string Key, string Label, FieldKind Kind, string Text = "", bool On = false,
    IReadOnlyList<string>? Choices = null, int Choice = 0, string? Hint = null)
{
    public string Value => Kind == FieldKind.Choice && Choices is { Count: > 0 } ? Choices[Math.Clamp(Choice, 0, Choices.Count - 1)] : Text;
}

/// <summary>An open form: its fields and the focused one.</summary>
public sealed record FormState(FormKind Kind, string Title, IReadOnlyList<FormField> Fields, int Focus = 0)
{
    public FormField this[string key] => Fields.First(f => f.Key == key);

    public FormState With(string key, Func<FormField, FormField> change) =>
        this with { Fields = Fields.Select(f => f.Key == key ? change(f) : f).ToList() };
}

public sealed record DialogState
{
    public required string Title { get; init; }

    public required string Message { get; init; }

    /// <summary>Lines shown under the message, one row each (for example the folders a cleanup would delete).</summary>
    public IReadOnlyList<string>? Details { get; init; }

    public DialogType Type { get; init; } = DialogType.Info;

    /// <summary>Dispatched when a confirm dialog is confirmed.</summary>
    public ITuiMessage? OnConfirm { get; init; }

    /// <summary>A selection dialog's choices; <see cref="ChoiceMessages"/> holds what each one dispatches.</summary>
    public IReadOnlyList<string>? Choices { get; init; }

    public IReadOnlyList<ITuiMessage>? ChoiceMessages { get; init; }

    public int SelectedChoice { get; init; }
}

public enum DialogType
{
    Info,
    Warning,
    Error,
    Confirm,
    Selection,
}

/// <summary>The filter line being typed.</summary>
public sealed record InputState(string Prompt, string Text = "");

public sealed record StatusMessage
{
    public required string Text { get; init; }

    public StatusType Type { get; init; } = StatusType.Info;

    public DateTime CreatedAt { get; init; } = DateTime.UtcNow;

    /// <summary>How long it is shown (null: until replaced).</summary>
    public TimeSpan? Duration { get; init; }

    public bool IsExpired => Duration.HasValue && DateTime.UtcNow - CreatedAt > Duration.Value;
}

public sealed record TerminalSize(int Width, int Height)
{
    public bool IsTooSmall => Width < 60 || Height < 15;

    public int MaxVisibleFiles => Math.Max(5, Height - 8);
}
