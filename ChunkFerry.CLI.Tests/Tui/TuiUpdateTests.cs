using ChunkFerry.CLI.Services;
using ChunkFerry.CLI.Services.Credentials;
using ChunkFerry.CLI.Tests.Commands;
using ChunkFerry.CLI.TUI.Core;
using ChunkFerry.CLI.Workspace;
using static ChunkFerry.CLI.Tests.Tui.TuiTestKit;

namespace ChunkFerry.CLI.Tests.Tui;

/// <summary>
/// The reducer and the key-to-service path: each TUI action builds the request record the CLI command builds and calls
/// the same service method, through <c>ServiceRunner</c>.
/// </summary>
public sealed class TuiUpdateTests
{
    private static (TuiState State, ServiceCommand? Command) Press(TuiState state, ConsoleKeyInfo key)
    {
        var message = KeyDispatcher.Dispatch(key, state);
        Assert.NotNull(message);
        return TuiUpdate.Update(state, message);
    }

    [Fact]
    public void Publish_Key_ProducesPublishCommand_WithSelectedVersion()
    {
        var state = Populated();
        state = state with { Workspace = state.Workspace with { CurrentVersion = "1.0.0" } };

        var (opened, none) = Press(state, Key(ConsoleKey.P));
        Assert.Null(none);
        Assert.Equal(FormKind.Publish, opened.Form?.Kind);

        var (submitted, command) = Press(opened, Key(ConsoleKey.Enter));

        var publish = Assert.IsType<PublishCommand>(command);
        Assert.Equal(new PublishRequest(WorkspacePath, "prod", "1.0.0", PublishTarget.ChannelProfile), publish.Request);
        Assert.Equal(TuiScreen.Publish, submitted.CurrentScreen);
        Assert.True(submitted.Operation.IsRunning);
        Assert.Null(submitted.Form);
    }

    [Fact]
    public void OperationCompleted_Failure_SetsErrorBanner_WithExitCodeHint()
    {
        var state = Populated() with
        {
            Operation = new OperationState { Command = new PublishCommand(new PublishRequest(WorkspacePath, "prod", "1.0.0", PublishTarget.ChannelProfile)) },
        };
        var failed = ServiceResult<object>.Fail(ExitCodes.Network, "network.timeout", "The CDN did not answer.", "check the endpoint");

        var (next, command) = TuiUpdate.Update(state, new OperationCompleted(TuiOperations.Publish, failed, []));

        Assert.Null(command);
        Assert.False(next.Operation.IsRunning);
        var banner = Assert.IsType<ErrorBanner>(next.Error);
        Assert.Equal(ExitCodes.Network, banner.ExitCode);
        Assert.Equal("network.timeout", banner.Code);
        Assert.Equal("check the endpoint", banner.Hint);
        Assert.Equal(StatusType.Error, next.Status?.Type);
        Assert.False(next.LastOutcome?.Ok);

        var screen = Render(next, width: 160);
        Assert.Contains("exit 5", screen);
        Assert.Contains("check the endpoint", screen);

        // Esc dismisses it; the next operation clears it too.
        Assert.Null(TuiUpdate.Update(next, KeyDispatcher.Dispatch(Key(ConsoleKey.Escape), next)!).State.Error);
    }

    [Fact]
    public async Task Quickstart_Submit_CallsQuickstartService_OnceWithFormValues()
    {
        var services = new RecordingServices();
        var workspaceExists = false;
        services.Respond = (request, _) => request is StatusRequest && !workspaceExists
            ? ServiceResult<StatusResult>.Fail(ExitCodes.NotConfigured, "workspace.notFound", "No workspace.")
            : null;
        using var app = await StartAsync(services);
        Assert.Equal(TuiScreen.Quickstart, app.State.CurrentScreen);
        Assert.True(app.State.Workspace.QuickstartOffered);

        await PressAsync(app, ConsoleKey.Enter);
        Assert.Equal(FormKind.Quickstart, app.State.Form?.Kind);
        Assert.Equal(WorkspacePath, app.State.Form!["workspace"].Text);
        await FocusAsync(app, "source");
        await TypeAsync(app, "C:/game files");
        await FocusAsync(app, "target");
        await TypeAsync(app, "dir:C:/cdn");
        await FocusAsync(app, "version");
        await TypeAsync(app, "2.0.0");
        workspaceExists = true;
        await PressAsync(app, ConsoleKey.Enter);

        var request = Assert.Single(services.Requests.OfType<QuickstartRequest>());
        Assert.Equal(new QuickstartRequest(WorkspacePath, "C:/game files", new PublishTarget(Directory: "C:/cdn"), "2.0.0"), request);
        Assert.Equal(TuiOperations.Quickstart, app.State.LastOutcome?.Operation);
        Assert.True(app.State.LastOutcome!.Ok);
        Assert.Contains(app.State.LastOutcome.Summary, line => line.Contains("Launcher configuration", StringComparison.Ordinal));
        // The workspace is reloaded afterwards; quickstart is not offered once something is published.
        Assert.IsType<StatusRequest>(services.Requests[^1]);
        Assert.False(app.State.Workspace.QuickstartOffered);
    }

    [Fact]
    public async Task Quickstart_IsNotOffered_WhenAVersionIsPublished()
    {
        using var app = await StartAsync(new RecordingServices());

        await PressAsync(app, ConsoleKey.Q, shift: true);

        Assert.NotEqual(TuiScreen.Quickstart, app.State.CurrentScreen);
        Assert.Contains("Quickstart is for", app.State.Status?.Text);
    }

    [Fact]
    public async Task Rollback_Key_CallsRollbackService()
    {
        var services = new RecordingServices();
        using var app = await StartAsync(services);
        await PressAsync(app, ConsoleKey.D2);
        Assert.Equal(TuiScreen.Versions, app.State.CurrentScreen);

        await PressAsync(app, ConsoleKey.R, shift: true);
        Assert.Equal(FormKind.Rollback, app.State.Form?.Kind);
        await PressAsync(app, ConsoleKey.Enter);

        // A preview first (never a silent rollback), then the owner's confirmation runs it.
        var preview = Assert.Single(services.Requests.OfType<RollbackRequest>());
        Assert.True(preview.DryRun);
        Assert.Equal("prod", preview.Channel);
        Assert.Equal(DialogType.Confirm, app.State.Dialog?.Type);
        Assert.Contains("from 1.0.1 to 1.0.0", app.State.Dialog!.Message);

        await PressAsync(app, ConsoleKey.Y);

        var rollbacks = services.Requests.OfType<RollbackRequest>().ToList();
        Assert.Equal(2, rollbacks.Count);
        Assert.Equal(preview with { ToVersion = "1.0.0", DryRun = false }, rollbacks[1]);
        Assert.Contains("Rolled prod back", app.State.Status?.Text);
    }

    [Fact]
    public async Task Cleanup_Key_ListsTheDryRun_ThenConfirmDeletes()
    {
        var services = new RecordingServices();
        using var app = await StartAsync(services);
        await PressAsync(app, ConsoleKey.D2);

        await PressAsync(app, ConsoleKey.X);

        // A dry run first: the confirmation names the folders it would delete.
        var preview = Assert.Single(services.Requests.OfType<VersionsCleanupRequest>());
        Assert.True(preview.DryRun);
        Assert.Equal("prod", preview.Channel);
        Assert.Equal(DialogType.Confirm, app.State.Dialog?.Type);
        Assert.Contains(app.State.Dialog!.Details!, line => line.Contains("0.9.0", StringComparison.Ordinal));

        await PressAsync(app, ConsoleKey.Y);

        var requests = services.Requests.OfType<VersionsCleanupRequest>().ToList();
        Assert.Equal(2, requests.Count);
        Assert.Equal(preview with { DryRun = false }, requests[1]);
        Assert.Contains("Deleted 1 old version folder", app.State.Status?.Text);
    }

    [Fact]
    public void Cleanup_DryRunFindsNothing_StatusOnly_NoDialog()
    {
        var request = new VersionsCleanupRequest(WorkspacePath, "prod", DryRun: true);
        var state = Populated() with { Operation = new OperationState { Command = new CleanupCommand(request) } };
        var empty = ServiceResult<object>.Success(new VersionsCleanupResult("prod", 10, true, [], [], 0));

        var (next, command) = TuiUpdate.Update(state, new OperationCompleted(TuiOperations.CleanupPreview, empty, []));

        Assert.Null(command);
        Assert.Null(next.Dialog);
        Assert.Contains("Nothing to clean up", next.Status?.Text);
        Assert.Null(next.LastOutcome);
    }

    [Fact]
    public async Task Rollback_Declined_RunsNothing()
    {
        var services = new RecordingServices();
        using var app = await StartAsync(services);
        await PressAsync(app, ConsoleKey.D2);
        await PressAsync(app, ConsoleKey.R, shift: true);
        await PressAsync(app, ConsoleKey.Enter);

        await PressAsync(app, ConsoleKey.N);

        Assert.Single(services.Requests.OfType<RollbackRequest>());
        Assert.Null(app.State.PendingRollback);
        Assert.Contains("declined", app.State.Status?.Text);
    }

    [Theory]
    [InlineData(ConsoleKey.Enter)]
    [InlineData(ConsoleKey.Escape)]
    [InlineData(ConsoleKey.N)]
    public async Task Rollback_ConfirmDialog_OnlyYConfirms(ConsoleKey key)
    {
        var services = new RecordingServices();
        using var app = await StartAsync(services);
        await PressAsync(app, ConsoleKey.D2);
        await PressAsync(app, ConsoleKey.R, shift: true);
        await PressAsync(app, ConsoleKey.Enter);
        Assert.Equal(DialogType.Confirm, app.State.Dialog?.Type);

        await PressAsync(app, key);

        Assert.Null(app.State.Dialog);
        Assert.DoesNotContain(services.Requests.OfType<RollbackRequest>(), r => !r.DryRun);
    }

    [Fact]
    public void ConfirmDialog_Keys_YConfirms_EnterEscNCancel()
    {
        var state = Populated() with { Dialog = new DialogState { Title = "Delete", Message = "Delete?", Type = DialogType.Confirm } };

        Assert.IsType<DialogConfirmed>(KeyDispatcher.Dispatch(Key(ConsoleKey.Y), state));
        Assert.IsType<DialogCancelled>(KeyDispatcher.Dispatch(Key(ConsoleKey.Enter), state));
        Assert.IsType<DialogCancelled>(KeyDispatcher.Dispatch(Key(ConsoleKey.Escape), state));
        Assert.IsType<DialogCancelled>(KeyDispatcher.Dispatch(Key(ConsoleKey.N), state));
    }

    [Fact]
    public void RefusedSecondOperation_DoesNotResetTheRunningOperation()
    {
        var publish = new PublishCommand(new PublishRequest(WorkspacePath, "prod", "1.0.0", PublishTarget.ChannelProfile));
        var state = Populated() with { Operation = new OperationState { Command = publish } };
        state = TuiUpdate.Update(state, new OperationStarted(TuiOperations.Publish, DateTime.UtcNow, RunId: 7)).State;
        var busy = ServiceResult<object>.Fail(ExitCodes.Failure, "tui.busy", "Another operation is still running.");

        var (next, command) = TuiUpdate.Update(state, new OperationCompleted(TuiOperations.Status, busy, [], OperationCompleted.RefusedRunId));

        Assert.Null(command);
        Assert.Same(publish, next.Operation.Command);
        Assert.Equal(7, next.Operation.RunId);
        Assert.Null(next.Error);
        Assert.Equal(StatusType.Warning, next.Status?.Type);

        // The running call's own completion still ends it.
        var done = TuiUpdate.Update(next, new OperationCompleted(TuiOperations.Publish,
            ServiceResult<object>.Fail(ExitCodes.Network, "network.timeout", "timeout"), [], RunId: 7)).State;
        Assert.False(done.Operation.IsRunning);
        Assert.Equal("network.timeout", done.Error?.Code);
    }

    [Fact]
    public void RefusedIssuedCommand_EndsIt()
    {
        // The reducer issued the command and the runner refused it before it started: it is over.
        var status = new LoadStatusCommand(new StatusRequest(WorkspacePath, IncludeVersions: true));
        var state = Populated() with { Operation = new OperationState { Command = status } };
        var busy = ServiceResult<object>.Fail(ExitCodes.Failure, "tui.busy", "Another operation is still running.");

        var next = TuiUpdate.Update(state, new OperationCompleted(status.Operation, busy, [], OperationCompleted.RefusedRunId)).State;

        Assert.False(next.Operation.IsRunning);
    }

    /// <summary>Publish end to end: key, reducer, ServiceRunner, the publish service, OperationCompleted; the unsigned notice stays.</summary>
    [Fact]
    public async Task Publish_Drive_CallsPublishService_AndKeepsUnsignedNotice()
    {
        var services = new RecordingServices { ReportProgress = true };
        services.Respond = (request, _) => request is PublishRequest
            ? ServiceResult<PublishResult>.Success(RecordingServices.PublishSample,
                new ServiceWarning("signing.unsigned", "Unsigned release: no signing key is configured."))
            : null;
        using var app = await StartAsync(services);

        await PressAsync(app, ConsoleKey.P);
        await PressAsync(app, ConsoleKey.Enter);

        var request = Assert.Single(services.Requests.OfType<PublishRequest>());
        Assert.Equal("1.0.0", request.Version);
        Assert.Equal(TuiScreen.Publish, app.State.CurrentScreen);
        Assert.Equal("Publish completed — UNSIGNED release", app.State.Status?.Text);
        Assert.Equal(StatusType.Warning, app.State.Status?.Type);
        Assert.Contains(app.State.LastOutcome!.Warnings, w => w.Code == "signing.unsigned");
        Assert.Contains(app.State.LastOutcome.Summary, line => line.StartsWith("Published prod/1.0.0", StringComparison.Ordinal));
        Assert.IsType<StatusRequest>(services.Requests[^1]);

        var screen = Render(app.State, width: 160, height: 40);
        Assert.Contains("Unsigned release", screen);
    }

    [Fact]
    public void PublishCompletedStatus_CarriesSigningStatus()
    {
        var unsigned = TuiUpdate.PublishCompletedStatus(RecordingServices.PublishSample);
        Assert.Equal("Publish completed — UNSIGNED release", unsigned.Text);
        Assert.Equal(StatusType.Warning, unsigned.Type);

        var signed = TuiUpdate.PublishCompletedStatus(RecordingServices.PublishSample with { Signed = true, KeyIds = ["k1", "k2"] });
        Assert.Equal("Publish completed — signed by k1, k2", signed.Text);
        Assert.Equal(StatusType.Success, signed.Type);
    }

    /// <summary>The player tools take trusted keys (or the explicit allow-unsigned switch) and pass them to the service.</summary>
    [Fact]
    public async Task PlayerTools_Submit_PassesTrustedKeys()
    {
        var services = new RecordingServices();
        using var app = await StartAsync(services);
        await PressAsync(app, ConsoleKey.P, shift: true);
        Assert.Equal(TuiScreen.PlayerTools, app.State.CurrentScreen);

        await PressAsync(app, ConsoleKey.Enter);
        await PressAsync(app, ConsoleKey.RightArrow); // action: scan -> verify
        await FocusAsync(app, "url");
        await TypeAsync(app, "https://cdn.example/prod/");
        await FocusAsync(app, "install");
        await TypeAsync(app, "C:/Games/UO");
        await FocusAsync(app, "trustedKeys");
        await TypeAsync(app, "a.pub.pem; b.pub.pem");
        await PressAsync(app, ConsoleKey.Enter);

        var request = Assert.Single(services.Requests.OfType<PlayerRequest>());
        Assert.Equal(new[] { "a.pub.pem", "b.pub.pem" }, request.TrustedKeyFiles);
        Assert.False(request.AllowUnsigned);
        Assert.Equal("https://cdn.example/prod/", request.Url);
        Assert.Equal("C:/Games/UO", request.InstallPath);
        Assert.Equal("verify", app.State.LastOutcome?.Operation);

        // Allowing unsigned releases is explicit.
        await PressAsync(app, ConsoleKey.Enter);
        await FocusAsync(app, "allowUnsigned");
        await PressAsync(app, ConsoleKey.Spacebar);
        await PressAsync(app, ConsoleKey.Enter);
        Assert.True(services.Requests.OfType<PlayerRequest>().Last().AllowUnsigned);
    }

    [Fact]
    public async Task CtrlC_DuringOperation_CancelsTheServiceCall()
    {
        var recording = new RecordingServices();
        var release = new BlockingRelease();
        var services = new FakeOwnerServices { Workspace = recording, Release = release, Credentials = recording };
        using var app = await StartAsync(services);

        await PressAsync(app, ConsoleKey.P);
        app.Post(new KeyPressed(Key(ConsoleKey.Enter)));
        app.ProcessPending();
        await release.Started.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.True(app.State.Operation.IsRunning);

        await PressAsync(app, ConsoleKey.C, control: true);

        Assert.True(release.Cancelled);
        Assert.False(app.State.Operation.IsRunning);
        Assert.Equal(ExitCodes.Cancelled, app.State.LastOutcome?.ExitCode);
        Assert.Equal("publish cancelled", app.State.Status?.Text);
        Assert.True(app.State.IsRunning);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MissingCredentials_AskThenRetryPublish_SavingOnlyWhenAgreed(bool save)
    {
        var services = new RecordingServices();
        services.Respond = (request, _) => request is PublishRequest && services.SessionCredentials.Count == 0
            ? ServiceResult<PublishResult>.Fail(ExitCodes.NotConfigured, "credentials.missing", "No S3 credentials.")
            : null;
        using var app = await StartAsync(services);

        await PressAsync(app, ConsoleKey.P);
        await PressAsync(app, ConsoleKey.Enter);
        Assert.Equal(FormKind.Credentials, app.State.Form?.Kind);
        Assert.True(app.State.Form!["save"].On); // [Y/n]

        await TypeAsync(app, "AKID");
        await FocusAsync(app, "secretKey");
        await TypeAsync(app, "s3cret");
        if (!save)
        {
            await FocusAsync(app, "save");
            await PressAsync(app, ConsoleKey.Spacebar);
        }

        Assert.DoesNotContain("s3cret", Render(app.State, width: 160, height: 40));
        await PressAsync(app, ConsoleKey.Enter);

        Assert.Equal(2, services.Requests.OfType<PublishRequest>().Count());
        Assert.Equal("AKID", Assert.Single(services.SessionCredentials).AccessKey);
        Assert.Equal(save ? 1 : 0, services.SavedCredentials.Count);
        Assert.True(app.State.LastOutcome?.Ok);
        Assert.Null(app.State.PendingRetry);
        Assert.Empty(app.State.SavedForms[FormKind.Credentials]["secretKey"].Text);
    }

    [Fact]
    public async Task StrategyChange_OverridesEachSelectedFile_ByAnchoredPath()
    {
        var services = new RecordingServices();
        using var app = await StartAsync(services);
        Assert.Equal("a.bin", app.State.FileList.SelectedFile?.Path);

        await PressAsync(app, ConsoleKey.S);
        Assert.Equal(DialogType.Selection, app.State.Dialog?.Type);
        await PressAsync(app, ConsoleKey.DownArrow);
        await PressAsync(app, ConsoleKey.Enter);

        var request = Assert.Single(services.Requests.OfType<FileStrategyRequest>());
        Assert.Equal(new FileStrategyRequest(WorkspacePath, "/a.bin", Common.Manifest.UpdateStrategy.AlwaysCompressed, "prod", "1.0.0"), request);
        Assert.Equal(TuiOperations.Strategy, app.State.LastOutcome?.Operation);
    }

    [Fact]
    public async Task StorageForm_SubmitsInitRequest_WithStorageSettings()
    {
        var services = new RecordingServices();
        using var app = await StartAsync(services);
        await PressAsync(app, ConsoleKey.D3);
        await PressAsync(app, ConsoleKey.C);

        await TypeAsync(app, "https://s3.example");
        await FocusAsync(app, "bucket");
        await TypeAsync(app, "games");
        await FocusAsync(app, "publicUrl");
        await TypeAsync(app, "https://cdn.example");
        await PressAsync(app, ConsoleKey.Enter);

        var request = Assert.Single(services.Requests.OfType<InitRequest>());
        Assert.Equal(new StorageSettings("https://s3.example", "games", "auto", null, "https://cdn.example"), request.Storage);
        Assert.False(request.Reconfigure);
    }

    [Fact]
    public void VersionsView_ShowsRolledBackStatus()
    {
        var state = Populated();
        var rolledBack = new VersionSummary("prod", "1.0.1", VersionStatus.RolledBack, DateTime.UnixEpoch, DateTime.UnixEpoch, 2, 10, 1, 9);
        state = state with
        {
            CurrentScreen = TuiScreen.Versions,
            Workspace = state.Workspace with { Versions = [rolledBack, .. state.Workspace.Versions] },
        };

        Assert.Contains("RolledBack", Render(state, width: 160));
    }

    [Fact]
    public void UserStrings_AreEscapedAndControlCharactersStripped()
    {
        var state = Populated();
        state = state with
        {
            Workspace = state.Workspace with { ProjectName = "[red]evil[/]\u001b[2J" },
            Status = new StatusMessage { Text = "bad [/] markup\u0007" },
        };

        var output = Render(state, width: 160);

        Assert.Contains("[red]evil[/]", output);
        Assert.DoesNotContain('\u001b', output);
        Assert.DoesNotContain('\u0007', output);
    }

    /// <summary>A publish that runs until its token is cancelled.</summary>
    private sealed class BlockingRelease : IReleaseService
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool Cancelled { get; private set; }

        public async Task<ServiceResult<PublishResult>> PublishAsync(PublishRequest r, IProgress<OwnerEvent>? p, CancellationToken ct)
        {
            Started.SetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, ct);
            }
            catch (OperationCanceledException)
            {
                Cancelled = true;
                throw;
            }

            throw new InvalidOperationException("unreachable");
        }

        public Task<ServiceResult<BuildResult>> BuildAsync(BuildRequest r, IProgress<OwnerEvent>? p, CancellationToken ct) => throw new NotSupportedException();

        public Task<ServiceResult<PromoteResult>> PromoteAsync(PromoteRequest r, CancellationToken ct) => throw new NotSupportedException();

        public Task<ServiceResult<RollbackResult>> RollbackAsync(RollbackRequest r, CancellationToken ct) => throw new NotSupportedException();
    }
}
