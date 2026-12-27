using ChunkFerry.CLI.Signing;
using ChunkFerry.CLI.Workspace;
using ChunkFerry.Common.Release;
using ChunkFerry.Common.Signing;
using ChunkFerry.Formats.Uop;
using ChunkFerry.Formats.UoPack;

namespace ChunkFerry.CLI.Services;

/// <summary>
/// The quickstart as a pure composition of the owner services: <see cref="IWorkspaceService.InitAsync"/> (the key path
/// becomes <c>signing.keyPath</c>, so later builds and publishes sign with it), <see cref="IKeyService.Keygen"/> unless
/// the key exists, <see cref="IReleaseService.BuildAsync"/> unless the version is already built, then
/// <see cref="IReleaseService.PublishAsync"/>. A failed step returns that step's exit code with the error code
/// <c>quickstart.stepFailed</c>, the step's own code as <see cref="ServiceError.Inner"/> and the step named in the message;
/// re-running resumes at that step. A channel that already has a different live version is refused
/// (<c>quickstart.channelLive</c>): quickstart only publishes a channel's first version.
/// </summary>
public sealed class QuickstartService(IWorkspaceService workspace, IKeyService keys, IReleaseService release) : IQuickstartService
{
    public const string DefaultVersion = "1.0.0";
    public const string DefaultChannel = "prod";

    private const string Operation = "quickstart";
    private const string ResumeHint = "fix the problem and run quickstart again; it resumes where it stopped";

    public QuickstartService() : this(new WorkspaceService(), new KeyService(), new ReleaseService()) { }

    /// <summary>
    /// The failure for a key file that was asked for but is not there; null when it is there or none was given. A new key
    /// must never stand in for the one the owner named: launchers would be built to trust the wrong key.
    /// </summary>
    public static ServiceResult<QuickstartResult>? MissingKey(string workspaceFolder, string? keyPath)
    {
        if (string.IsNullOrWhiteSpace(keyPath)) return null;
        var expected = Path.GetFullPath(Path.Combine(workspaceFolder, keyPath));
        if (File.Exists(expected)) return null;
        var fromCurrentFolder = Path.GetFullPath(keyPath);
        return ServiceResult<QuickstartResult>.Fail(ExitCodes.Usage, "quickstart.keyNotFound", $"Signing key file not found: {expected}",
            File.Exists(fromCurrentFolder)
                ? $"a relative --key starts at the workspace folder; to use the file in the current folder, pass --key \"{fromCurrentFolder}\""
                : "check the path (a relative one starts at the workspace folder), or leave --key out to create a new key");
    }

    public async Task<ServiceResult<QuickstartResult>> RunAsync(QuickstartRequest r, IProgress<OwnerEvent>? p, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(r);
        if (string.IsNullOrWhiteSpace(r.WorkspaceFolder))
            return ServiceResult<QuickstartResult>.Fail(ExitCodes.Usage, "quickstart.folderMissing", "No workspace folder given.");
        if (string.IsNullOrWhiteSpace(r.SourceFolder))
            return ServiceResult<QuickstartResult>.Fail(ExitCodes.Usage, "quickstart.sourceMissing", "No source folder given (--source).");
        if (r.Target is null)
            return ServiceResult<QuickstartResult>.Fail(ExitCodes.Usage, "quickstart.targetMissing", "No publish target given (--target).");

        var channel = string.IsNullOrWhiteSpace(r.Channel) ? DefaultChannel : r.Channel.Trim();
        var version = string.IsNullOrWhiteSpace(r.Version) ? DefaultVersion : r.Version.Trim();
        string workspacePath, sourcePath, keyPath;
        try
        {
            workspacePath = Path.GetFullPath(r.WorkspaceFolder);
            sourcePath = Path.GetFullPath(r.SourceFolder);
            keyPath = Path.GetFullPath(Path.Combine(workspacePath, string.IsNullOrWhiteSpace(r.KeyPath) ? KeyService.DefaultKeyFile : r.KeyPath));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return ServiceResult<QuickstartResult>.Fail(ExitCodes.Usage, "quickstart.pathInvalid", $"Invalid path: {ex.Message}");
        }
        // Before anything is created: a typo in --source must not leave a half-made workspace behind.
        if (!Directory.Exists(sourcePath))
            return ServiceResult<QuickstartResult>.Fail(ExitCodes.Usage, "quickstart.sourceNotFound", $"Source folder not found: {sourcePath}");

        if (MissingKey(workspacePath, r.KeyPath) is { } missingKey) return missingKey;

        var publicPath = keyPath + KeyService.PublicKeySuffix;
        var keyExisted = File.Exists(keyPath) || File.Exists(publicPath);
        var warnings = new List<ServiceWarning>();

        // 1. init (or reuse): records the key as signing.keyPath and the source as defaults.inputPath.
        Step(p, "init");
        var init = await workspace.InitAsync(
            new InitRequest(workspacePath, Channel: channel, SigningKeyPath: keyPath, InputPath: sourcePath), p, ct);
        if (!init.Ok) return StepFailed("init", init, warnings);
        // The key is created in the next step; a "public key missing" warning would only confuse.
        warnings.AddRange(init.Warnings.Where(w => keyExisted || w.Code != "signing.publicKeyMissing"));
        if (!init.Data!.Channels.Contains(channel))
            return StepFailed("init", ServiceResult<InitResult>.Fail(ExitCodes.Usage, "workspace.channelNotFound",
                $"The workspace in '{workspacePath}' has no '{channel}' channel (it has: {string.Join(", ", init.Data.Channels)}).",
                "pass --channel with one of them"), warnings);

        var status = await workspace.StatusAsync(new StatusRequest(workspacePath, channel, IncludeVersions: true), ct);
        if (!status.Ok) return StepFailed("init", status, warnings);
        var live = status.Data!.Channels.FirstOrDefault(c => c.Id == channel)?.CurrentVersion;
        if (live is not null && live != version)
            return ServiceResult<QuickstartResult>.Fail(ExitCodes.Failure, "quickstart.channelLive",
                $"The {channel} channel is already live with version {live}; quickstart only publishes a channel's first version.",
                "the channel is already set up: publish new versions with chunkferry build, then chunkferry publish")
                with { Warnings = [.. warnings] };
        var built = status.Data.Versions?.FirstOrDefault(v => v.Version == version);

        if (ct.IsCancellationRequested) return Cancelled(warnings);

        // 2. keygen, unless a key is already there (never overwritten).
        Step(p, "keygen");
        string keyId, publicKeyBase64;
        if (keyExisted)
        {
            var existing = ReadExistingKey(keyPath, publicPath);
            if (!existing.Ok) return StepFailed("keygen", existing, warnings);
            (keyId, publicKeyBase64) = (existing.Data!.KeyId, existing.Data.PublicKeyBase64);
            warnings.Add(new ServiceWarning("quickstart.keyReused", $"Reusing the existing signing key {keyPath}; it was not overwritten.", keyPath));
        }
        else
        {
            var keygen = keys.Keygen(new KeygenRequest(keyPath));
            if (!keygen.Ok) return StepFailed("keygen", keygen, warnings);
            warnings.AddRange(keygen.Warnings);
            (keyId, publicKeyBase64) = (keygen.Data!.KeyId, keygen.Data.PublicKeyBase64);
            warnings.Add(new ServiceWarning("signing.keyBackup",
                $"Back up the private key {keyPath}; never upload it. Without it you cannot publish updates players' launchers accept. " +
                "Before you ship a launcher, run: chunkferry key export --out <file on another device>",
                keyPath));
        }
        if (IsDpapiProtected(keyPath))
            warnings.Add(new ServiceWarning("signing.ciKey",
                $"The private key is protected for this Windows user only. For CI, restore a backup of it as a portable key with " +
                $"'chunkferry key import <backup> --out ci.key --plaintext' and pass its PEM text in {SigningKeyStore.EnvVar}.", keyPath));

        if (ct.IsCancellationRequested) return Cancelled(warnings);

        // 3. build, unless an earlier run already built this version (an interrupted build is rebuilt).
        Step(p, "build");
        var buildReused = built is not null && built.Status != VersionStatus.Building;
        if (buildReused)
        {
            warnings.Add(new ServiceWarning("quickstart.buildReused",
                $"Version {version} of {channel} is already built; it was reused, not rebuilt (release changed files as a new version)."));
        }
        else
        {
            // Force only replaces what is not a finished build: no version, an interrupted build, or a stray folder.
            var build = await release.BuildAsync(new BuildRequest(workspacePath, sourcePath, version, channel, Force: true), p, ct);
            if (!build.Ok) return StepFailed("build", build, warnings);
            warnings.AddRange(build.Warnings);
        }

        // Read back from the built version, so a reused build counts too.
        IReadOnlyList<string?> formats;
        var manifestPath = WorkspaceManager.ForPath(workspacePath).GetManifestPath(channel, version);
        try
        {
            formats = [.. ReleaseMetadata.DecodeManifest(await File.ReadAllBytesAsync(manifestPath, ct)).Files.Select(f => f.Format).Distinct()];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidReleaseException)
        {
            return StepFailed("build", ServiceResult<BuildResult>.Fail(ExitCodes.Failure, "workspace.io",
                $"Cannot read the built manifest {manifestPath}: {ex.Message}"), warnings);
        }

        // 4. publish: uploads what is missing (a resumed publish skips what is there), then channel.json last.
        Step(p, "publish");
        var publish = await release.PublishAsync(new PublishRequest(workspacePath, channel, version, r.Target), p, ct);
        if (!publish.Ok) return StepFailed("publish", publish, warnings);
        warnings.AddRange(publish.Warnings);

        var channelUrl = ChannelUrl(publish.Data!.ChannelJsonUrl, r.Target);
        return ServiceResult<QuickstartResult>.Success(new QuickstartResult(
            init.Data.WorkspacePath,
            keyId,
            keyPath,
            publicKeyBase64,
            channelUrl,
            LauncherSnippet(publicKeyBase64, channelUrl, channel, formats),
            channel,
            version,
            keyExisted,
            buildReused), [.. warnings]);
    }

    private static void Step(IProgress<OwnerEvent>? p, string step) =>
        p?.Report(new OwnerNotice(Operation, $"quickstart: {step}", Warning: false));

    /// <summary>The key id and public key of a key pair an earlier run (or the owner) created; both files must exist.</summary>
    private static ServiceResult<(string KeyId, string PublicKeyBase64)> ReadExistingKey(string keyPath, string publicPath)
    {
        if (!File.Exists(keyPath))
            return ServiceResult<(string, string)>.Fail(ExitCodes.NotConfigured, "signing.keyUnavailable",
                $"{publicPath} exists but its private key {keyPath} does not.",
                "restore the private key from your backup, or delete the .pub.pem to create a new key (players must then trust the new key)");
        if (!File.Exists(publicPath))
            return ServiceResult<(string, string)>.Fail(ExitCodes.NotConfigured, "signing.publicKeyMissing",
                $"{keyPath} exists but its public key {publicPath} does not.",
                "restore the .pub.pem, or move the private key away to create a new key");
        try
        {
            var key = TrustedKey.FromPem(File.ReadAllText(publicPath));
            return ServiceResult<(string, string)>.Success((key.KeyId, Convert.ToBase64String(key.Spki.Span)));
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            return ServiceResult<(string, string)>.Fail(ExitCodes.NotConfigured, "signing.publicKeyInvalid",
                $"Cannot read the public key {publicPath}: {ex.Message}");
        }
    }

    private static bool IsDpapiProtected(string keyPath)
    {
        try
        {
            return SigningKeyStore.IsDpapiProtected(keyPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>The channel root: the folder holding channel.json (as a <c>file://</c> URI for a folder target), else its URL's folder.</summary>
    internal static string ChannelUrl(string channelJsonUrl, PublishTarget target)
    {
        if (target.Directory is not null)
            return new Uri(Path.GetDirectoryName(Path.GetFullPath(channelJsonUrl))!).AbsoluteUri;
        var slash = channelJsonUrl.LastIndexOf('/');
        return slash < 0 ? "" : channelJsonUrl[..(slash + 1)];
    }

    /// <summary>
    /// The launcher setup an owner pastes; docs/sdk-integration.md shows the patch flow that follows.
    /// <paramref name="formats"/> are the format ids of the release's files: only their plugins are included.
    /// </summary>
    internal static string LauncherSnippet(string publicKeyBase64, string channelUrl, string channelId, IEnumerable<string?> formats)
    {
        var used = formats.ToHashSet();
        var plugins = new[] { (UopFormat.Id, Type: typeof(UopFormat)), (UoPackFormat.Id, Type: typeof(UoPackFormat)) }
            .Where(f => used.Contains(f.Id)).Select(f => f.Type).ToList();
        var local = Uri.TryCreate(channelUrl, UriKind.Absolute, out var uri) && uri.IsFile;

        List<string> lines =
        [
            "// ChunkFerry launcher setup: trust this key, read this channel.",
            $"// NuGet packages: {string.Join(", ", plugins.Select(t => t.Namespace).Prepend("ChunkFerry.SDK"))}",
        ];
        if (plugins.Count > 0)
            lines.Add("// The format plugins let a patch reuse unchanged parts of this release's UO files, so players download less.");
        lines.AddRange(plugins.Select(t => $"using {t.Namespace};"));
        lines.Add("using ChunkFerry.SDK.Client;");
        if (plugins.Count > 0) lines.Add("using ChunkFerry.SDK.Formats;");
        lines.AddRange(
        [
            "using ChunkFerry.SDK.Storage;",
            "",
            "var options = new PatchClientOptions",
            "{",
            $"    TrustedKeys = PatchClientOptions.ParseTrustedKeys([{Literal(publicKeyBase64)}]),",
            "    RequireSignature = true, // the default: refuse unsigned or tampered releases",
            $"    ExpectedChannelId = {Literal(channelId)}, // refuse another channel signed with the same key",
        ]);
        if (plugins.Count > 0)
            lines.Add($"    Formats = FormatRegistry.Empty{string.Concat(plugins.Select(t => $".Add(new {t.Name}())"))},");
        lines.Add("};");
        if (local)
        {
            lines.Add("// A local folder (testing). For players, upload it to your CDN and use its https URL with HttpStorageProvider.");
            lines.Add($"var storage = new LocalStorageProvider({Literal(uri!.LocalPath)});");
        }
        else
        {
            lines.Add($"using var storage = new HttpStorageProvider(new Uri({Literal(channelUrl)}));");
        }
        lines.Add("using var client = new ChunkFerryClient(storage, options);");
        return string.Join(Environment.NewLine, lines);
    }

    private static string Literal(string value) => "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    private static ServiceResult<QuickstartResult> StepFailed<T>(string step, ServiceResult<T> failed, List<ServiceWarning> warnings)
    {
        var e = failed.Error!;
        var hint = e.Hint is null ? ResumeHint : $"{e.Hint}; then run quickstart again (it resumes where it stopped)";
        return new ServiceResult<QuickstartResult>(false, failed.ExitCode, default,
            new ServiceError("quickstart.stepFailed", $"Quickstart stopped at step '{step}': {e.Message}", hint, e.Code),
            [.. warnings, .. failed.Warnings]);
    }

    private static ServiceResult<QuickstartResult> Cancelled(List<ServiceWarning> warnings) =>
        ServiceResult<QuickstartResult>.Fail(ExitCodes.Cancelled, "cancelled", "The quickstart was cancelled.") with { Warnings = warnings };
}
