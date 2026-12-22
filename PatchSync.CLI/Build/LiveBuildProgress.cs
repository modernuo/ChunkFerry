using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using PatchSync.CLI.Services;
using PatchSync.CLI.Services.Output;
using PatchSync.SDK.Release;
using Spectre.Console;
using Spectre.Console.Rendering;

namespace PatchSync.CLI.Build;

/// <summary>
/// Live display for <see cref="ReleaseBuilder"/> progress. Thread-safe: the builder reports from worker threads.
/// Implements IProgress directly for synchronous updates (avoids Progress&lt;T&gt; async posting).
/// </summary>
public sealed class LiveBuildProgress : IProgress<ReleaseBuildProgress>, IProgress<OwnerEvent>
{
    private readonly LiveDisplayContext _ctx;
    private readonly int _maxRecentFiles;
    private readonly ConcurrentQueue<string> _recentFiles = new();
    private readonly Stopwatch _stopwatch = Stopwatch.StartNew();
    private readonly object _renderLock = new();

    private ReleaseBuildPhase _phase;
    private int _filesDone;
    private int _filesTotal;
    private long _bytesDone;
    private long _bytesTotal;

    public LiveBuildProgress(LiveDisplayContext ctx, int maxRecentFiles = 8)
    {
        _ctx = ctx;
        _maxRecentFiles = maxRecentFiles;
    }

    void IProgress<ReleaseBuildProgress>.Report(ReleaseBuildProgress value) => Update(value);

    /// <summary>
    /// <see cref="ReleaseService"/> build progress: Done/Total count files while scanning and chunking, bytes after.
    /// </summary>
    void IProgress<OwnerEvent>.Report(OwnerEvent value)
    {
        if (value is not OwnerProgress { Operation: "build" } p || !Enum.TryParse<ReleaseBuildPhase>(p.Phase, ignoreCase: true, out var phase))
            return;
        lock (_renderLock)
        {
            var files = phase is ReleaseBuildPhase.Scanning or ReleaseBuildPhase.Chunking;
            Update(files
                ? new ReleaseBuildProgress(phase, (int)p.Done, (int)p.Total, _bytesDone, _bytesTotal, p.Item)
                : new ReleaseBuildProgress(phase, _filesDone, _filesTotal, p.Done, p.Total, p.Item));
        }
    }

    /// <summary>Updates progress from a worker. Thread-safe.</summary>
    public void Update(ReleaseBuildProgress progress)
    {
        lock (_renderLock)
        {
            _phase = progress.Phase;
            _filesDone = progress.FilesDone;
            _filesTotal = progress.FilesTotal;
            _bytesDone = progress.BytesDone;
            _bytesTotal = progress.BytesTotal;

            // The builder reports Chunking once per finished file.
            if (progress.Phase == ReleaseBuildPhase.Chunking && progress.CurrentFile != null)
            {
                _recentFiles.Enqueue(ResultWriter.Plain(progress.CurrentFile)); // no ESC, CR or LF from a file name reaches the terminal
                while (_recentFiles.Count > _maxRecentFiles)
                    _recentFiles.TryDequeue(out _);
            }

            _ctx.UpdateTarget(BuildTable());
        }
    }

    private IRenderable BuildTable()
    {
        var table = new Table()
            .Border(TableBorder.Rounded)
            .BorderColor(Color.Blue)
            .Expand();

        table.AddColumn(new TableColumn("[grey]Status[/]").Width(12));
        table.AddColumn(new TableColumn("[grey]Detail[/]"));
        table.AddColumn(new TableColumn("[grey]Size[/]").Width(12).RightAligned());

        var chunking = _phase is ReleaseBuildPhase.Scanning or ReleaseBuildPhase.Chunking;
        var pct = chunking
            ? (_filesTotal > 0 ? (double)_filesDone / _filesTotal : 0)
            : (_bytesTotal > 0 ? (double)_bytesDone / _bytesTotal : 0);
        var elapsed = _stopwatch.Elapsed;
        var rate = elapsed.TotalSeconds > 0 ? _bytesDone / elapsed.TotalSeconds : 0;

        table.AddRow(
            new Markup($"[yellow]{_phase}[/]"),
            new Markup($"{BuildProgressBar(pct, 30)} [white]{_filesDone}[/][grey]/[/][white]{_filesTotal}[/] files"),
            new Markup($"[cyan]{FormatBytes((long)rate)}/s[/]"));

        table.AddEmptyRow();

        foreach (var file in _recentFiles.ToArray().Reverse())
        {
            table.AddRow(
                new Markup("[green]Done[/]"),
                new Markup($"[grey]{Markup.Escape(TruncatePath(file, 55))}[/]"),
                new Markup(""));
        }

        table.AddEmptyRow();
        var elapsedStr = elapsed.TotalSeconds < 60
            ? $"{elapsed.TotalSeconds:F1}s"
            : $"{(int)elapsed.TotalMinutes}m {elapsed.Seconds}s";

        table.AddRow(
            new Markup("[grey]Stats[/]"),
            new Markup($"[cyan]{FormatBytes(_bytesDone)}[/] [grey]of[/] [cyan]{FormatBytes(_bytesTotal)}[/] [grey]processed[/]"),
            new Markup($"[grey]{elapsedStr}[/]"));

        return table;
    }

    private static string TruncatePath(string path, int maxLength)
    {
        if (path.Length <= maxLength)
            return path;
        return "..." + path[^(maxLength - 3)..];
    }

    private static string BuildProgressBar(double percentage, int width)
    {
        // Use ceiling for >= 100% to ensure full bar, round otherwise
        var filled = percentage >= 1.0
            ? width
            : (int)Math.Round(percentage * width);
        var empty = width - filled;

        var sb = new StringBuilder();
        sb.Append("[green]");
        sb.Append('█', Math.Max(0, filled));
        sb.Append("[/][grey]");
        sb.Append('░', Math.Max(0, empty));
        sb.Append("[/]");

        return sb.ToString();
    }

    private static string FormatBytes(long bytes)
    {
        return bytes switch
        {
            < 1024 => $"{bytes} B",
            < 1024 * 1024 => $"{bytes / 1024.0:F1} KB",
            < 1024 * 1024 * 1024 => $"{bytes / (1024.0 * 1024):F1} MB",
            _ => $"{bytes / (1024.0 * 1024 * 1024):F2} GB"
        };
    }
}
