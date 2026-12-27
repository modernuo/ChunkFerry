using ChunkFerry.CLI.Services;
using ChunkFerry.Common.Manifest;

namespace ChunkFerry.CLI.TUI.Core;

/// <summary>
/// The pure reducer: <c>(state, message) -> (state, command?)</c>. It never calls a service; a returned
/// <see cref="ServiceCommand"/> is a description that <see cref="TuiApplication"/> runs through
/// <see cref="Integration.ServiceRunner"/>, whose events come back here as messages.
/// </summary>
public static class TuiUpdate
{
    public static (TuiState State, ServiceCommand? Command) Update(TuiState state, ITuiMessage message)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(message);

        return message switch
        {
            NavigateDown => (Move(state, 1), null),
            NavigateUp => (Move(state, -1), null),
            NavigateFirst => (Move(state, int.MinValue / 2), null),
            NavigateLast => (Move(state, int.MaxValue / 2), null),
            PageDown => (Move(state, state.FileList.VisibleCount), null),
            PageUp => (Move(state, -state.FileList.VisibleCount), null),
            NextPanel => (CyclePanel(state, 1), null),
            PreviousPanel => (CyclePanel(state, -1), null),
            GoToScreen(var screen) => GoTo(state, screen),
            GoBack => Back(state),

            SelectItem => Select(state),
            ToggleSelection => (Toggle(state), null),
            SelectAll => (state with { FileList = state.FileList with { SelectedPaths = state.FileList.FilteredFiles.Select(f => f.Path).ToHashSet() } }, null),
            ClearSelection => (state with { FileList = state.FileList with { SelectedPaths = new HashSet<string>() } }, null),
            OpenStrategyDialog => (StrategyDialog(state), null),
            ChangeStrategy(var strategy) => SetStrategy(state with { Dialog = null }, strategy),
            RemoveFiles => (ExcludeDialog(state), null),
            RefreshWorkspace => Issue(state, LoadStatus(state)),
            CleanupVersions => CleanupPreview(state),

            OpenFilter => (state with { Input = new InputState("Filter", state.FileList.Filter) }, null),
            ClearFilter => (state with { FileList = state.FileList.WithFilter(string.Empty) }, null),
            InputChanged(var text) when state.Input is not null =>
                (state with { Input = state.Input with { Text = text }, FileList = state.FileList.WithFilter(text) }, null),
            InputSubmitted or ExitInputMode => (state with { Input = null }, null),

            CloseDialog => (CloseDialogState(state), null),
            DialogCancelled => (CloseDialogState(state), null),
            DialogConfirmed => ConfirmDialog(state),
            DialogMove(var delta) when state.Dialog is { Choices: { Count: > 0 } choices } dialog =>
                (state with { Dialog = dialog with { SelectedChoice = Math.Clamp(dialog.SelectedChoice + delta, 0, choices.Count - 1) } }, null),

            OpenForm(var kind) => (state with { Form = TuiForms.Open(kind, state), Dialog = null, Input = null }, null),
            FormEdit(var text) when state.Form is { } form => (state with { Form = EditField(form, text) }, null),
            FormFocus(var delta) when state.Form is { } form =>
                (state with { Form = form with { Focus = Wrap(form.Focus + delta, form.Fields.Count) } }, null),
            FormToggle(var delta) when state.Form is { } form => (state with { Form = ToggleField(form, delta) }, null),
            FormSubmit when state.Form is { } form => SubmitForm(state, form),
            FormCancel when state.Form is { } form => (CancelForm(state, form), null),

            RunCommand(var command) => Issue(state with { Dialog = null }, command),
            CancelOperation => Cancel(state),
            OperationStarted(var operation, var at, var runId) when state.Operation.Name == operation =>
                (state with { Operation = state.Operation with { StartedAt = at, RunId = runId } }, null),
            OperationProgress(var ownerEvent) when state.Operation.IsRunning => (Progress(state, ownerEvent), null),
            OperationCompleted completed => Completed(state, completed),

            RequestQuit => (state with { IsRunning = false }, null),
            TerminalResized(var width, var height) => (Resize(state, width, height), null),
            ClearStatus => (state with { Status = null }, null),
            DismissError => (state with { Error = null }, null),
            ShowStatus(var text, var type) => (WithStatus(state, text, type), null),
            _ => (state, null),
        };
    }

    #region Commands

    /// <summary>Starts <paramref name="command"/> unless an operation is already running (one at a time).</summary>
    private static (TuiState, ServiceCommand?) Issue(TuiState state, ServiceCommand command)
    {
        if (state.Operation.IsRunning)
            return (WithStatus(state, $"{state.Operation.Name} is still running (Ctrl+C cancels it)", StatusType.Warning), null);

        return (state with { Operation = new OperationState { Command = command }, Error = null }, command);
    }

    private static (TuiState, ServiceCommand?) Cancel(TuiState state) =>
        state.Operation is { IsRunning: true, CancelRequested: false }
            ? (WithStatus(state with { Operation = state.Operation with { CancelRequested = true } },
                $"Cancelling {state.Operation.Name}...", StatusType.Warning), new CancelRunningCommand())
            : (state, null);

    private static LoadStatusCommand LoadStatus(TuiState state) =>
        new(new StatusRequest(state.Workspace.Path, IncludeVersions: true));

    private static LoadFilesCommand LoadFiles(TuiState state, string channel, string version) =>
        new(new StatusRequest(state.Workspace.Path, channel, FilesOfVersion: version));

    /// <summary>Loads the selected version's files when the file list shows another one.</summary>
    private static (TuiState, ServiceCommand?) EnsureFiles(TuiState state)
    {
        var ws = state.Workspace;
        if (ws.CurrentVersion is null)
            return (state with { FileList = new FileListState { VisibleCount = state.Terminal.MaxVisibleFiles } }, null);
        if (state.FileList.Channel == ws.CurrentChannel && state.FileList.Version == ws.CurrentVersion) return (state, null);
        return Issue(state, LoadFiles(state, ws.CurrentChannel, ws.CurrentVersion));
    }

    #endregion

    #region Operation events

    private static TuiState Progress(TuiState state, OwnerEvent ownerEvent) => ownerEvent switch
    {
        OwnerProgress progress => state with { Operation = state.Operation with { Progress = progress } },
        OwnerNotice notice => state with
        {
            Operation = state.Operation with
            {
                Notices = state.Operation.Notices.Append(notice).TakeLast(OperationState.MaxNotices).ToList(),
            },
        },
        _ => state,
    };

    private static (TuiState, ServiceCommand?) Completed(TuiState state, OperationCompleted completed)
    {
        var (operation, result, summary) = (completed.Operation, completed.Result, completed.Summary);

        // Only the running call's own completion ends it. A refused call (the runner was busy) that is not the command
        // this state issued, or a completion of another run, leaves the running operation's state alone.
        var running = state.Operation;
        var refusedOther = completed.RunId == OperationCompleted.RefusedRunId
                           && !(running.IsRunning && running.RunId == 0 && running.Name == operation);
        var otherRun = completed.RunId > 0 && running.RunId > 0 && completed.RunId != running.RunId;
        if (refusedOther || otherRun)
        {
            return (running.IsRunning
                ? WithStatus(state, $"{operation} was not run: {running.Name} is still running (Ctrl+C cancels it)", StatusType.Warning)
                : state, null);
        }

        var command = state.Operation.Command;
        state = state with { Operation = new OperationState() };

        if (!TuiOperations.IsLoad(operation)
            && operation is not (TuiOperations.RollbackPreview or TuiOperations.CleanupPreview or TuiOperations.Credentials))
        {
            state = state with { LastOutcome = new OperationOutcome(operation, result.Ok, result.ExitCode, result.Error, result.Warnings, summary) };
        }

        if (result.ExitCode == ExitCodes.Cancelled)
        {
            return (WithStatus(state with { PendingRollback = null }, $"{operation} cancelled", StatusType.Warning), null);
        }

        return result.Ok ? Succeeded(state, operation, command, result) : Failed(state, operation, command, result);
    }

    private static (TuiState, ServiceCommand?) Failed(TuiState state, string operation, ServiceCommand? command, ServiceResult<object> result)
    {
        var error = result.Error ?? new ServiceError("tui.unexpected", $"{operation} failed.");

        // No workspace here: the TUI offers quickstart instead of an error.
        if (operation == TuiOperations.Status && error.Code == "workspace.notFound")
        {
            var ws = state.Workspace with { Loaded = true, Found = false, Channels = [], Versions = [], CurrentVersion = null, ProjectName = "" };
            state = state with { Workspace = ws, FileList = new FileListState { VisibleCount = state.Terminal.MaxVisibleFiles } };
            if (state.CurrentScreen == TuiScreen.Dashboard && state.ScreenHistory.Count == 0)
                state = state with { CurrentScreen = TuiScreen.Quickstart };
            return (state, null);
        }

        if (operation == TuiOperations.Status) state = state with { Workspace = state.Workspace with { Loaded = true } };

        state = state with
        {
            Error = new ErrorBanner(operation, result.ExitCode, error.Code, error.Message, error.Hint, error.Inner),
            PendingRollback = null,
        };

        // Missing credentials in a terminal session: ask for them, then retry (saved only if the owner agrees).
        if (error.Code == "credentials.missing" && command is PublishCommand or RollbackCommand)
        {
            return (WithStatus(state with { PendingRetry = command, Form = TuiForms.Create(FormKind.Credentials, state) },
                "Enter publish credentials to retry", StatusType.Warning), null);
        }

        if (error.Code == "promote.targetExists" && command is PromoteCommand promote)
        {
            var request = promote.Request;
            return (state with
            {
                Error = null,
                Dialog = new DialogState
                {
                    Title = "Replace version",
                    Message = $"{request.ToChannel}/{request.As ?? request.Version} already exists. Replace it?",
                    Type = DialogType.Confirm,
                    OnConfirm = new RunCommand(new PromoteCommand(request with { Force = true })),
                },
            }, null);
        }

        return (WithStatus(state, $"{operation} failed (exit {result.ExitCode})", StatusType.Error), null);
    }

    private static (TuiState, ServiceCommand?) Succeeded(TuiState state, string operation, ServiceCommand? command, ServiceResult<object> result)
    {
        switch (result.Data)
        {
            case StatusResult status when operation == TuiOperations.Status:
                return EnsureFiles(ApplyStatus(state, status));

            case StatusResult { Files: { } files } when operation == TuiOperations.Files:
                return (state with
                {
                    FileList = new FileListState
                    {
                        Channel = files.Channel,
                        Version = files.Version,
                        AllFiles = files.Entries,
                        VisibleCount = state.Terminal.MaxVisibleFiles,
                    }.WithFilter(state.FileList.Filter),
                }, null);

            case BuildResult build:
                if (!build.DryRun)
                    state = state with { Workspace = state.Workspace with { CurrentChannel = build.Channel, CurrentVersion = build.Version } };
                state = WithStatus(state, build.Signed ? $"Built {build.Channel}/{build.Version}" : $"Built {build.Channel}/{build.Version} (UNSIGNED)",
                    build.Signed ? StatusType.Success : StatusType.Warning);
                return Issue(state, LoadStatus(state));

            case PublishResult publish:
                state = state with { Status = PublishCompletedStatus(publish) };
                return Issue(state, LoadStatus(state));

            case RollbackResult plan when operation == TuiOperations.RollbackPreview && command is RollbackCommand preview:
            {
                var confirmed = preview.Request with { ToVersion = plan.To, DryRun = false };
                var left = result.Warnings.FirstOrDefault(w => w.Code == ReleaseService.RollbackFilesLeftCode);
                return (state with
                {
                    PendingRollback = confirmed,
                    Dialog = new DialogState
                    {
                        Title = "Roll back",
                        Message = $"Roll {plan.Channel} back from {plan.From} to {plan.To}? This re-signs and uploads channel.json.",
                        Details = left is null ? null : [left.Message],
                        Type = DialogType.Confirm,
                        OnConfirm = new RunCommand(new RollbackCommand(confirmed)),
                    },
                }, null);
            }

            case RollbackResult rolled:
                state = WithStatus(state with { PendingRollback = null }, $"Rolled {rolled.Channel} back from {rolled.From} to {rolled.To}", StatusType.Success);
                return Issue(state, LoadStatus(state));

            case PromoteResult promoted:
                state = WithStatus(state, $"Promoted to {promoted.Channel}/{promoted.NewVersion} (staged)", StatusType.Success);
                return Issue(state, LoadStatus(state));

            case QuickstartResult quick:
                state = state with { Workspace = state.Workspace with { Path = quick.WorkspacePath } };
                state = WithStatus(state, $"Published {quick.Channel}/{quick.Version}", StatusType.Success);
                return Issue(state, LoadStatus(state));

            case InitResult:
                state = WithStatus(state, "Storage settings saved", StatusType.Success);
                return Issue(state, LoadStatus(state));

            case Services.Credentials.CredentialsEntered entered:
                state = WithStatus(state, entered.Saved ? $"Credentials saved to {entered.Store}" : "Credentials used for this session only",
                    StatusType.Success);
                if (state.PendingRetry is { } retry) return Issue(state with { PendingRetry = null }, retry);
                return (state, null);

            case FileStrategyResult or IReadOnlyList<FileStrategyResult>:
                state = WithStatus(state, "Strategy changed; publish to upload the new manifest", StatusType.Success);
                return state.Workspace.CurrentVersion is { } version
                    ? Issue(state, LoadFiles(state, state.Workspace.CurrentChannel, version))
                    : (state, null);

            case ManagedRulesResult or IReadOnlyList<ManagedRulesResult>:
                return (WithStatus(state, "Excluded from the next build", StatusType.Success), null);

            case VersionsCleanupResult plan when operation == TuiOperations.CleanupPreview && command is CleanupCommand preview:
                return (CleanupDialog(state, plan, preview.Request with { DryRun = false }), null);

            case VersionsCleanupResult cleaned:
                state = WithStatus(state, $"Deleted {cleaned.Deleted.Count} old version folder(s)", StatusType.Success);
                return Issue(state, LoadStatus(state));

            default:
                var warning = result.Warnings.Count > 0;
                return (WithStatus(state, warning ? $"{operation} done, with warnings" : $"{operation} done",
                    warning ? StatusType.Warning : StatusType.Success), null);
        }
    }

    /// <summary>
    /// The final publish status line, carrying the signing status: "Publish completed — signed by &lt;ids&gt;", or a
    /// warning for an unsigned release.
    /// </summary>
    public static StatusMessage PublishCompletedStatus(PublishResult result)
    {
        var what = result.ChannelJsonUpdated ? "Publish completed" : "Upload completed (channel.json unchanged)";
        return new StatusMessage
        {
            Text = result.Signed ? $"{what} — signed by {string.Join(", ", result.KeyIds)}" : $"{what} — UNSIGNED release",
            Type = result.Signed ? StatusType.Success : StatusType.Warning,
            Duration = TimeSpan.FromSeconds(result.Signed ? 5 : 10),
        };
    }

    private static TuiState ApplyStatus(TuiState state, StatusResult status)
    {
        var ws = state.Workspace;
        var channels = status.Channels;
        var versions = status.Versions ?? [];
        var channel = channels.Any(c => c.Id == ws.CurrentChannel)
            ? ws.CurrentChannel
            : status.Workspace?.DefaultChannel ?? channels.FirstOrDefault()?.Id ?? string.Empty;
        var channelVersions = versions.Where(v => v.Channel == channel).ToList();
        var version = ws.CurrentVersion is { } v && channelVersions.Any(x => x.Version == v) ? v : channelVersions.FirstOrDefault()?.Version;

        return state with
        {
            Workspace = ws with
            {
                Loaded = true,
                Found = status.Workspace is not null,
                Path = status.Workspace?.Path ?? ws.Path,
                ProjectName = status.Workspace?.ProjectName ?? string.Empty,
                ProjectId = status.Workspace?.ProjectId ?? string.Empty,
                Channels = channels,
                Versions = versions,
                CurrentChannel = channel,
                CurrentVersion = version,
                VersionIndex = Math.Clamp(ws.VersionIndex, 0, Math.Max(0, channelVersions.Count - 1)),
            },
        };
    }

    #endregion

    #region Navigation

    private static TuiState Move(TuiState state, int delta)
    {
        if (state.CurrentScreen == TuiScreen.Versions)
        {
            var ws = state.Workspace;
            if (state.ActivePanel == TuiPanel.Channels)
            {
                if (ws.Channels.Count == 0) return state;
                var index = ws.Channels.ToList().FindIndex(c => c.Id == ws.CurrentChannel);
                var next = ws.Channels[Math.Clamp(index + delta, 0, ws.Channels.Count - 1)].Id;
                if (next == ws.CurrentChannel) return state;
                return state with
                {
                    Workspace = ws with
                    {
                        CurrentChannel = next,
                        CurrentVersion = ws.Versions.FirstOrDefault(v => v.Channel == next)?.Version,
                        VersionIndex = 0,
                    },
                };
            }

            var count = ws.ChannelVersions.Count;
            return count == 0 ? state : state with { Workspace = ws with { VersionIndex = Math.Clamp(ws.VersionIndex + delta, 0, count - 1) } };
        }

        if (state.CurrentScreen != TuiScreen.Dashboard) return state;

        var list = state.FileList;
        if (list.FilteredFiles.Count == 0) return state;
        var selected = (int)Math.Clamp((long)list.SelectedIndex + delta, 0, list.FilteredFiles.Count - 1);
        var offset = list.ScrollOffset;
        if (selected < offset) offset = selected;
        if (selected >= offset + list.VisibleCount) offset = selected - list.VisibleCount + 1;
        return state with { FileList = list with { SelectedIndex = selected, ScrollOffset = Math.Max(0, offset) } };
    }

    private static TuiState CyclePanel(TuiState state, int delta)
    {
        TuiPanel[] panels = state.CurrentScreen switch
        {
            TuiScreen.Dashboard => [TuiPanel.FileList, TuiPanel.Details],
            TuiScreen.Versions => [TuiPanel.Channels, TuiPanel.Versions],
            _ => [state.ActivePanel],
        };
        var index = Array.IndexOf(panels, state.ActivePanel);
        return state with { ActivePanel = panels[Wrap(index + delta, panels.Length)] };
    }

    private static (TuiState, ServiceCommand?) GoTo(TuiState state, TuiScreen screen)
    {
        if (state.CurrentScreen == screen) return (state, null);
        if (screen == TuiScreen.Quickstart && !state.Workspace.QuickstartOffered)
        {
            return (WithStatus(state, "Quickstart is for a folder without a workspace or without a published version", StatusType.Info), null);
        }

        state = state with
        {
            CurrentScreen = screen,
            ScreenHistory = state.ScreenHistory.Append(state.CurrentScreen).ToList(),
            ActivePanel = DefaultPanel(screen),
        };
        return screen == TuiScreen.Dashboard && state.Workspace.Found ? EnsureFiles(state) : (state, null);
    }

    private static (TuiState, ServiceCommand?) Back(TuiState state)
    {
        if (state.ScreenHistory.Count == 0) return (state, null);
        var previous = state.ScreenHistory[^1];
        state = state with
        {
            CurrentScreen = previous,
            ScreenHistory = state.ScreenHistory.Take(state.ScreenHistory.Count - 1).ToList(),
            ActivePanel = DefaultPanel(previous),
        };
        return previous == TuiScreen.Dashboard && state.Workspace.Found ? EnsureFiles(state) : (state, null);
    }

    private static TuiPanel DefaultPanel(TuiScreen screen) => screen == TuiScreen.Versions ? TuiPanel.Channels : TuiPanel.FileList;

    private static (TuiState, ServiceCommand?) Select(TuiState state)
    {
        if (state.CurrentScreen != TuiScreen.Versions) return (state, null);
        if (state.ActivePanel == TuiPanel.Channels) return (state with { ActivePanel = TuiPanel.Versions }, null);

        var versions = state.Workspace.ChannelVersions;
        if (versions.Count == 0) return (state, null);
        var version = versions[Math.Clamp(state.Workspace.VersionIndex, 0, versions.Count - 1)].Version;
        state = state with { Workspace = state.Workspace with { CurrentVersion = version } };
        return GoTo(state, TuiScreen.Dashboard);
    }

    private static TuiState Toggle(TuiState state)
    {
        if (state.FileList.SelectedFile is not { } file) return state;
        var paths = state.FileList.SelectedPaths.ToHashSet();
        if (!paths.Remove(file.Path)) paths.Add(file.Path);
        return state with { FileList = state.FileList with { SelectedPaths = paths } };
    }

    private static TuiState Resize(TuiState state, int width, int height)
    {
        var terminal = new TerminalSize(width, height);
        return state with { Terminal = terminal, FileList = state.FileList with { VisibleCount = terminal.MaxVisibleFiles } };
    }

    #endregion

    #region Files

    private static TuiState StrategyDialog(TuiState state)
    {
        var paths = state.FileList.TargetPaths;
        if (paths.Count == 0) return state;
        var strategies = Enum.GetValues<UpdateStrategy>();
        var current = state.FileList.SelectedFile?.Strategy ?? UpdateStrategy.Delta;
        return state with
        {
            Dialog = new DialogState
            {
                Title = paths.Count == 1 ? $"Strategy for {paths[0]}" : $"Strategy for {paths.Count} files",
                Message = $"Override the update strategy in {state.FileList.Channel}/{state.FileList.Version}:",
                Type = DialogType.Selection,
                Choices = strategies.Select(s => s.ToString()).ToList(),
                ChoiceMessages = strategies.Select(s => (ITuiMessage)new ChangeStrategy(s)).ToList(),
                SelectedChoice = Array.IndexOf(strategies, current),
            },
        };
    }

    private static (TuiState, ServiceCommand?) SetStrategy(TuiState state, UpdateStrategy strategy)
    {
        var paths = state.FileList.TargetPaths;
        if (paths.Count == 0 || state.FileList.Version is not { } version || state.FileList.Channel is not { } channel) return (state, null);
        // An anchored path matches exactly that file (a bare name would float to every depth).
        var requests = paths.Select(p => new FileStrategyRequest(state.Workspace.Path, "/" + p, strategy, channel, version)).ToList();
        return Issue(state with { FileList = state.FileList with { SelectedPaths = new HashSet<string>() } }, new SetStrategyCommand(requests));
    }

    private static TuiState ExcludeDialog(TuiState state)
    {
        var paths = state.FileList.TargetPaths;
        if (paths.Count == 0) return state;
        var requests = paths.Select(p => new ManagedRuleEditRequest(state.Workspace.Path, "/" + p, Include: false)).ToList();
        return state with
        {
            Dialog = new DialogState
            {
                Title = "Exclude files",
                Message = paths.Count == 1
                    ? $"Exclude {paths[0]} from the next build? Built versions are not changed."
                    : $"Exclude {paths.Count} files from the next build? Built versions are not changed.",
                Type = DialogType.Confirm,
                OnConfirm = new RunCommand(new ExcludeFilesCommand(requests)),
            },
        };
    }

    /// <summary>Cleanup starts with a dry run, so the confirmation lists exactly the folders it would delete.</summary>
    private static (TuiState, ServiceCommand?) CleanupPreview(TuiState state)
    {
        var channel = state.Workspace.CurrentChannel;
        if (string.IsNullOrEmpty(channel)) return (state, null);
        return Issue(state, new CleanupCommand(new VersionsCleanupRequest(state.Workspace.Path, channel, DryRun: true)));
    }

    /// <summary>Most listing lines a cleanup confirmation shows; the rest are summarised.</summary>
    internal const int CleanupListingLines = 12;

    private static TuiState CleanupDialog(TuiState state, VersionsCleanupResult plan, VersionsCleanupRequest confirmed)
    {
        if (plan.Deleted.Count == 0)
            return WithStatus(state, $"Nothing to clean up in {plan.Channel} (keeping the newest {plan.Keep})", StatusType.Info);

        var listing = new StringWriter();
        Commands.HumanOutput.VersionsCleanup(listing, plan);
        var lines = listing.ToString().ReplaceLineEndings("\n").TrimEnd('\n').Split('\n');
        var shown = lines.Length <= CleanupListingLines
            ? lines
            : [.. lines.Take(CleanupListingLines - 1), $"  ... and {lines.Length - (CleanupListingLines - 1)} more"];
        return state with
        {
            Dialog = new DialogState
            {
                Title = "Clean up versions",
                Message = "Delete these local version folders? Live, staged and locked versions are kept; nothing remote is deleted.",
                Details = shown,
                Type = DialogType.Confirm,
                OnConfirm = new RunCommand(new CleanupCommand(confirmed)),
            },
        };
    }

    #endregion

    #region Dialogs and forms

    private static TuiState CloseDialogState(TuiState state) =>
        state.PendingRollback is not null
            ? WithStatus(state with { Dialog = null, PendingRollback = null }, "Rollback declined; nothing was changed", StatusType.Info)
            : state with { Dialog = null };

    private static (TuiState, ServiceCommand?) ConfirmDialog(TuiState state)
    {
        if (state.Dialog is not { } dialog) return (state, null);
        var next = dialog.ChoiceMessages is { Count: > 0 } choices
            ? choices[Math.Clamp(dialog.SelectedChoice, 0, choices.Count - 1)]
            : dialog.Type == DialogType.Confirm ? dialog.OnConfirm : null;
        state = state with { Dialog = null };
        return next is null ? (state, null) : Update(state, next);
    }

    private static FormState EditField(FormState form, string text)
    {
        var field = form.Fields[form.Focus];
        return field.Kind is FieldKind.Text or FieldKind.Secret ? form.With(field.Key, f => f with { Text = text }) : form;
    }

    private static FormState ToggleField(FormState form, int delta)
    {
        var field = form.Fields[form.Focus];
        return field.Kind switch
        {
            FieldKind.Toggle => form.With(field.Key, f => f with { On = !f.On }),
            FieldKind.Choice when field.Choices is { Count: > 0 } choices => form.With(field.Key, f => f with { Choice = Wrap(f.Choice + delta, choices.Count) }),
            _ => form,
        };
    }

    private static (TuiState, ServiceCommand?) SubmitForm(TuiState state, FormState form)
    {
        var command = TuiForms.ToCommand(form, state);
        var saved = new Dictionary<FormKind, FormState>(state.SavedForms) { [form.Kind] = TuiForms.ForSaving(form) };
        state = state with { Form = null, SavedForms = saved };

        var screen = form.Kind switch
        {
            FormKind.Build => TuiScreen.Build,
            FormKind.Publish => TuiScreen.Publish,
            FormKind.Quickstart => TuiScreen.Quickstart,
            FormKind.Keygen or FormKind.Sign => TuiScreen.Keys,
            FormKind.PlayerTools => TuiScreen.PlayerTools,
            _ => state.CurrentScreen,
        };
        if (screen != state.CurrentScreen)
        {
            state = state with { CurrentScreen = screen, ScreenHistory = state.ScreenHistory.Append(state.CurrentScreen).ToList() };
        }

        return Issue(state, command);
    }

    private static TuiState CancelForm(TuiState state, FormState form)
    {
        state = state with { Form = null };
        return form.Kind == FormKind.Credentials && state.PendingRetry is { } retry
            ? WithStatus(state with { PendingRetry = null }, $"No credentials entered; {retry.Operation} was not retried", StatusType.Warning)
            : state;
    }

    #endregion

    private static TuiState WithStatus(TuiState state, string text, StatusType type) => state with
    {
        Status = new StatusMessage
        {
            Text = text,
            Type = type,
            Duration = TimeSpan.FromSeconds(type is StatusType.Error or StatusType.Warning ? 8 : 4),
        },
    };

    private static int Wrap(int value, int count) => count <= 0 ? 0 : ((value % count) + count) % count;
}
