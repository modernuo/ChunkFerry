using ChunkFerry.CLI.Services;
using ChunkFerry.CLI.TUI.Core;
using Spectre.Console;

namespace ChunkFerry.CLI.Commands;

/// <summary>Launches the terminal user interface over the same <see cref="IOwnerServices"/> the commands use.</summary>
public static class TuiCommand
{
    /// <summary>
    /// Runs the TUI on <paramref name="workspacePath"/> (null: the current folder); the TUI finds the workspace there or in
    /// a parent folder, and offers the quickstart when there is none. Ctrl+C inside the TUI cancels the running operation;
    /// q quits.
    /// </summary>
    public static async Task<int> RunAsync(IOwnerServices services, string? workspacePath, CancellationToken cancellationToken)
    {
        var start = Path.GetFullPath(string.IsNullOrEmpty(workspacePath) ? Directory.GetCurrentDirectory() : workspacePath);

        if (Console.WindowWidth < 60 || Console.WindowHeight < 15)
        {
            AnsiConsole.MarkupLine("[yellow]Warning:[/] Terminal size is small. Recommended: 80x24 or larger.");
            AnsiConsole.MarkupLine($"[dim]Current size:[/] {Console.WindowWidth}x{Console.WindowHeight}");
        }

        try
        {
            using var app = new TuiApplication(services, start);
            await app.RunAsync(cancellationToken);
            return ExitCodes.Success;
        }
        catch (OperationCanceledException)
        {
            return ExitCodes.Success;
        }
        catch (Exception ex)
        {
            AnsiConsole.Clear();
            AnsiConsole.MarkupLine($"[red]TUI error:[/] {Markup.Escape(ex.GetType().Name)}: {TuiText.Safe(ex.Message)}");
            return ExitCodes.Failure;
        }
    }
}
