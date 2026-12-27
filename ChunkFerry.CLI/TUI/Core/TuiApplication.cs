using System.Threading.Channels;
using ChunkFerry.CLI.Commands;
using ChunkFerry.CLI.Services;
using ChunkFerry.CLI.Services.Credentials;
using ChunkFerry.CLI.TUI.Integration;
using Spectre.Console;

namespace ChunkFerry.CLI.TUI.Core;

/// <summary>
/// The TUI host: a message loop over <see cref="TuiUpdate"/> (the pure reducer) and <see cref="TuiRenderer"/>. Every
/// action is a call on <see cref="IOwnerServices"/>, the same one the matching CLI command makes, run through
/// <see cref="ServiceRunner"/>; the TUI itself holds no business logic.
/// </summary>
public sealed class TuiApplication : IDisposable
{
    private readonly IOwnerServices _services;
    private readonly Channel<ITuiMessage> _messages;
    private readonly CancellationTokenSource _cts = new();
    private readonly ServiceRunner _runner;
    private readonly TuiRenderer _renderer = new();
    private TuiState _state;
    private bool _disposed;

    /// <param name="workspacePath">The folder to open: its workspace, or the nearest parent's; none offers quickstart.</param>
    public TuiApplication(IOwnerServices services, string workspacePath)
    {
        ArgumentNullException.ThrowIfNull(services);
        _services = services;
        _messages = Channel.CreateUnbounded<ITuiMessage>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
        _runner = new ServiceRunner(Post, _cts.Token);
        _state = TuiState.Initial(workspacePath, services.Credentials.Description);
        Post(new RefreshWorkspace());
    }

    public TuiState State => _state;

    /// <summary>The operation runner (tests await <see cref="ServiceRunner.Current"/>).</summary>
    public ServiceRunner Runner => _runner;

    /// <summary>Queues <paramref name="message"/> for the loop (thread-safe).</summary>
    public void Post(ITuiMessage message) => _messages.Writer.TryWrite(message);

    /// <summary>Applies every queued message in order, running the commands they produce; returns how many were applied.</summary>
    public int ProcessPending()
    {
        var count = 0;
        while (_messages.Reader.TryRead(out var message))
        {
            Apply(message);
            count++;
        }

        return count;
    }

    /// <summary>Processes messages until no operation runs and nothing is queued (tests).</summary>
    public async Task RunUntilIdleAsync(CancellationToken ct = default)
    {
        do
        {
            ProcessPending();
            await _runner.Current.WaitAsync(ct).ConfigureAwait(false);
        }
        while (ProcessPending() > 0 || _runner.IsBusy);
    }

    /// <summary>Runs the TUI on the console until the owner quits or <paramref name="cancellationToken"/> is cancelled.</summary>
    public async Task RunAsync(CancellationToken cancellationToken = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _cts.Token);
        var token = linked.Token;
        using var registration = cancellationToken.Register(_runner.Cancel);

        // Ctrl+C arrives as a key: it cancels the running operation instead of killing the process mid-publish.
        var restoreCtrlC = !Console.IsInputRedirected && !Console.TreatControlCAsInput;
        if (restoreCtrlC) Console.TreatControlCAsInput = true;
        try
        {
            _ = Task.Run(() => ReadKeysAsync(token), CancellationToken.None);
            await AnsiConsole.Live(_renderer.Render(_state))
                .AutoClear(false)
                .Overflow(VerticalOverflow.Ellipsis)
                .Cropping(VerticalOverflowCropping.Top)
                .StartAsync(async ctx =>
                {
                    while (_state.IsRunning && !token.IsCancellationRequested)
                    {
                        var size = new TerminalSize(Console.WindowWidth, Console.WindowHeight);
                        if (size != _state.Terminal) Post(new TerminalResized(size.Width, size.Height));

                        ProcessPending();
                        if (_state.Status?.IsExpired == true) Apply(new ClearStatus());

                        ctx.UpdateTarget(_renderer.Render(_state));
                        await Task.Delay(33, token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                    }
                }).ConfigureAwait(false);
        }
        finally
        {
            // Quitting cancels a running operation and waits (bounded) for it to stop cleanly.
            _runner.Cancel();
            await _runner.Current.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None)
                .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (restoreCtrlC) Console.TreatControlCAsInput = false;
        }
    }

    private async Task ReadKeysAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            if (!Console.KeyAvailable)
            {
                await Task.Delay(10, token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                continue;
            }

            Post(new KeyPressed(Console.ReadKey(intercept: true)));
        }
    }

    private void Apply(ITuiMessage message)
    {
        if (message is KeyPressed key)
        {
            if (KeyDispatcher.Dispatch(key.Key, _state) is not { } mapped) return;
            message = mapped;
        }

        var (state, command) = TuiUpdate.Update(_state, message);
        _state = state;
        if (command is not null) Execute(command);
    }

    /// <summary>Starts the service call <paramref name="command"/> describes: the same call the CLI command makes.</summary>
    private void Execute(ServiceCommand command)
    {
        var s = _services;
        switch (command)
        {
            case CancelRunningCommand:
                _runner.Cancel();
                break;
            case LoadStatusCommand c:
                _runner.Run(c.Operation, (_, ct) => s.Workspace.StatusAsync(c.Request, ct));
                break;
            case LoadFilesCommand c:
                _runner.Run(c.Operation, (_, ct) => s.Workspace.StatusAsync(c.Request, ct));
                break;
            case InitCommand c:
                _runner.Run(c.Operation, (p, ct) => s.Workspace.InitAsync(c.Request, p, ct), HumanOutput.Init);
                break;
            case BuildCommand c:
                _runner.Run(c.Operation, (p, ct) => s.Release.BuildAsync(c.Request, p, ct), HumanOutput.Build);
                break;
            case PublishCommand c:
                _runner.Run(c.Operation, (p, ct) => s.Release.PublishAsync(c.Request, p, ct), HumanOutput.Publish);
                break;
            case PromoteCommand c:
                _runner.Run(c.Operation, (_, ct) => s.Release.PromoteAsync(c.Request, ct), HumanOutput.Promote);
                break;
            case RepublishCommand c:
                _runner.Run(c.Operation, (p, ct) => s.Release.RepublishAsync(c.Request, p, ct), c.Request.DryRun ? null : HumanOutput.Republish);
                break;
            case QuickstartCommand c:
                _runner.Run(c.Operation, (p, ct) => s.Quickstart.RunAsync(c.Request, p, ct), HumanOutput.Quickstart);
                break;
            case KeygenCommand c:
                _runner.Run(c.Operation, (_, _) => Task.FromResult(s.Keys.Keygen(c.Request)), HumanOutput.Keygen);
                break;
            case SignCommand c:
                _runner.Run(c.Operation, (_, ct) => s.Keys.SignAsync(c.Request, ct), HumanOutput.Sign);
                break;
            case PlayerCommand { Action: PlayerAction.Scan } c:
                _runner.Run(c.Operation, (_, ct) => s.Player.ScanAsync(c.Request, failIfOutdated: false, ct),
                    static (w, o) => HumanOutput.Scan(w, o, showDetails: true));
                break;
            case PlayerCommand { Action: PlayerAction.Verify } c:
                _runner.Run(c.Operation, (_, ct) => s.Player.VerifyAsync(c.Request, ct), HumanOutput.Verify);
                break;
            case PlayerCommand { Action: PlayerAction.Repair } c:
                _runner.Run(c.Operation, (p, ct) => s.Player.RepairAsync(c.Request, p, ct), HumanOutput.Repair);
                break;
            case PlayerCommand c:
                _runner.Run(c.Operation, (p, ct) => s.Player.PatchAsync(c.Request, p, ct), HumanOutput.Patch);
                break;
            case SetStrategyCommand c:
                _runner.Run(c.Operation,
                    (_, ct) => ServiceRunner.Sequence(c.Requests.Select(r =>
                        (Func<CancellationToken, Task<ServiceResult<FileStrategyResult>>>)(t => s.Workspace.SetFileStrategyAsync(r, t))).ToList(), ct),
                    static (w, results) => { foreach (var r in results) HumanOutput.FileStrategy(w, r); });
                break;
            case ExcludeFilesCommand c:
                _runner.Run(c.Operation,
                    (_, ct) => ServiceRunner.Sequence(c.Requests.Select(r =>
                        (Func<CancellationToken, Task<ServiceResult<ManagedRulesResult>>>)(t => s.Workspace.EditManagedRulesAsync(r, t))).ToList(), ct),
                    static (w, results) => { foreach (var r in results) HumanOutput.ManagedRules(w, r); });
                break;
            case CleanupCommand c:
                _runner.Run(c.Operation, (_, ct) => s.Workspace.CleanupVersionsAsync(c.Request, ct), HumanOutput.VersionsCleanup);
                break;
            case CredentialsCommand c:
                _runner.Run(c.Operation, (_, _) => Task.FromResult(CredentialEntry.Apply(s, c.Credentials, c.Save)));
                break;
            default:
                throw new InvalidOperationException($"No service call for {command.GetType().Name}.");
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _cts.Cancel();
        _runner.Dispose();
        _cts.Dispose();
        _messages.Writer.TryComplete();
    }
}
