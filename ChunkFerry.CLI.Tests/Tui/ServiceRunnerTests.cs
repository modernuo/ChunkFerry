using ChunkFerry.CLI.Services;
using ChunkFerry.CLI.TUI.Core;
using ChunkFerry.CLI.TUI.Integration;

namespace ChunkFerry.CLI.Tests.Tui;

public sealed class ServiceRunnerTests
{
    [Fact]
    public async Task Run_PostsStartedProgressAndOneCompleted_WithTheHumanSummary()
    {
        var messages = new List<ITuiMessage>();
        using var runner = new ServiceRunner(m => { lock (messages) messages.Add(m); }, CancellationToken.None);

        await runner.Run("op", (p, _) =>
        {
            p.Report(new OwnerProgress("op", "phase", 1, 2, null));
            return Task.FromResult(ServiceResult<string>.Success("data", new ServiceWarning("w.code", "careful")));
        }, (w, d) => { w.WriteLine($"got {d}"); w.WriteLine("second"); });

        Assert.IsType<OperationStarted>(messages[0]);
        Assert.IsType<OperationProgress>(messages[1]);
        var completed = Assert.IsType<OperationCompleted>(messages[^1]);
        Assert.Single(messages.OfType<OperationCompleted>());
        Assert.True(completed.Result.Ok);
        Assert.Equal("data", completed.Result.Data);
        Assert.Equal(["got data", "second"], completed.Summary);
        Assert.Equal("w.code", Assert.Single(completed.Result.Warnings).Code);
        Assert.False(runner.IsBusy);
    }

    [Fact]
    public async Task Run_ThrowingService_CompletesAsFailed_InsteadOfEndingTheTui()
    {
        OperationCompleted? completed = null;
        using var runner = new ServiceRunner(m => completed = m as OperationCompleted ?? completed, CancellationToken.None);

        await runner.Run<string>("op", (_, _) => throw new InvalidOperationException("boom"));

        Assert.False(completed!.Result.Ok);
        Assert.Equal(ExitCodes.Failure, completed.Result.ExitCode);
        Assert.Equal("boom", completed.Result.Error?.Message);
    }

    [Fact]
    public async Task Run_WhileBusy_RefusesWithTheRefusedRunId_AndTheRunningCallKeepsItsId()
    {
        var messages = new List<ITuiMessage>();
        var release = new TaskCompletionSource();
        var started = new TaskCompletionSource();
        using var runner = new ServiceRunner(m => { lock (messages) messages.Add(m); }, CancellationToken.None);

        var running = runner.Run("first", async (_, _) =>
        {
            started.SetResult();
            await release.Task;
            return ServiceResult<string>.Success("done");
        });
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        await runner.Run("second", (_, _) => Task.FromResult(ServiceResult<string>.Success("never")));
        release.SetResult();
        await running.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        List<ITuiMessage> all;
        lock (messages) all = [.. messages];
        var refused = Assert.Single(all.OfType<OperationCompleted>(), c => c.Operation == "second");
        Assert.Equal(OperationCompleted.RefusedRunId, refused.RunId);
        Assert.Equal("tui.busy", refused.Result.Error?.Code);
        var firstStarted = Assert.Single(all.OfType<OperationStarted>());
        Assert.True(firstStarted.RunId > 0);
        Assert.Equal(firstStarted.RunId, Assert.Single(all.OfType<OperationCompleted>(), c => c.Operation == "first").RunId);
    }

    [Fact]
    public async Task Cancel_CancelsTheCallsToken_AndCompletesWithExit130()
    {
        OperationCompleted? completed = null;
        var started = new TaskCompletionSource();
        using var runner = new ServiceRunner(m => completed = m as OperationCompleted ?? completed, CancellationToken.None);

        var running = runner.Run<string>("op", async (_, ct) =>
        {
            started.SetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return ServiceResult<string>.Success("never");
        });
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.True(runner.IsBusy);

        runner.Cancel();
        await running.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        Assert.Equal(ExitCodes.Cancelled, completed!.Result.ExitCode);
        Assert.Equal("cancelled", completed.Result.Error?.Code);
    }
}
