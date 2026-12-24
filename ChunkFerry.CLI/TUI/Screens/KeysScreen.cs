using ChunkFerry.CLI.TUI.Core;
using ChunkFerry.CLI.TUI.Panels;
using Spectre.Console;
using Spectre.Console.Rendering;

namespace ChunkFerry.CLI.TUI.Screens;

/// <summary>Signing keys: <c>keygen</c> and <c>sign</c>.</summary>
public sealed class KeysScreen : IScreen
{
    private static readonly string[] Operations = [TuiOperations.Keygen, TuiOperations.Sign];

    public TuiScreen Screen => TuiScreen.Keys;

    public IRenderable Render(TuiState state) =>
        new Layout("Main").SplitRows(
            new Layout("Help").Size(6).Update(new Panel(new Rows(
                    new Markup("[yellow]g[/] [dim]generate a signing key pair (the private key never leaves this machine)[/]"),
                    new Markup("[yellow]s[/] [dim]sign manifest.json.zst / channel.json files, or add a signature for key rotation[/]"),
                    new Markup("[dim]Give players' launchers the public key (.pub.pem).[/]")))
                { Header = new PanelHeader(" Keys "), Border = BoxBorder.Rounded, Padding = new Padding(2, 0), Expand = true }),
            new Layout("Result").Update(OperationPanel.Render(state, Operations, "Result", "No key operation in this session.")));

    public ITuiMessage? MapKey(ConsoleKeyInfo key, TuiState state)
    {
        if (KeyMatch.Plain(key, ConsoleKey.G)) return new OpenForm(FormKind.Keygen);
        if (KeyMatch.Plain(key, ConsoleKey.S)) return new OpenForm(FormKind.Sign);
        return null;
    }

    public IEnumerable<(string Key, string Label)> Actions(TuiState state) => [("g", "keygen"), ("s", "sign"), ("Esc", "back")];
}
