using ChunkFerry.CLI.TUI.Core;
using Spectre.Console;
using Spectre.Console.Rendering;

namespace ChunkFerry.CLI.TUI.Panels;

/// <summary>The workspace's channels and the version each one serves.</summary>
public static class ChannelsPanel
{
    private static readonly Style Selected = new(Color.Black, Color.Aqua);

    public static IRenderable Render(TuiState state, bool isActive)
    {
        var table = new Table().Border(TableBorder.None).HideHeaders()
            .AddColumn(new TableColumn("Channel").NoWrap())
            .AddColumn(new TableColumn("Live"));

        if (state.Workspace.Channels.Count == 0) table.AddRow(new Markup("[dim]No channels[/]"), new Text(""));
        foreach (var channel in state.Workspace.Channels)
        {
            var current = channel.Id == state.Workspace.CurrentChannel;
            var name = TuiText.Plain(channel.Id) + (channel.IsDefault ? " *" : "");
            var live = channel.CurrentVersion is null ? "[dim]not published[/]" : $"[green]{TuiText.Safe(channel.CurrentVersion)}[/]";
            if (channel.Pending.Count > 0) live += $" [yellow]({channel.Pending.Count} pending)[/]";
            table.AddRow(current && isActive ? new Text($"> {name}", Selected)
                : current ? new Markup($"[aqua]> {Markup.Escape(name)}[/]")
                : new Text($"  {name}"), new Markup(live));
        }

        return new Panel(table)
        {
            Header = new PanelHeader(" Channels "),
            Border = isActive ? BoxBorder.Double : BoxBorder.Rounded,
            BorderStyle = isActive ? new Style(Color.Aqua) : Style.Plain,
            Padding = new Padding(1, 0),
            Expand = true,
        };
    }
}
