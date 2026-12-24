using ChunkFerry.CLI.TUI.Core;
using Spectre.Console;
using Spectre.Console.Rendering;

namespace ChunkFerry.CLI.TUI.Integration;

/// <summary>Draws the open form, dialog or filter line below the screen content.</summary>
public static class DialogOverlay
{
    public static IRenderable Apply(IRenderable content, TuiState state)
    {
        if (state.Form is { } form) return Overlay(content, RenderForm(form), form.Fields.Count + 5);
        if (state.Dialog is { } dialog) return Overlay(content, RenderDialog(dialog), Math.Min(16, 7 + (dialog.Choices?.Count ?? 0)));
        if (state.Input is { } input)
        {
            var panel = new Panel(new Markup($"{TuiText.Safe(input.Text)}[blink]_[/]"))
            {
                Header = new PanelHeader($" {TuiText.Safe(input.Prompt)} "), Border = BoxBorder.Double,
                BorderStyle = new Style(Color.Aqua), Padding = new Padding(1, 0), Expand = true,
            };
            return Overlay(content, panel, 3);
        }

        return content;
    }

    private static Layout Overlay(IRenderable background, IRenderable overlay, int height) =>
        new Layout("Overlay").SplitRows(
            new Layout("Background").Update(background),
            new Layout("Front").Size(height).Update(overlay));

    private static Panel RenderForm(FormState form)
    {
        var table = new Table().Border(TableBorder.None).HideHeaders()
            .AddColumn(new TableColumn("").NoWrap())
            .AddColumn(new TableColumn("Field").NoWrap())
            .AddColumn(new TableColumn("Value"));

        for (var i = 0; i < form.Fields.Count; i++)
        {
            var field = form.Fields[i];
            var focused = i == form.Focus;
            var value = field.Kind switch
            {
                FieldKind.Toggle => field.On ? "[green][[x]] yes[/]" : "[dim][[ ]] no[/]",
                FieldKind.Choice => $"< [aqua]{TuiText.Safe(field.Value)}[/] >",
                FieldKind.Secret => new string('*', Math.Min(field.Text.Length, 32)),
                _ => TuiText.Safe(field.Text),
            };
            if (focused && field.Kind is FieldKind.Text or FieldKind.Secret) value += "[blink]_[/]";
            if (focused && field.Hint is not null) value += $"  [dim]{TuiText.Safe(field.Hint)}[/]";
            table.AddRow(new Markup(focused ? "[aqua]>[/]" : " "), new Markup(focused ? $"[aqua]{TuiText.Safe(field.Label)}[/]" : TuiText.Safe(field.Label)),
                new Markup(value));
        }

        return new Panel(table)
        {
            Header = new PanelHeader($" {TuiText.Safe(form.Title)} "),
            Border = BoxBorder.Double,
            BorderStyle = new Style(Color.Aqua),
            Padding = new Padding(1, 0),
            Expand = true,
        };
    }

    private static Panel RenderDialog(DialogState dialog)
    {
        var rows = new List<IRenderable> { new Markup(TuiText.Safe(dialog.Message)) };
        foreach (var line in dialog.Details ?? []) rows.Add(new Markup(TuiText.Safe(line)));
        if (dialog.Choices is { Count: > 0 } choices)
        {
            for (var i = 0; i < choices.Count; i++)
                rows.Add(new Markup(i == dialog.SelectedChoice ? $"[aqua]> {TuiText.Safe(choices[i])}[/]" : $"  {TuiText.Safe(choices[i])}"));
        }
        else if (dialog.Type == DialogType.Confirm)
        {
            rows.Add(new Markup("[dim]Press [/][yellow]y[/][dim] to confirm; [/][yellow]n[/][dim], [/][yellow]Esc[/][dim] or [/][yellow]Enter[/][dim] cancels[/]"));
        }

        return new Panel(new Rows(rows))
        {
            Header = new PanelHeader($" {TuiText.Safe(dialog.Title)} "),
            Border = BoxBorder.Double,
            BorderStyle = dialog.Type switch
            {
                DialogType.Error => new Style(Color.Red),
                DialogType.Warning => new Style(Color.Yellow),
                _ => new Style(Color.Aqua),
            },
            Padding = new Padding(2, 0),
            Expand = true,
        };
    }
}
