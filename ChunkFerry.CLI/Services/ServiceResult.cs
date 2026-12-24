namespace ChunkFerry.CLI.Services;

/// <summary>Why an operation failed: a stable machine-readable <paramref name="Code"/>, a message and an optional hint.</summary>
/// <param name="Inner">
/// For an operation composed of others (quickstart): the code of the inner operation's error that stopped it; else null.
/// </param>
public sealed record ServiceError(string Code, string Message, string? Hint = null, string? Inner = null);

/// <summary>
/// A non-fatal problem. <paramref name="Code"/> is a stable machine-readable identifier (for example
/// <c>signing.unsigned</c>, <c>trust.unverified</c>, or an SDK <c>PatchWarningCodes</c> value); <paramref name="Path"/>
/// names the file it concerns, when there is one.
/// </summary>
public sealed record ServiceWarning(string Code, string Message, string? Path = null);

/// <summary>
/// The outcome of a service operation: what the CLI renders (human or JSON) and the process exit code. Services return
/// this instead of throwing or printing.
/// </summary>
public sealed record ServiceResult<T>(bool Ok, int ExitCode, T? Data, ServiceError? Error, IReadOnlyList<ServiceWarning> Warnings)
{
    public static ServiceResult<T> Success(T data, params ServiceWarning[] warnings) =>
        new(true, ExitCodes.Success, data, null, warnings);

    public static ServiceResult<T> Fail(int exitCode, string code, string message, string? hint = null)
    {
        ArgumentOutOfRangeException.ThrowIfEqual(exitCode, ExitCodes.Success);
        return new ServiceResult<T>(false, exitCode, default, new ServiceError(code, message, hint), []);
    }
}
