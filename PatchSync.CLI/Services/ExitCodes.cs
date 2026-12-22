namespace PatchSync.CLI.Services;

/// <summary>Process exit codes for every owner and player command (D13). Scripts depend on these values.</summary>
public static class ExitCodes
{
    /// <summary>The operation succeeded (possibly with warnings).</summary>
    public const int Success = 0;

    /// <summary>The operation failed.</summary>
    public const int Failure = 1;

    /// <summary>Bad or missing arguments, or a removed command.</summary>
    public const int Usage = 2;

    /// <summary>No workspace, missing credentials or missing key.</summary>
    public const int NotConfigured = 3;

    /// <summary>Signature, hash or release-validation failure.</summary>
    public const int VerificationFailed = 4;

    /// <summary>Network or storage failure after retries.</summary>
    public const int Network = 5;

    /// <summary><c>verify</c> found mismatching files.</summary>
    public const int IntegrityMismatch = 6;

    /// <summary><c>scan --fail-if-outdated</c> found pending updates.</summary>
    public const int UpdatesPending = 7;

    /// <summary>The operation was cancelled (Ctrl+C).</summary>
    public const int Cancelled = 130;
}
