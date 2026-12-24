using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace ChunkFerry.CLI.Services.Output;

/// <summary>
/// Renders a <see cref="ServiceResult{T}"/> and returns its exit code.
/// <para>
/// JSON mode: stdout gets exactly one <see cref="OwnerEnvelope{T}"/> object and nothing else; progress is suppressed.
/// Human mode: <c>data</c> goes to stdout through the caller's renderer; warnings, errors and progress go to stderr.
/// All text is written verbatim: nothing is interpreted as Spectre markup, and human output has control characters
/// (ANSI escape sequences included) removed, since paths, versions and messages can come from untrusted input.
/// </para>
/// </summary>
public sealed class ResultWriter(TextWriter stdout, TextWriter stderr, bool json)
{
    private readonly Lock _stderrLock = new();
    private StderrProgress? _progress;

    /// <summary>JSON mode: stdout holds one envelope and progress is silent.</summary>
    public bool Json => json;

    /// <summary>Reports operation events: to stderr in human mode, nowhere in JSON mode.</summary>
    public IProgress<OwnerEvent> Progress => json ? NullProgress.Instance : _progress ??= new StderrProgress(this);

    public int Write<T>(string command, ServiceResult<T> result, Action<TextWriter, T> human)
    {
        if (json)
        {
            WriteJson(command, result);
        }
        else
        {
            WriteHuman(result, human);
        }

        return result.ExitCode;
    }

    private void WriteJson<T>(string command, ServiceResult<T> result)
    {
        if (!OwnerJsonContext.WireOptions.TryGetTypeInfo(typeof(OwnerEnvelope<T>), out var info)
            || info is not JsonTypeInfo<OwnerEnvelope<T>> typeInfo)
        {
            throw new InvalidOperationException(
                $"OwnerEnvelope<{typeof(T).Name}> is not registered in {nameof(OwnerJsonContext)}.");
        }

        var envelope = new OwnerEnvelope<T>(command, result.Ok, result.ExitCode, result.Data, result.Error, result.Warnings);
        stdout.WriteLine(JsonSerializer.Serialize(envelope, typeInfo));
        stdout.Flush();
    }

    private void WriteHuman<T>(ServiceResult<T> result, Action<TextWriter, T> human)
    {
        // Data may accompany a failure (e.g. verify's mismatch list), so render it whenever present.
        if (result.Data is { } data)
        {
            var plain = new PlainTextWriter(stdout);
            human(plain, data);
            plain.Flush();
        }

        lock (_stderrLock)
        {
            foreach (var warning in result.Warnings)
            {
                stderr.WriteLine(Plain(warning.Path is null
                    ? $"warning: {warning.Message}"
                    : $"warning: {warning.Path}: {warning.Message}"));
            }

            if (result.Error is { } error)
            {
                stderr.WriteLine(Plain($"error: {error.Message}"));
                if (error.Inner is not null)
                {
                    stderr.WriteLine(Plain($"cause: {error.Inner}"));
                }

                if (error.Hint is not null)
                {
                    stderr.WriteLine(Plain($"hint: {error.Hint}"));
                }
            }

            stderr.Flush();
        }
    }

    private void WriteEvent(OwnerEvent ownerEvent)
    {
        var line = ownerEvent switch
        {
            OwnerProgress p => p.Item is null
                ? $"{p.Operation}: {p.Phase} {p.Done}/{p.Total}"
                : $"{p.Operation}: {p.Phase} {p.Done}/{p.Total} {p.Item}",
            OwnerNotice { Warning: true } n => $"warning: {n.Message}",
            OwnerNotice n => n.Message,
            _ => null,
        };

        if (line is null)
        {
            return;
        }

        lock (_stderrLock)
        {
            stderr.WriteLine(Plain(line));
            stderr.Flush();
        }
    }

    /// <summary>
    /// Writes <paramref name="text"/> to stderr as is (opt-in diagnostics such as a stack trace under CHUNKFERRY_DEBUG=1),
    /// control characters other than line breaks removed. Never touches stdout, in either mode.
    /// </summary>
    public void Diagnostic(string text)
    {
        lock (_stderrLock)
        {
            stderr.WriteLine(Plain(text, keepLineBreaks: true));
            stderr.Flush();
        }
    }

    /// <summary>
    /// <paramref name="text"/> as one line: control characters removed (tab kept) and each CR, LF or CRLF turned into a
    /// space, so an ESC (or C1 CSI) or a line break in a file name or message can neither drive the terminal nor forge
    /// an output line.
    /// </summary>
    public static string Plain(string text) => Plain(text, keepLineBreaks: false);

    /// <summary>As <see cref="Plain(string)"/>; <paramref name="keepLineBreaks"/> keeps CR and LF (multi-line output).</summary>
    public static string Plain(string text, bool keepLineBreaks)
    {
        if (!HasUnsafeControl(text, keepLineBreaks))
        {
            return text;
        }

        var builder = new System.Text.StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (!keepLineBreaks && c is '\r' or '\n')
            {
                if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                builder.Append(' ');
            }
            else if (!IsUnsafeControl(c, keepLineBreaks))
            {
                builder.Append(c);
            }
        }

        return builder.ToString();
    }

    private static bool HasUnsafeControl(string text, bool keepLineBreaks)
    {
        foreach (var c in text)
        {
            if (IsUnsafeControl(c, keepLineBreaks))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsUnsafeControl(char c, bool keepLineBreaks) =>
        char.IsControl(c) && c != '\t' && !(keepLineBreaks && c is '\r' or '\n');

    /// <summary>
    /// Removes unsafe control characters from everything a human renderer writes. Line breaks stay: renderers write
    /// multi-line output (for example the launcher snippet); single-line fields from untrusted input are paths, which
    /// ManifestPath already restricts.
    /// </summary>
    private sealed class PlainTextWriter(TextWriter inner) : TextWriter(inner.FormatProvider)
    {
        public override System.Text.Encoding Encoding => inner.Encoding;

        public override void Write(char value)
        {
            if (!IsUnsafeControl(value, keepLineBreaks: true))
            {
                inner.Write(value);
            }
        }

        public override void Write(string? value)
        {
            if (value is not null)
            {
                inner.Write(Plain(value, keepLineBreaks: true));
            }
        }

        public override void Write(char[] buffer, int index, int count) => Write(new string(buffer, index, count));

        public override void Flush() => inner.Flush();
    }

    private sealed class StderrProgress(ResultWriter writer) : IProgress<OwnerEvent>
    {
        public void Report(OwnerEvent value) => writer.WriteEvent(value);
    }

    private sealed class NullProgress : IProgress<OwnerEvent>
    {
        public static readonly NullProgress Instance = new();

        public void Report(OwnerEvent value)
        {
        }
    }
}
