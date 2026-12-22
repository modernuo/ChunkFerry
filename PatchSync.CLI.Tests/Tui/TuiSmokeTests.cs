using PatchSync.CLI.Services;
using PatchSync.CLI.TUI.Core;
using static PatchSync.CLI.Tests.Tui.TuiTestKit;

namespace PatchSync.CLI.Tests.Tui;

/// <summary>Rendering gets a smoke test only (P7 global constraint): every screen renders in every kind of state.</summary>
public sealed class TuiSmokeTests
{
    public static TheoryData<TuiScreen, string> Cases()
    {
        var data = new TheoryData<TuiScreen, string>();
        foreach (var screen in Enum.GetValues<TuiScreen>())
        {
            foreach (var kind in new[] { "empty", "populated", "error" }) data.Add(screen, kind);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void EachScreen_RendersWithoutThrowing_On80x24TestConsole(TuiScreen screen, string kind)
    {
        var state = kind switch
        {
            "empty" => TuiState.Initial(WorkspacePath, "test store"),
            "populated" => Populated(),
            _ => ErrorState(),
        };

        var output = Render(state with { CurrentScreen = screen });

        Assert.False(string.IsNullOrWhiteSpace(output));
    }

    [Fact]
    public void ConfirmDialog_RendersEachDetailLine()
    {
        var state = Populated() with
        {
            Dialog = new DialogState
            {
                Title = "Clean up versions", Message = "Delete these local version folders?", Type = DialogType.Confirm,
                Details = ["prod: Would delete 2 local version(s)", "  0.9.0   superseded", "  0.9.1   superseded"],
            },
        };

        var output = Render(state);

        Assert.Contains("0.9.0", output);
        Assert.Contains("0.9.1", output);
    }

    /// <summary>A failed operation with its outcome, a running one's progress, and an open form over it.</summary>
    private static TuiState ErrorState()
    {
        var state = Populated();
        var failed = ServiceResult<object>.Fail(ExitCodes.NotConfigured, "credentials.missing", "No S3 credentials.", "set PATCHSYNC_S3_*");
        state = state with
        {
            Operation = new OperationState { Command = new PublishCommand(new PublishRequest(WorkspacePath, "prod", "1.0.0", PublishTarget.ChannelProfile)) },
        };
        state = TuiUpdate.Update(state, new OperationCompleted(TuiOperations.Publish, failed, ["line one", "line two"])).State;
        return state with
        {
            Operation = new OperationState
            {
                Command = new BuildCommand(new BuildRequest(WorkspacePath, null, "1.0.1", "prod")),
                StartedAt = DateTime.UtcNow,
                Progress = new OwnerProgress("build", "chunking", 3, 10, "Data/map0.mul"),
                Notices = [new OwnerNotice("build", "unsigned", Warning: true)],
            },
        };
    }
}
