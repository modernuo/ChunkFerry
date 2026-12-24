using ChunkFerry.CLI.TUI.Core;
using ChunkFerry.CLI.TUI.Panels;
using Spectre.Console;
using Spectre.Console.Rendering;

namespace ChunkFerry.CLI.TUI.Screens;

/// <summary>The workspace, its channels' URLs, storage settings (<c>init --endpoint ...</c>) and publish credentials.</summary>
public sealed class SettingsScreen : IScreen
{
    private static readonly string[] Operations = [TuiOperations.Init];

    public TuiScreen Screen => TuiScreen.Settings;

    public IRenderable Render(TuiState state)
    {
        var ws = state.Workspace;
        var rows = new List<IRenderable>
        {
            new Rule("Workspace"),
            new Markup($"[dim]Path:[/]    {TuiText.Safe(ws.Path)}"),
            new Markup(ws.Found ? $"[dim]Project:[/] {TuiText.Safe(ws.ProjectName)} [dim]({TuiText.Safe(ws.ProjectId)})[/]" : "[yellow]No workspace[/]"),
        };
        foreach (var channel in ws.Channels)
        {
            rows.Add(new Markup($"[dim]Channel[/] {TuiText.Safe(channel.Id)}{(channel.IsDefault ? " [dim](default)[/]" : "")}: " +
                                (channel.CurrentVersion is null ? "[dim]not published[/]" : $"live {TuiText.Safe(channel.CurrentVersion)}") +
                                (channel.ManifestUrl is null ? "" : $" [dim]{TuiText.Safe(channel.ManifestUrl)}[/]")));
        }

        rows.Add(Text.Empty);
        rows.Add(new Rule("Storage and credentials"));
        rows.Add(new Markup("[yellow]c[/] [dim]configure storage (endpoint, bucket, public URL)[/]"));
        rows.Add(new Markup($"[yellow]a[/] [dim]enter publish credentials (stored in {TuiText.Safe(ws.CredentialStore)} if you agree)[/]"));
        rows.Add(Text.Empty);

        return new Layout("Main").SplitRows(
            new Layout("Info").Update(new Panel(new Rows(rows)) { Header = new PanelHeader(" Settings "), Border = BoxBorder.Rounded, Padding = new Padding(2, 1), Expand = true }),
            new Layout("Result").Update(OperationPanel.Render(state, Operations, "Last change", "No settings changed in this session.")));
    }

    public ITuiMessage? MapKey(ConsoleKeyInfo key, TuiState state)
    {
        if (KeyMatch.Plain(key, ConsoleKey.C)) return new OpenForm(FormKind.Storage);
        if (KeyMatch.Plain(key, ConsoleKey.A)) return new OpenForm(FormKind.Credentials);
        return null;
    }

    public IEnumerable<(string Key, string Label)> Actions(TuiState state) => [("c", "storage"), ("a", "credentials")];
}
