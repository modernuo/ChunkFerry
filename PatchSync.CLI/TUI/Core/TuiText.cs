using PatchSync.CLI.Services;
using PatchSync.CLI.Services.Output;
using PatchSync.CLI.Workspace;
using PatchSync.Common.Manifest;
using Spectre.Console;

namespace PatchSync.CLI.TUI.Core;

/// <summary>
/// Text helpers for rendering (R-11): every user or remote string (paths, versions, messages, notices) goes through
/// <see cref="Safe"/> before it is put into markup, or <see cref="Plain"/> before a <see cref="Text"/>: control characters
/// are removed and markup is never interpreted.
/// </summary>
public static class TuiText
{
    /// <summary><paramref name="text"/> with control characters removed, escaped for Spectre markup.</summary>
    public static string Safe(string? text) => Markup.Escape(Plain(text));

    /// <summary><paramref name="text"/> with control characters (line breaks included) removed.</summary>
    public static string Plain(string? text) => string.IsNullOrEmpty(text) ? string.Empty : ResultWriter.Plain(text);

    /// <summary>The meaning of an exit code, as the CLI documents it.</summary>
    public static string ExitCodeName(int exitCode) => exitCode switch
    {
        ExitCodes.Success => "success",
        ExitCodes.Failure => "failed",
        ExitCodes.Usage => "invalid input",
        ExitCodes.NotConfigured => "not configured",
        ExitCodes.VerificationFailed => "verification failed",
        ExitCodes.Network => "network or storage error",
        ExitCodes.IntegrityMismatch => "files do not match",
        ExitCodes.UpdatesPending => "updates pending",
        ExitCodes.Cancelled => "cancelled",
        _ => "error",
    };

    public static string Size(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:F1} KB",
        < 1024 * 1024 * 1024 => $"{bytes / (1024.0 * 1024):F1} MB",
        _ => $"{bytes / (1024.0 * 1024 * 1024):F2} GB",
    };

    /// <summary>Markup for a strategy; <paramref name="isOverride"/> adds a marker.</summary>
    public static string Strategy(UpdateStrategy strategy, bool isOverride)
    {
        var name = strategy switch
        {
            UpdateStrategy.Delta => "[cyan]Delta[/]",
            UpdateStrategy.AlwaysCompressed => "[blue]Compressed[/]",
            UpdateStrategy.HashCheck => "[yellow]HashCheck[/]",
            UpdateStrategy.CreateOnly => "[green]CreateOnly[/]",
            UpdateStrategy.Delete => "[red]Delete[/]",
            UpdateStrategy.UpdateIfNotModified => "[aqua]IfNotMod[/]",
            _ => Markup.Escape(strategy.ToString()),
        };
        return isOverride ? $"{name}[dim]*[/]" : name;
    }

    /// <summary>Markup for a version status (RolledBack included).</summary>
    public static string Status(VersionStatus status) => status switch
    {
        VersionStatus.Live => "[green]Live[/]",
        VersionStatus.Staged => "[yellow]Staged[/]",
        VersionStatus.Building => "[blue]Building[/]",
        VersionStatus.Publishing => "[blue]Publishing[/]",
        VersionStatus.Superseded => "[dim]Superseded[/]",
        VersionStatus.Archived => "[dim]Archived[/]",
        VersionStatus.Failed => "[red]Failed[/]",
        VersionStatus.RolledBack => "[red]RolledBack[/]",
        _ => Markup.Escape(status.ToString()),
    };

    public static string Truncate(string text, int max) =>
        text.Length <= max || max < 4 ? text : "..." + text[^(max - 3)..];
}
