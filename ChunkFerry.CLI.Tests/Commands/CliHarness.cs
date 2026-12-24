using ChunkFerry.CLI.Commands;

namespace ChunkFerry.CLI.Tests.Commands;

/// <summary>One command-line run over <see cref="RecordingServices"/> with captured stdout and stderr.</summary>
internal sealed class CliHarness
{
    public RecordingServices Services { get; init; } = new();

    /// <summary>The host; detached (no terminal, never prompts) on <see cref="CurrentDirectory"/> unless replaced.</summary>
    public CliHost? Host { get; set; }

    public string CurrentDirectory { get; init; } = Path.Combine(Path.GetTempPath(), "chunkferry-cli-harness");

    public Dictionary<string, string> Environment { get; } = new(StringComparer.Ordinal);

    public StringWriter Stdout { get; } = new();

    public StringWriter Stderr { get; } = new();

    /// <summary>Runs under <c>TestContext.Current.CancellationToken</c>.</summary>
    public Task<int> RunAsync(params string[] args) => RunWithTokenAsync(args, TestContext.Current.CancellationToken);

    public Task<int> RunWithTokenAsync(string[] args, CancellationToken ct) =>
        CliBuilder.RunAsync(Services, args, Stdout, Stderr, name => Environment.GetValueOrDefault(name),
            Host ?? CliHost.Detached(CurrentDirectory), ct);

    /// <summary>A terminal host: <paramref name="confirm"/> answers questions; anything else that prompts fails the test.</summary>
    public CliHost Terminal(Func<string, bool>? confirm = null) => CliHost.Detached(CurrentDirectory) with
    {
        IsTerminal = true,
        Confirm = (q, _, _) => (confirm ?? (x => throw new InvalidOperationException($"Unexpected prompt: {x}")))(q),
        PromptCredentials = _ => throw new InvalidOperationException("Unexpected credentials prompt"),
        PromptSecret = (q, _) => throw new InvalidOperationException($"Unexpected secret prompt: {q}"),
    };
}
