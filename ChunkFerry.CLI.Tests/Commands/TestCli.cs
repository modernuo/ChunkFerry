using ChunkFerry.CLI.Commands;
using ChunkFerry.CLI.Services;

namespace ChunkFerry.CLI.Tests;

/// <summary>Runs a command line through <see cref="CliBuilder"/> with the real services and the given writer.</summary>
internal static class TestCli
{
    /// <summary><paramref name="output"/> receives stdout and stderr; no terminal, so nothing prompts.</summary>
    public static Task<int> RunAsync(string command, string[] args, TextWriter output, CancellationToken ct) =>
        RunAsync([command, .. args], output, output, ct);

    public static Task<int> RunAsync(string[] args, TextWriter stdout, TextWriter stderr, CancellationToken ct) =>
        CliBuilder.RunAsync(OwnerServices.CreateDefault(), args, stdout, stderr, Environment.GetEnvironmentVariable,
            CliHost.Detached(Directory.GetCurrentDirectory()), ct);
}
