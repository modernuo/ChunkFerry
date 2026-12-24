using ChunkFerry.CLI.TUI.Core;
using Spectre.Console;
using Spectre.Console.Rendering;

namespace ChunkFerry.CLI.TUI.Panels;

/// <summary>The highlighted file and the selected version.</summary>
public static class DetailsPanel
{
    public static IRenderable Render(TuiState state, bool isActive)
    {
        var table = new Table().Border(TableBorder.None).HideHeaders()
            .AddColumn(new TableColumn("Label").NoWrap())
            .AddColumn(new TableColumn("Value"));

        if (state.FileList.SelectedFile is { } file)
        {
            table.AddRow("[dim]Path[/]", TuiText.Safe(file.Path));
            table.AddRow("[dim]Size[/]", $"{file.Size:N0} bytes");
            table.AddRow("[dim]Strategy[/]", TuiText.Strategy(file.Strategy, file.IsOverride) + (file.IsOverride ? " [dim](override)[/]" : ""));
        }
        else
        {
            table.AddRow("[dim]File[/]", "[dim]none selected[/]");
        }

        if (state.FileList.SelectedPaths.Count > 0)
            table.AddRow("[dim]Selected[/]", $"{state.FileList.SelectedPaths.Count} file(s)");

        if (state.Workspace.CurrentVersionSummary is { } version)
        {
            table.AddRow("", "");
            table.AddRow("[dim]Version[/]", TuiText.Safe(version.Version));
            table.AddRow("[dim]Status[/]", TuiText.Status(version.Status));
            table.AddRow("[dim]Built[/]", $"{version.BuiltAt:yyyy-MM-dd HH:mm} UTC");
            if (version.PublishedAt is { } published) table.AddRow("[dim]Published[/]", $"{published:yyyy-MM-dd HH:mm} UTC");
            table.AddRow("[dim]Files[/]", $"{version.FileCount:N0} ({TuiText.Size(version.TotalSize)})");
            if (version.StoredBytes is { } stored) table.AddRow("[dim]Stored[/]", TuiText.Size(stored));
        }

        return new Panel(table)
        {
            Header = new PanelHeader(" Details "),
            Border = isActive ? BoxBorder.Double : BoxBorder.Rounded,
            BorderStyle = isActive ? new Style(Color.Aqua) : Style.Plain,
            Padding = new Padding(1, 0),
            Expand = true,
        };
    }
}
