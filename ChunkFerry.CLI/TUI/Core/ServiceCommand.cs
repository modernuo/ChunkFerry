using ChunkFerry.CLI.Services;
using ChunkFerry.CLI.Services.Credentials;

namespace ChunkFerry.CLI.TUI.Core;

/// <summary>
/// A service call the reducer asks for: the request record the matching CLI command would build, and nothing else.
/// <see cref="TuiApplication"/> runs it through <see cref="Integration.ServiceRunner"/>; <paramref name="Operation"/> names
/// it in progress and in <see cref="OperationCompleted"/>.
/// </summary>
public abstract record ServiceCommand(string Operation);

/// <summary><c>status --versions</c>: the workspace, its channels and built versions.</summary>
public sealed record LoadStatusCommand(StatusRequest Request) : ServiceCommand(TuiOperations.Status);

/// <summary><c>status --channel c --files v</c>: the files of one built version.</summary>
public sealed record LoadFilesCommand(StatusRequest Request) : ServiceCommand(TuiOperations.Files);

public sealed record InitCommand(InitRequest Request) : ServiceCommand(TuiOperations.Init);

public sealed record BuildCommand(BuildRequest Request) : ServiceCommand(TuiOperations.Build);

public sealed record PublishCommand(PublishRequest Request) : ServiceCommand(TuiOperations.Publish);

public sealed record PromoteCommand(PromoteRequest Request) : ServiceCommand(TuiOperations.Promote);

/// <summary><c>republish</c>; a <see cref="RepublishRequest.DryRun"/> request is the preview shown before confirming.</summary>
public sealed record RepublishCommand(RepublishRequest Request)
    : ServiceCommand(Request.DryRun ? TuiOperations.RepublishPreview : TuiOperations.Republish);

public sealed record QuickstartCommand(QuickstartRequest Request) : ServiceCommand(TuiOperations.Quickstart);

public sealed record KeygenCommand(KeygenRequest Request) : ServiceCommand(TuiOperations.Keygen);

public sealed record SignCommand(SignRequest Request) : ServiceCommand(TuiOperations.Sign);

public enum PlayerAction
{
    Scan,
    Verify,
    Repair,
    Patch,
}

/// <summary><c>scan</c>, <c>verify</c>, <c>repair</c> or <c>patch</c> against a channel URL.</summary>
public sealed record PlayerCommand(PlayerAction Action, PlayerRequest Request) : ServiceCommand(TuiOperations.Player(Action));

/// <summary><c>files set-strategy</c>, once per selected file (each request's pattern is the file's anchored path).</summary>
public sealed record SetStrategyCommand(IReadOnlyList<FileStrategyRequest> Requests) : ServiceCommand(TuiOperations.Strategy);

/// <summary><c>files remove</c>, once per selected file.</summary>
public sealed record ExcludeFilesCommand(IReadOnlyList<ManagedRuleEditRequest> Requests) : ServiceCommand(TuiOperations.Exclude);

/// <summary><c>versions cleanup</c>; a <see cref="VersionsCleanupRequest.DryRun"/> request is the listing shown before confirming.</summary>
public sealed record CleanupCommand(VersionsCleanupRequest Request)
    : ServiceCommand(Request.DryRun ? TuiOperations.CleanupPreview : TuiOperations.Cleanup);

/// <summary>Entered publish credentials: saved to the credential store when <paramref name="Save"/>, else used for this run only.</summary>
public sealed record CredentialsCommand(S3Credentials Credentials, bool Save) : ServiceCommand(TuiOperations.Credentials)
{
    // Never print the secret (records print every member by default).
    public override string ToString() => $"CredentialsCommand {{ Save = {Save} }}";
}

/// <summary>Not a service call: asks the runner to cancel the running operation.</summary>
public sealed record CancelRunningCommand() : ServiceCommand(TuiOperations.Cancel);

/// <summary>Operation names, as <see cref="OperationCompleted.Operation"/> carries them.</summary>
public static class TuiOperations
{
    public const string Status = "status";
    public const string Files = "files";
    public const string Init = "init";
    public const string Build = "build";
    public const string Publish = "publish";
    public const string Promote = "promote";
    public const string Republish = "republish";
    public const string RepublishPreview = "republish-preview";
    public const string Quickstart = "quickstart";
    public const string Keygen = "keygen";
    public const string Sign = "sign";
    public const string Strategy = "set-strategy";
    public const string Exclude = "exclude";
    public const string Cleanup = "cleanup";
    public const string CleanupPreview = "cleanup-preview";
    public const string Credentials = "credentials";
    public const string Cancel = "cancel";

    public static string Player(PlayerAction action) => action switch
    {
        PlayerAction.Scan => "scan",
        PlayerAction.Verify => "verify",
        PlayerAction.Repair => "repair",
        _ => "patch",
    };

    /// <summary>The background loads: their failures show as a banner but they are not an outcome the screens list.</summary>
    public static bool IsLoad(string operation) => operation is Status or Files;
}
