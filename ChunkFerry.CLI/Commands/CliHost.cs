using ChunkFerry.CLI.Services.Credentials;
using Spectre.Console;

namespace ChunkFerry.CLI.Commands;

/// <summary>
/// What the command layer needs from the process beyond stdout and stderr: the current folder and, only in a terminal,
/// the prompts and the TUI. Tests use <see cref="Detached"/>, which never prompts.
/// </summary>
/// <param name="CurrentDirectory">Where <c>--workspace</c> defaults to (services walk up from it) and relative paths start.</param>
/// <param name="IsTerminal">stdin and stdout are a console: prompts and live progress are allowed (unless <c>--json</c>,
/// <c>--non-interactive</c> or <c>CI=true</c>).</param>
/// <param name="Confirm">Asks a yes/no question; the second argument is the answer Enter gives. Ctrl+C (the token)
/// ends the prompt with <see cref="OperationCanceledException"/>, which the command reports as exit 130.</param>
/// <param name="PromptCredentials">Asks for S3 credentials; null when the owner enters none. Observes the token like
/// <paramref name="Confirm"/>.</param>
/// <param name="PromptSecret">Asks for a password without echoing it; empty when nothing was entered. Observes the token
/// like <paramref name="Confirm"/>.</param>
/// <param name="LaunchTui">Runs the TUI over the services on a workspace path (null: the current folder); returns the exit code.</param>
public sealed record CliHost(
    string CurrentDirectory,
    bool IsTerminal,
    Func<string, bool, CancellationToken, bool> Confirm,
    Func<CancellationToken, S3Credentials?> PromptCredentials,
    Func<string, CancellationToken, string> PromptSecret,
    Func<Services.IOwnerServices, string?, CancellationToken, Task<int>> LaunchTui)
{
    /// <summary>No terminal: nothing prompts and the TUI never starts.</summary>
    public static CliHost Detached(string currentDirectory) => new(
        currentDirectory,
        IsTerminal: false,
        Confirm: (_, _, _) => false,
        PromptCredentials: _ => null,
        PromptSecret: (_, _) => "",
        LaunchTui: (_, _, _) => Task.FromResult(Services.ExitCodes.Usage));

    /// <summary>The real console.</summary>
    public static CliHost FromConsole() => new(
        Directory.GetCurrentDirectory(),
        IsTerminal: !Console.IsInputRedirected && !Console.IsOutputRedirected,
        Confirm: (question, defaultYes, ct) => Show(new ConfirmationPrompt(Markup.Escape(question)) { DefaultValue = defaultYes }, ct),
        PromptCredentials: PromptS3Credentials,
        PromptSecret: (question, ct) => Show(new TextPrompt<string>(Markup.Escape(question)).Secret(null).AllowEmpty(), ct),
        LaunchTui: TuiCommand.RunAsync);

    /// <summary>
    /// Shows <paramref name="prompt"/> until answered or <paramref name="ct"/> is cancelled. The async prompt polls for
    /// keys and observes the token; the synchronous one would block in ReadKey after Ctrl+C was already handled.
    /// </summary>
    private static T Show<T>(IPrompt<T> prompt, CancellationToken ct) =>
        prompt.ShowAsync(AnsiConsole.Console, ct).GetAwaiter().GetResult();

    private static S3Credentials? PromptS3Credentials(CancellationToken ct)
    {
        AnsiConsole.MarkupLine("[yellow]No S3 credentials found. Enter them to publish:[/]");
        var accessKey = Show(new TextPrompt<string>("Access Key ID:").AllowEmpty(), ct);
        var secretKey = Show(new TextPrompt<string>("Secret Access Key:").Secret().AllowEmpty(), ct);
        return string.IsNullOrWhiteSpace(accessKey) || string.IsNullOrWhiteSpace(secretKey)
            ? null
            : new S3Credentials { AccessKey = accessKey.Trim(), SecretKey = secretKey.Trim() };
    }
}
