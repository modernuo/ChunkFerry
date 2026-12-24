using ChunkFerry.CLI.TUI.Core;
using Spectre.Console;
using Spectre.Console.Rendering;

namespace ChunkFerry.CLI.TUI.Panels;

/// <summary>The built versions of the selected channel, newest first, with their status (Live, Staged, RolledBack, ...).</summary>
public static class VersionsPanel
{
    private static readonly Style Selected = new(Color.Black, Color.Aqua);

    public static IRenderable Render(TuiState state, bool isActive)
    {
        var ws = state.Workspace;
        var versions = ws.ChannelVersions;
        var table = new Table().Border(TableBorder.None)
            .AddColumn(new TableColumn("Version").NoWrap())
            .AddColumn(new TableColumn("Status").NoWrap())
            .AddColumn(new TableColumn("Built").NoWrap())
            .AddColumn(new TableColumn("Published").NoWrap())
            .AddColumn(new TableColumn("Files").RightAligned());

        if (versions.Count == 0) table.AddRow(new Markup("[dim]No versions[/]"), new Text(""), new Text(""), new Text(""), new Text(""));
        for (var i = 0; i < versions.Count; i++)
        {
            var v = versions[i];
            var highlighted = i == ws.VersionIndex && isActive;
            var marker = v.Version == ws.CurrentVersion ? "> " : "  ";
            table.AddRow(
                highlighted ? new Text(marker + TuiText.Plain(v.Version), Selected) : new Text(marker + TuiText.Plain(v.Version)),
                new Markup(TuiText.Status(v.Status)),
                new Text($"{v.BuiltAt:yyyy-MM-dd HH:mm}"),
                new Text(v.PublishedAt is { } p ? $"{p:yyyy-MM-dd HH:mm}" : "-"),
                new Text($"{v.FileCount:N0}"));
        }

        return new Panel(table)
        {
            Header = new PanelHeader($" Versions ({TuiText.Safe(ws.CurrentChannel)}) "),
            Border = isActive ? BoxBorder.Double : BoxBorder.Rounded,
            BorderStyle = isActive ? new Style(Color.Aqua) : Style.Plain,
            Padding = new Padding(1, 0),
            Expand = true,
        };
    }
}
