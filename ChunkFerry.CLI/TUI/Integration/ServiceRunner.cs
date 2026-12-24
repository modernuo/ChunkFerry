using ChunkFerry.CLI.Services;
using ChunkFerry.CLI.TUI.Core;

namespace ChunkFerry.CLI.TUI.Integration;

/// <summary>
/// Runs one service call at a time off the render loop and turns it into TUI messages: <see cref="OperationStarted"/>,
/// <see cref="OperationProgress"/> for each event the service reports, then exactly one <see cref="OperationCompleted"/>.
/// It is the only place in the TUI that awaits a service. <see cref="Cancel"/> (Ctrl+C) cancels the call's token; a
/// cancelled call completes with exit 130, an unexpected exception with a failed result, so the TUI never dies with
/// the operation.
/// </summary>
public sealed class ServiceRunner(Action<ITuiMessage> post, CancellationToken appToken) : IDisposable
{
    private readonly Lock _gate = new();
    private CancellationTokenSource? _cts;
    private Task _current = Task.CompletedTask;
    private bool _busy;
    private long _lastRunId;

    /// <summary>The running call (completed when idle); tests and shutdown await it.</summary>
    public Task Current
    {
        get { lock (_gate) return _current; }
    }

    /// <summary>A call is running (cleared just before its <see cref="OperationCompleted"/> is posted).</summary>
    public bool IsBusy
    {
        get { lock (_gate) return _busy; }
    }

    /// <summary>
    /// Starts <paramref name="call"/>; returns at once. <paramref name="describe"/> renders the result data as the CLI's
    /// human output does, for <see cref="OperationCompleted.Summary"/>. While another call runs, this one completes at once
    /// as failed (<c>tui.busy</c>).
    /// </summary>
    public Task Run<T>(string operation, Func<IProgress<OwnerEvent>, CancellationToken, Task<ServiceResult<T>>> call,
        Action<TextWriter, T>? describe = null)
    {
        ArgumentNullException.ThrowIfNull(call);
        lock (_gate)
        {
            if (_busy)
            {
                post(new OperationCompleted(operation,
                    Fail(ExitCodes.Failure, "tui.busy", "Another operation is still running."), [], OperationCompleted.RefusedRunId));
                return Task.CompletedTask;
            }

            _cts?.Dispose();
            _cts = CancellationTokenSource.CreateLinkedTokenSource(appToken);
            var token = _cts.Token;
            _busy = true;
            var runId = ++_lastRunId;
            _current = Task.Run(() => RunCoreAsync(operation, runId, call, describe, token), CancellationToken.None);
            return _current;
        }
    }

    /// <summary>Cancels the running call, if any.</summary>
    public void Cancel()
    {
        lock (_gate)
        {
            if (_busy) _cts?.Cancel();
        }
    }

    /// <summary>
    /// Runs <paramref name="calls"/> one after another (one per selected file); stops at the first failure, which is the
    /// result. Warnings of every call are kept.
    /// </summary>
    public static async Task<ServiceResult<IReadOnlyList<T>>> Sequence<T>(
        IReadOnlyList<Func<CancellationToken, Task<ServiceResult<T>>>> calls, CancellationToken ct)
    {
        var data = new List<T>();
        var warnings = new List<ServiceWarning>();
        foreach (var call in calls)
        {
            ct.ThrowIfCancellationRequested();
            var result = await call(ct).ConfigureAwait(false);
            warnings.AddRange(result.Warnings);
            if (!result.Ok)
            {
                return new ServiceResult<IReadOnlyList<T>>(false, result.ExitCode, null, result.Error, warnings);
            }

            data.Add(result.Data!);
        }

        return new ServiceResult<IReadOnlyList<T>>(true, ExitCodes.Success, data, null, warnings);
    }

    private async Task RunCoreAsync<T>(string operation, long runId,
        Func<IProgress<OwnerEvent>, CancellationToken, Task<ServiceResult<T>>> call, Action<TextWriter, T>? describe, CancellationToken token)
    {
        post(new OperationStarted(operation, DateTime.UtcNow, runId));
        ServiceResult<object> result;
        IReadOnlyList<string> summary = [];
        try
        {
            var typed = await call(new PostingProgress(post), token).ConfigureAwait(false);
            result = new ServiceResult<object>(typed.Ok, typed.ExitCode, typed.Data, typed.Error, typed.Warnings);
            if (typed.Data is { } data && describe is not null) summary = Describe(describe, data);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            result = Fail(ExitCodes.Cancelled, "cancelled", $"{operation} was cancelled.");
        }
        catch (Exception ex)
        {
            result = Fail(ExitCodes.Failure, "tui.unexpected", ex.Message);
        }

        // A service that observed the token and returned normally still counts as cancelled.
        if (token.IsCancellationRequested && result.ExitCode != ExitCodes.Cancelled && !result.Ok)
        {
            result = result with { ExitCode = ExitCodes.Cancelled };
        }

        // Idle before Completed is posted: the reducer may answer it with the next command (a refresh).
        lock (_gate) _busy = false;
        post(new OperationCompleted(operation, result, summary, runId));
    }

    /// <summary>The human rendering, one entry per line; a rendering bug never turns a finished operation into a failure.</summary>
    private static IReadOnlyList<string> Describe<T>(Action<TextWriter, T> describe, T data)
    {
        using var writer = new StringWriter();
        try
        {
            describe(writer, data);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return [];
        }

        var lines = writer.ToString().Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n').ToList();
        while (lines.Count > 0 && lines[^1].Length == 0) lines.RemoveAt(lines.Count - 1);
        return lines;
    }

    private static ServiceResult<object> Fail(int exitCode, string code, string message) =>
        new(false, exitCode, null, new ServiceError(code, message), []);

    public void Dispose()
    {
        lock (_gate)
        {
            _cts?.Dispose();
            _cts = null;
        }
    }

    /// <summary>Posts each event as it happens (no synchronization context: the render loop drains the queue).</summary>
    private sealed class PostingProgress(Action<ITuiMessage> post) : IProgress<OwnerEvent>
    {
        public void Report(OwnerEvent value) => post(new OperationProgress(value));
    }
}
