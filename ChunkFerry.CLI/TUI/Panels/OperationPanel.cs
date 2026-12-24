using ChunkFerry.CLI.TUI.Core;
using Spectre.Console;
using Spectre.Console.Rendering;

namespace ChunkFerry.CLI.TUI.Panels;

/// <summary>
/// The running operation's progress, or the last outcome of one of <c>operations</c>: its result (the CLI's human
/// output), warnings (for example <c>signing.unsigned</c>) and error. Publish progress is per uploaded object.
/// </summary>
public static class OperationPanel
{
    public static IRenderable Render(TuiState state, IReadOnlyCollection<string> operations, string title, string idleText)
    {
        var rows = new List<IRenderable>();
        var op = state.Operation;
        if (op.IsRunning && operations.Contains(op.Name!))
        {
            rows.Add(new Markup($"[yellow]{TuiText.Safe(op.Name)}[/] running{(op.CancelRequested ? " [yellow](cancelling)[/]" : "")} [dim]- Ctrl+C cancels[/]"));
            if (op.Progress is { } p)
            {
                var percent = p.Total > 0 ? Math.Clamp(100.0 * p.Done / p.Total, 0, 100) : 0;
                var width = Math.Max(10, state.Terminal.Width - 30);
                var filled = (int)(width * percent / 100);
                rows.Add(new Markup($"[dim]{TuiText.Safe(p.Phase)}:[/] {p.Done:N0} / {p.Total:N0} ({percent:F0}%)"));
                rows.Add(new Markup($"[aqua]{new string('█', filled)}{new string('░', width - filled)}[/]"));
                if (p.Item is not null) rows.Add(new Markup($"[dim]{TuiText.Safe(p.Item)}[/]"));
            }

            if (op.StartedAt is { } started) rows.Add(new Markup($"[dim]Elapsed:[/] {DateTime.UtcNow - started:mm\\:ss}"));
            foreach (var notice in op.Notices)
                rows.Add(new Markup(notice.Warning ? $"[yellow]warning:[/] {TuiText.Safe(notice.Message)}" : $"[dim]{TuiText.Safe(notice.Message)}[/]"));
        }
        else if (state.LastOutcome is { } outcome && operations.Contains(outcome.Operation))
        {
            rows.Add(outcome.Ok
                ? new Markup($"[green]✓ {TuiText.Safe(outcome.Operation)} succeeded[/]")
                : new Markup($"[red]✗ {TuiText.Safe(outcome.Operation)} failed[/] [dim](exit {outcome.ExitCode}: {TuiText.ExitCodeName(outcome.ExitCode)})[/]"));
            foreach (var line in outcome.Summary) rows.Add(new Text(TuiText.Plain(line)));
            foreach (var warning in outcome.Warnings)
            {
                var path = warning.Path is null ? "" : $"{TuiText.Safe(warning.Path)}: ";
                rows.Add(new Markup($"[yellow]warning:[/] {path}{TuiText.Safe(warning.Message)}"));
            }

            if (outcome.Error is { } error)
            {
                rows.Add(new Markup($"[red]error:[/] {TuiText.Safe(error.Message)}"));
                if (error.Inner is not null) rows.Add(new Markup($"[dim]cause:[/] {TuiText.Safe(error.Inner)}"));
                if (error.Hint is not null) rows.Add(new Markup($"[dim]hint:[/] {TuiText.Safe(error.Hint)}"));
            }
        }
        else
        {
            rows.Add(new Markup($"[dim]{TuiText.Safe(idleText)}[/]"));
        }

        return new Panel(new Rows(rows))
        {
            Header = new PanelHeader($" {Markup.Escape(title)} "),
            Border = BoxBorder.Rounded,
            Padding = new Padding(2, 1),
            Expand = true,
        };
    }
}
