using ChunkFerry.CLI.TUI.Core;
using Spectre.Console;
using Spectre.Console.Rendering;

namespace ChunkFerry.CLI.TUI.Panels;

/// <summary>The files of the selected version, with their strategies (an override is marked).</summary>
public static class FileListPanel
{
    private static readonly Style Selected = new(Color.Black, Color.Aqua);

    public static IRenderable Render(TuiState state, bool isActive)
    {
        var list = state.FileList;
        var table = new Table().Border(TableBorder.None).HideHeaders()
            .AddColumn(new TableColumn("").NoWrap())
            .AddColumn(new TableColumn("File"))
            .AddColumn(new TableColumn("Size").RightAligned().NoWrap())
            .AddColumn(new TableColumn("Strategy").NoWrap());

        if (list.FilteredFiles.Count == 0)
        {
            table.AddRow(new Text(""), new Markup(list.Version is null ? "[dim]No version selected[/]" : "[dim]No files[/]"), new Text(""), new Text(""));
        }

        var pathWidth = Math.Max(10, state.Terminal.Width * 2 / 3 - 30);
        var visible = list.FilteredFiles.Skip(list.ScrollOffset).Take(list.VisibleCount).ToList();
        for (var i = 0; i < visible.Count; i++)
        {
            var file = visible[i];
            var isSelected = list.ScrollOffset + i == list.SelectedIndex;
            var marker = list.SelectedPaths.Contains(file.Path) ? "[green]●[/]" : isSelected ? ">" : " ";
            var path = TuiText.Truncate(TuiText.Plain(file.Path), pathWidth);
            if (isSelected && isActive)
            {
                table.AddRow(new Markup(marker), new Text(path, Selected), new Text(TuiText.Size(file.Size), Selected),
                    new Text(file.Strategy + (file.IsOverride ? "*" : ""), Selected));
            }
            else
            {
                table.AddRow(new Markup(marker), new Text(path), new Text(TuiText.Size(file.Size), new Style(Color.Grey)),
                    new Markup(TuiText.Strategy(file.Strategy, file.IsOverride)));
            }
        }

        var title = list.Version is null ? "Files"
            : $"Files of {TuiText.Safe(list.Channel)}/{TuiText.Safe(list.Version)} ({list.FilteredFiles.Count}" +
              (string.IsNullOrEmpty(list.Filter) ? ")" : $"/{list.AllFiles.Count}) [dim]filter: {TuiText.Safe(list.Filter)}[/]");

        return new Panel(table)
        {
            Header = new PanelHeader($" {title} "),
            Border = isActive ? BoxBorder.Double : BoxBorder.Rounded,
            BorderStyle = isActive ? new Style(Color.Aqua) : Style.Plain,
            Padding = new Padding(1, 0),
            Expand = true,
        };
    }
}
