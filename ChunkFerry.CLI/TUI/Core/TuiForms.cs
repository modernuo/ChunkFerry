using ChunkFerry.CLI.Services;
using ChunkFerry.CLI.Services.Credentials;

namespace ChunkFerry.CLI.TUI.Core;

/// <summary>
/// The TUI's forms: their fields (prefilled from the selection or the last submitted values) and the mapping from field
/// values to the same request records the CLI options build. Nothing is validated here: an empty or wrong value goes to
/// the service, whose <see cref="ServiceResult{T}"/> error is what the owner sees.
/// </summary>
public static class TuiForms
{
    /// <summary>Separates several key files in one field.</summary>
    public const char ListSeparator = ';';

    public static readonly IReadOnlyList<string> PlayerActions = ["scan", "verify", "repair", "patch"];

    /// <summary>A new form of <paramref name="kind"/>, prefilled from <paramref name="state"/>.</summary>
    public static FormState Create(FormKind kind, TuiState state)
    {
        var ws = state.Workspace;
        return kind switch
        {
            FormKind.Build => new FormState(kind, "Build a version",
            [
                new("version", "Version", FieldKind.Text),
                new("channel", "Channel", FieldKind.Text, ws.CurrentChannel),
                new("source", "Source folder", FieldKind.Text, Hint: "empty: the workspace's input folder"),
                new("base", "Compare with", FieldKind.Text, Hint: "optional: version or channel:version"),
                new("notes", "Notes", FieldKind.Text),
                new("force", "Rebuild if it exists", FieldKind.Toggle),
            ]),
            FormKind.Publish => new FormState(kind, "Publish",
            [
                new("channel", "Channel", FieldKind.Text, ws.CurrentChannel),
                new("version", "Version", FieldKind.Text, ws.CurrentVersion ?? "", Hint: "empty: the newest staged or failed version"),
                new("target", "Target", FieldKind.Text, Hint: "empty: the channel's profile; or dir:<folder> or a profile name"),
                new("skipChannelJson", "Leave channel.json alone", FieldKind.Toggle),
                new("force", "Re-upload everything", FieldKind.Toggle),
            ]),
            FormKind.Promote => new FormState(kind, "Promote a version",
            [
                new("version", "Version", FieldKind.Text, ws.CurrentVersion ?? ""),
                new("from", "From channel", FieldKind.Text, ws.CurrentChannel),
                new("to", "To channel", FieldKind.Text),
                new("as", "As version", FieldKind.Text, Hint: "empty: the same name"),
                new("force", "Replace if it exists", FieldKind.Toggle),
            ]),
            FormKind.Rollback => new FormState(kind, "Roll back a channel",
            [
                new("channel", "Channel", FieldKind.Text, ws.CurrentChannel),
                new("to", "To version", FieldKind.Text, RollbackTarget(ws), Hint: "empty: the previous published version"),
                new("target", "Target", FieldKind.Text, Hint: "empty: the channel's profile; or dir:<folder>"),
            ]),
            FormKind.Quickstart => new FormState(kind, "Quickstart: init, keygen, build and publish",
            [
                new("workspace", "Workspace folder", FieldKind.Text, ws.Path),
                new("source", "Game files folder", FieldKind.Text),
                new("target", "Publish to", FieldKind.Text, Hint: "dir:<folder> or a publish profile name"),
                new("version", "First version", FieldKind.Text, Hint: "empty: 1.0.0"),
                new("channel", "Channel", FieldKind.Text, Hint: "empty: prod"),
                new("key", "Signing key file", FieldKind.Text, Hint: "empty: chunkferry-signing.key in the workspace"),
            ]),
            FormKind.Storage => new FormState(kind, "Storage (S3-compatible)",
            [
                new("endpoint", "Endpoint URL", FieldKind.Text),
                new("bucket", "Bucket", FieldKind.Text),
                new("region", "Region", FieldKind.Text, "auto"),
                new("prefix", "Key prefix", FieldKind.Text, Hint: "optional"),
                new("publicUrl", "Public URL", FieldKind.Text, Hint: "what players download from"),
                new("reconfigure", "Replace existing settings", FieldKind.Toggle),
            ]),
            FormKind.Credentials => new FormState(kind, "Publish credentials",
            [
                new("accessKey", "Access key ID", FieldKind.Text),
                new("secretKey", "Secret access key", FieldKind.Secret),
                new("save", $"Save to {ws.CredentialStore}", FieldKind.Toggle, On: true, Hint: "no: used for this session only"),
            ]),
            FormKind.Keygen => new FormState(kind, "Generate a signing key",
            [
                new("out", "Private key file", FieldKind.Text, DefaultKeyPath(ws)),
                new("plaintext", "Portable PEM (no DPAPI)", FieldKind.Toggle),
                new("force", "Overwrite existing files", FieldKind.Toggle),
            ]),
            FormKind.Sign => new FormState(kind, "Sign manifests",
            [
                new("path", "manifest.json.zst, channel.json or folder", FieldKind.Text),
                new("keys", "Private key files", FieldKind.Text, Hint: $"separate several with '{ListSeparator}'; empty: CHUNKFERRY_SIGNING_KEY"),
                new("add", "Keep existing signatures", FieldKind.Toggle),
            ]),
            FormKind.PlayerTools => new FormState(kind, "Player tools",
            [
                new("action", "Action", FieldKind.Choice, Choices: PlayerActions),
                new("url", "Channel URL", FieldKind.Text, Hint: "http(s) URL, file:// URI or folder holding channel.json"),
                new("install", "Install folder", FieldKind.Text),
                new("version", "Version", FieldKind.Text, Hint: "empty: channel.json's current version"),
                new("trustedKeys", "Trusted public keys", FieldKind.Text, Hint: $"key files, separated by '{ListSeparator}'"),
                new("allowUnsigned", "Allow unsigned releases (insecure)", FieldKind.Toggle),
                new("channelId", "Expected channel id", FieldKind.Text, Hint: "optional, for example prod"),
                new("multiRange", "CDN supports multi-range", FieldKind.Toggle),
                new("restoreModified", "Repair: restore player-edited files", FieldKind.Toggle),
            ]),
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
        };
    }

    /// <summary>
    /// The form as it opens: the last submitted values for forms that are not tied to the selection, else <see cref="Create"/>.
    /// The credentials form never keeps the secret.
    /// </summary>
    public static FormState Open(FormKind kind, TuiState state) =>
        kind is FormKind.Quickstart or FormKind.Storage or FormKind.Sign or FormKind.PlayerTools or FormKind.Keygen
        && state.SavedForms.TryGetValue(kind, out var saved)
            ? saved with { Focus = 0 }
            : Create(kind, state);

    /// <summary>The service command the submitted <paramref name="form"/> asks for.</summary>
    public static ServiceCommand ToCommand(FormState form, TuiState state)
    {
        var ws = state.Workspace.Path;
        string Text(string key) => form[key].Text.Trim();
        string? Optional(string key) => string.IsNullOrWhiteSpace(form[key].Text) ? null : form[key].Text.Trim();
        bool On(string key) => form[key].On;

        return form.Kind switch
        {
            FormKind.Build => new BuildCommand(new BuildRequest(ws, Optional("source"), Text("version"), Text("channel"),
                Base: Optional("base"), Notes: Optional("notes"), Force: On("force"))),
            FormKind.Publish => new PublishCommand(new PublishRequest(ws, Optional("channel"), Optional("version"),
                PublishTarget.Parse(Optional("target")), On("force"), SkipChannelJson: On("skipChannelJson"))),
            FormKind.Promote => new PromoteCommand(new PromoteRequest(ws, Text("version"), Text("from"), Text("to"),
                Optional("as"), On("force"))),
            // The preview first: the owner confirms the resolved rollback before anything is uploaded.
            FormKind.Rollback => new RollbackCommand(new RollbackRequest(ws, Text("channel"), Optional("to"),
                PublishTarget.Parse(Optional("target")), DryRun: true)),
            // No target: the service reports it missing (as `init --quickstart` without --target).
            FormKind.Quickstart => new QuickstartCommand(new QuickstartRequest(Text("workspace"), Text("source"),
                Optional("target") is { } target ? PublishTarget.Parse(target) : null!, Optional("version"), Optional("channel"),
                Optional("key"))),
            FormKind.Storage => new InitCommand(new InitRequest(ws,
                Storage: new StorageSettings(Text("endpoint"), Text("bucket"), Optional("region") ?? "auto", Optional("prefix"),
                    Text("publicUrl")),
                Reconfigure: On("reconfigure"))),
            FormKind.Credentials => new CredentialsCommand(
                new S3Credentials { AccessKey = Text("accessKey"), SecretKey = Text("secretKey") }, On("save")),
            FormKind.Keygen => new KeygenCommand(new KeygenRequest(Text("out"), On("force"), On("plaintext"))),
            FormKind.Sign => new SignCommand(new SignRequest(Text("path"), List(Text("keys")), On("add"))),
            FormKind.PlayerTools => new PlayerCommand(PlayerActionOf(form["action"].Value),
                new PlayerRequest(Text("url"), Text("install"), Optional("version"), List(Text("trustedKeys")),
                    AllowUnsigned: On("allowUnsigned"), MultiRange: On("multiRange"), RestoreModified: On("restoreModified"),
                    ExpectedChannelId: Optional("channelId"))),
            _ => throw new ArgumentOutOfRangeException(nameof(form), form.Kind, null),
        };
    }

    /// <summary>What a submitted form keeps for the next time it opens (never a secret).</summary>
    public static FormState ForSaving(FormState form) =>
        form.Kind == FormKind.Credentials ? form.With("secretKey", f => f with { Text = "" }) : form;

    private static IReadOnlyList<string> List(string value) =>
        value.Split(ListSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static PlayerAction PlayerActionOf(string name) => name switch
    {
        "verify" => PlayerAction.Verify,
        "repair" => PlayerAction.Repair,
        "patch" => PlayerAction.Patch,
        _ => PlayerAction.Scan,
    };

    /// <summary>The highlighted version when it is not the live one (empty: the service picks the previous one).</summary>
    private static string RollbackTarget(WorkspaceState ws) =>
        ws.CurrentVersion is { } v && v != ws.Channel?.CurrentVersion ? v : "";

    private static string DefaultKeyPath(WorkspaceState ws) => KeyService.DefaultKeyPath(ws.Found ? ws.Path : null);
}
