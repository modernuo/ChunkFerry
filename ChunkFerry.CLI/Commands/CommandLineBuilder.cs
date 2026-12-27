using System.CommandLine;
using System.CommandLine.Help;
using System.CommandLine.Invocation;
using ChunkFerry.CLI.Build;
using ChunkFerry.CLI.Services;
using ChunkFerry.CLI.Signing;
using ChunkFerry.CLI.Services.Credentials;
using ChunkFerry.CLI.Services.Output;
using ChunkFerry.CLI.Formats;
using ChunkFerry.CLI.Workspace;
using ChunkFerry.Common.Manifest;
using ChunkFerry.Common.Release;
using ChunkFerry.SDK.Release;
using Spectre.Console;

namespace ChunkFerry.CLI.Commands;

/// <summary>
/// The command surface over <see cref="IOwnerServices"/>. Each command maps its options to a service request, calls
/// the service and writes the result through <see cref="ResultWriter"/> (human, or one <c>--json</c> envelope); nothing
/// else. Exit codes are <see cref="ExitCodes"/>; a parse error, an unknown command, or a missing required option is
/// <see cref="ExitCodes.Usage"/>.
/// </summary>
public static class CliBuilder
{
    /// <summary>The name the envelope's <c>command</c> carries for errors before any command was recognized.</summary>
    public const string RootName = "chunkferry";

    /// <summary>The command table, in help order.</summary>
    public static IReadOnlyList<string> CommandNames { get; } =
        ["init", "status", "files", "versions", "analyze", "build", "publish", "promote", "rollback", "keygen", "key", "sign", "patch", "repair", "scan",
         "verify", "tui"];

    /// <summary>The command line with console streams and an explicit environment; see <see cref="Create(IOwnerServices, Func{bool, ResultWriter}, Func{string, string?}, CliHost?)"/>.</summary>
    public static RootCommand Create(IOwnerServices services, TextWriter stdout, TextWriter stderr, Func<string, string?> getenv,
        CliHost? host = null) =>
        Create(services, json => new ResultWriter(stdout, stderr, json), getenv, host);

    /// <summary>
    /// The root command over <paramref name="services"/>. <paramref name="writers"/> makes the writer for a run, JSON or
    /// human. <paramref name="host"/> null: <see cref="CliHost.Detached"/> on the
    /// current folder (never prompts).
    /// </summary>
    public static RootCommand Create(IOwnerServices services, Func<bool, ResultWriter> writers, Func<string, string?> getenv,
        CliHost? host = null)
    {
        var cli = new Cli(services, writers, getenv, host ?? CliHost.Detached(Directory.GetCurrentDirectory()));
        var root = new RootCommand("ChunkFerry - CDN-only delta patching for game clients")
        {
            cli.Workspace,
            cli.Json,
            cli.NonInteractive,
            BuildInitCommand(cli),
            BuildStatusCommand(cli),
            BuildFilesCommand(cli),
            BuildVersionsCommand(cli),
            BuildBuildCommand(cli),
            BuildPublishCommand(cli),
            BuildAnalyzeCommand(cli),
            BuildPromoteCommand(cli),
            BuildRollbackCommand(cli),
            BuildKeygenCommand(cli),
            BuildKeyCommand(cli),
            BuildSignCommand(cli),
            BuildPatchCommand(cli),
            BuildRepairCommand(cli),
            BuildScanCommand(cli),
            BuildVerifyCommand(cli),
            BuildTuiCommand(cli),
        };

        // No command: the TUI in a terminal, else help; with --json, a usage error (stdout holds only an envelope).
        cli.SetAction(root, async (p, writer, ct) =>
        {
            if (writer.Json)
            {
                return writer.Write(RootName,
                    ServiceResult<string>.Fail(ExitCodes.Usage, "usage.noCommand", "No command given.", "run 'chunkferry --help'"),
                    static (_, _) => { });
            }

            if (cli.Interactive(p)) return await cli.Host.LaunchTui(cli.Services, p.GetValue(cli.Workspace), ct);
            return new HelpAction().Invoke(p);
        });
        return root;
    }

    /// <summary>The process entry point: real services and console; Ctrl+C cancels the run (exit 130).</summary>
    public static async Task<int> InvokeAsync(string[] args)
    {
        using var cts = new CancellationTokenSource();

        void OnCancel(object? sender, ConsoleCancelEventArgs e)
        {
            // The first Ctrl+C cancels cleanly; a second one terminates the process.
            if (cts.IsCancellationRequested) return;
            e.Cancel = true;
            cts.Cancel();
        }

        Console.CancelKeyPress += OnCancel;
        try
        {
            return await RunAsync(OwnerServices.CreateDefault(), args, Console.Out, Console.Error,
                Environment.GetEnvironmentVariable, CliHost.FromConsole(), cts.Token);
        }
        finally
        {
            Console.CancelKeyPress -= OnCancel;
        }
    }

    /// <summary>Parses and runs <paramref name="args"/> against <paramref name="services"/>.</summary>
    public static Task<int> RunAsync(IOwnerServices services, string[] args, TextWriter stdout, TextWriter stderr,
        Func<string, string?> getenv, CliHost? host, CancellationToken ct) =>
        InvokeAsync(Create(services, stdout, stderr, getenv, host), args, stdout, stderr, ct);

    /// <summary>
    /// Parses <paramref name="args"/>; a parse error is reported through <see cref="ResultWriter"/> (one envelope with
    /// <c>--json</c>) and returns <see cref="ExitCodes.Usage"/> (System.CommandLine's default would be 1). Help goes to
    /// <paramref name="stdout"/>.
    /// </summary>
    public static async Task<int> InvokeAsync(RootCommand root, string[] args, TextWriter stdout, TextWriter stderr,
        CancellationToken ct)
    {
        var parse = root.Parse(args);
        // Every action reports its own failures (Cli.SetAction), so System.CommandLine's trace-printing handler is off.
        var config = new InvocationConfiguration
        {
            Output = stdout, Error = stderr, ProcessTerminationTimeout = null, EnableDefaultExceptionHandler = false,
        };
        if (parse.Action is ParseErrorAction)
        {
            return WriteParseErrors(root, parse, stdout, stderr);
        }

        return await parse.InvokeAsync(config, ct);
    }

    private static int WriteParseErrors(RootCommand root, ParseResult parse, TextWriter stdout, TextWriter stderr)
    {
        var json = root.Options.OfType<Option<bool>>().First(o => o.Name == Cli.JsonName);
        var writer = new ResultWriter(stdout, stderr, parse.GetValue(json));
        var command = parse.CommandResult.Command;
        var name = command is RootCommand ? RootName : command.Name;

        var result = ServiceResult<string>.Fail(ExitCodes.Usage, "usage.invalid",
            string.Join(" ", parse.Errors.Select(e => e.Message)),
            command is RootCommand ? "run 'chunkferry --help'" : $"run 'chunkferry {name} --help'");
        return writer.Write(name, result, static (_, _) => { });
    }

    #region Workspace: init, status

    private static Command BuildInitCommand(Cli cli)
    {
        var folder = new Argument<string?>("folder")
        {
            Description = "Folder to make a workspace (default: --workspace, else the current folder)",
            Arity = ArgumentArity.ZeroOrOne,
        };
        var name = new Option<string?>("--name", "-n") { Description = "Project name" };
        var channels = new Option<string?>("--channels") { Description = "Comma-separated channels of a new workspace (default: prod,beta,dev)" };
        var channel = new Option<string?>("--channel", "-c") { Description = "Default channel (default: the first of --channels; quickstart: prod)" };
        var key = new Option<string?>("--key") { Description = "Private signing key file to record as signing.keyPath; its .pub.pem becomes trusted" };
        var reconfigure = new Option<bool>("--reconfigure") { Description = "Replace storage or signing settings that are already configured differently" };
        var endpoint = new Option<string?>("--endpoint") { Description = "S3 endpoint URL (storage for every channel's publish profile)" };
        var bucket = new Option<string?>("--bucket") { Description = "S3 bucket" };
        var region = new Option<string?>("--region") { Description = "S3 region (default: auto)" };
        var prefix = new Option<string?>("--prefix") { Description = "Key prefix inside the bucket" };
        var publicUrl = new Option<string?>("--public-url") { Description = "Public base URL players download from" };
        var quickstart = new Option<bool>("--quickstart") { Description = "Init, keygen, build and publish in one step (needs --source and --target)" };
        var source = new Option<string?>("--source") { Description = "Quickstart: the game files to release" };
        var target = new Option<string?>("--target") { Description = "Quickstart: where to publish, dir:<folder> or a publish profile name" };
        var version = new Option<string?>("--version", "-v") { Description = "Quickstart: the first version (default: 1.0.0)" };
        var clearCredentials = new Option<bool>("--clear-credentials")
        {
            Description = "Delete the stored publish credentials (the DPAPI or 0600 file); runs alone",
        };

        var command = new Command("init", "Create a workspace, or update storage and signing settings of an existing one")
        {
            folder, name, channels, channel, key, reconfigure, endpoint, bucket, region, prefix, publicUrl,
            quickstart, source, target, version, clearCredentials,
        };

        cli.SetAction(command, async (p, writer, ct) =>
        {
            if (p.GetValue(clearCredentials))
            {
                if (p.GetValue(quickstart) || p.GetValue(endpoint) is not null || p.GetValue(key) is not null || p.GetValue(name) is not null)
                    throw new UsageException("--clear-credentials runs alone.");
                return writer.Write("init", ClearCredentials(cli), HumanOutput.CredentialsCleared);
            }

            var workspaceFolder = cli.FullPath(p.GetValue(folder) ?? p.GetValue(cli.Workspace) ?? cli.Host.CurrentDirectory);
            var storage = p.GetValue(endpoint) is null && p.GetValue(bucket) is null && p.GetValue(publicUrl) is null
                          && p.GetValue(prefix) is null && p.GetValue(region) is null
                ? null
                : new StorageSettings(p.GetValue(endpoint) ?? "", p.GetValue(bucket) ?? "", p.GetValue(region) ?? "auto",
                    p.GetValue(prefix), p.GetValue(publicUrl) ?? "");
            var init = new InitRequest(workspaceFolder, p.GetValue(name), p.GetValue(channel), storage, p.GetValue(reconfigure),
                p.GetValue(channels)?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
                p.GetValue(key));

            if (!p.GetValue(quickstart))
            {
                if (p.GetValue(source) is not null || p.GetValue(target) is not null || p.GetValue(version) is not null)
                    throw new UsageException("--source, --target and --version belong to --quickstart.");
                return writer.Write("init", await cli.Services.Workspace.InitAsync(init, writer.Progress, ct), HumanOutput.Init);
            }

            // Before the settings are applied: a wrong --key must not leave a half-made workspace behind.
            if (QuickstartService.MissingKey(workspaceFolder, p.GetValue(key)) is { } missingKey)
                return writer.Write("init", missingKey, HumanOutput.Quickstart);

            // Workspace settings given with --quickstart are applied first; quickstart then reuses the workspace.
            if (storage is not null || init.Name is not null || init.Channels is not null || init.Reconfigure)
            {
                var applied = await cli.Services.Workspace.InitAsync(init, writer.Progress, ct);
                if (!applied.Ok) return writer.Write("init", applied, HumanOutput.Init);
            }

            // No --target: the channel's profile when storage was just given, else the service reports it missing.
            var publishTarget = p.GetValue(target) is { } spec ? PublishTarget.Parse(spec)
                : storage is not null ? PublishTarget.ChannelProfile
                : null;
            var request = new QuickstartRequest(workspaceFolder, Required(p.GetValue(source), "--source"), publishTarget!,
                p.GetValue(version), p.GetValue(channel), p.GetValue(key));
            var result = await cli.Services.Quickstart.RunAsync(request, writer.Progress, ct);
            // Missing credentials stop quickstart at its publish step; a terminal session enters them as for publish,
            // and the re-run resumes (key and build are reused). The first run's warnings (key backup) are kept.
            result = await RetryWithEnteredCredentialsAsync(cli, p, writer, "init", result,
                () => cli.Services.Quickstart.RunAsync(request, writer.Progress, ct), ct, keepFirstWarnings: true);
            return writer.Write("init", result, HumanOutput.Quickstart);
        });
        return command;
    }

    private static Command BuildStatusCommand(Cli cli)
    {
        var channel = new Option<string?>("--channel", "-c") { Description = "Only this channel (files: default channel)" };
        var versions = new Option<bool>("--versions") { Description = "List built versions" };
        var files = new Option<string?>("--files") { Description = "List the files of a built version" };
        var manifest = new Option<string?>("--manifest") { Description = "Summarize a manifest.json.zst or version folder (path or URL); needs no workspace" };

        var command = new Command("status", "Show the workspace, channels, versions, files or a manifest summary")
        {
            channel, versions, files, manifest,
        };

        cli.SetAction(command, async (p, writer, ct) =>
        {
            var request = new StatusRequest(cli.WorkspacePath(p), p.GetValue(channel), p.GetValue(versions), p.GetValue(files),
                p.GetValue(manifest));
            return writer.Write("status", await cli.Services.Workspace.StatusAsync(request, ct), HumanOutput.Status);
        });
        return command;
    }


    private static ServiceResult<CredentialsClearResult> ClearCredentials(Cli cli)
    {
        var store = cli.Services.Credentials;
        var file = store is CredentialChain chain ? chain.FileStore : store;
        bool deleted;
        try
        {
            deleted = file.Delete();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ServiceResult<CredentialsClearResult>.Fail(ExitCodes.Failure, "credentials.deleteFailed",
                $"Could not delete {file.Description}: {ex.Message}");
        }

        var environment = EnvCredentialStore.AllVariables.Any(v => !string.IsNullOrEmpty(cli.GetEnv(v)));
        var result = new CredentialsClearResult(deleted, file.Description, environment);
        return environment
            ? ServiceResult<CredentialsClearResult>.Success(result, new ServiceWarning("credentials.environment",
                "CHUNKFERRY_S3_* environment variables are set and still supply credentials; unset them to stop using them."))
            : ServiceResult<CredentialsClearResult>.Success(result);
    }

    private static Command BuildFilesCommand(Cli cli)
    {
        var setStrategy = new Command("set-strategy", "Override the update strategy of matching files in a built version (publish it again)");
        var pattern = new Argument<string>("pattern") { Description = "Glob over the release's file paths, e.g. *.uop or Data/**" };
        var strategy = new Argument<string>("strategy") { Description = $"One of: {string.Join(", ", StrategyNames())}" };
        var channel = new Option<string?>("--channel", "-c") { Description = "Channel (default: the workspace's default channel)" };
        var version = new Option<string?>("--version", "-v") { Description = "Built version (default: the channel's most recently built)" };
        var reason = new Option<string?>("--reason") { Description = "Why, recorded in the version metadata" };
        setStrategy.Add(pattern);
        setStrategy.Add(strategy);
        setStrategy.Add(channel);
        setStrategy.Add(version);
        setStrategy.Add(reason);
        cli.SetAction(setStrategy, async (p, writer, ct) =>
        {
            var request = new FileStrategyRequest(cli.WorkspacePath(p), p.GetValue(pattern)!, ParseStrategy(p.GetValue(strategy)),
                p.GetValue(channel), p.GetValue(version), p.GetValue(reason));
            return writer.Write("files set-strategy", await cli.Services.Workspace.SetFileStrategyAsync(request, ct), HumanOutput.FileStrategy);
        });

        var add = new Command("add", "Manage files matching a pattern from the next build on (an include rule in defaults.managed)");
        var addPattern = new Argument<string>("pattern") { Description = "Glob, e.g. Data/** or *.uop" };
        var addStrategy = new Option<string?>("--strategy") { Description = $"Update strategy for the matched files: {string.Join(", ", StrategyNames())}" };
        add.Add(addPattern);
        add.Add(addStrategy);
        cli.SetAction(add, async (p, writer, ct) =>
        {
            var request = new ManagedRuleEditRequest(cli.WorkspacePath(p), p.GetValue(addPattern)!, Include: true,
                p.GetValue(addStrategy) is { } s ? ParseStrategy(s) : null);
            return writer.Write("files add", await cli.Services.Workspace.EditManagedRulesAsync(request, ct), HumanOutput.ManagedRules);
        });

        var remove = new Command("remove", "Stop managing files matching a pattern from the next build on (an exclude in defaults.managed)");
        var removePattern = new Argument<string>("pattern") { Description = "Glob, e.g. Mods/** or *.cfg" };
        remove.Add(removePattern);
        cli.SetAction(remove, async (p, writer, ct) =>
        {
            var request = new ManagedRuleEditRequest(cli.WorkspacePath(p), p.GetValue(removePattern)!, Include: false);
            return writer.Write("files remove", await cli.Services.Workspace.EditManagedRulesAsync(request, ct), HumanOutput.ManagedRules);
        });

        // Listing is `status --files <version>`.
        return new Command("files", "Edit per-file update strategies and the workspace's managed rules") { setStrategy, add, remove };
    }

    private static Command BuildVersionsCommand(Cli cli)
    {
        var cleanup = new Command("cleanup", "Delete old local version folders (never remote objects); Live and pending versions are kept");
        var channel = new Option<string?>("--channel", "-c") { Description = "Channel (default: the workspace's default channel)" };
        var keep = new Option<int>("--keep", "-k")
        {
            Description = $"Keep this many most recent versions (default {VersionsCleanupRequest.DefaultKeep})",
            DefaultValueFactory = _ => VersionsCleanupRequest.DefaultKeep,
        };
        var dryRun = new Option<bool>("--dry-run") { Description = "List what would be deleted; delete nothing" };
        cleanup.Add(channel);
        cleanup.Add(keep);
        cleanup.Add(dryRun);
        cli.SetAction(cleanup, async (p, writer, ct) =>
        {
            var request = new VersionsCleanupRequest(cli.WorkspacePath(p), p.GetValue(channel), p.GetValue(keep), p.GetValue(dryRun));
            return writer.Write("versions cleanup", await cli.Services.Workspace.CleanupVersionsAsync(request, ct), HumanOutput.VersionsCleanup);
        });

        // Listing is `status --versions`; rolling back is `rollback`.
        return new Command("versions", "Maintain the local built versions") { cleanup };
    }

    private static IEnumerable<string> StrategyNames() => Enum.GetNames<UpdateStrategy>().Where(n => n != nameof(UpdateStrategy.Delete));

    private static UpdateStrategy ParseStrategy(string? value) =>
        Enum.TryParse<UpdateStrategy>(value, ignoreCase: true, out var strategy) && !int.TryParse(value, out _)
            ? strategy
            : throw new UsageException($"Unknown strategy '{value}' (valid: {string.Join(", ", StrategyNames())}).");

    #endregion

    #region Release: build, publish, promote, rollback

    private static Command BuildBuildCommand(Cli cli)
    {
        var source = new Option<string?>("--source") { Description = "The game files (default: the workspace's defaults.inputPath)" };
        var version = new Option<string?>("--version", "-v") { Description = "Version to build (required)" };
        var channel = new Option<string?>("--channel", "-c") { Description = "Channel (default: the workspace's default channel)" };
        var key = new Option<string?>("--key") { Description = "Sign with this private key file instead of signing.keyPath / CHUNKFERRY_SIGNING_KEY" };
        var baseVersion = new Option<string?>("--base", "-b") { Description = "Compare with this version (version or channel:version)" };
        var managed = new Option<string?>("--managed")
        {
            Description = $"Managed-set preset ({string.Join(", ", ManagedPresets.Names)}); replaces the workspace's defaults.managed",
        };
        var notes = new Option<string?>("--notes") { Description = "Release notes" };
        var tags = new Option<string?>("--tags") { Description = "Comma-separated tags" };
        var force = new Option<bool>("--force") { Description = "Rebuild a version that already exists" };
        var dryRun = new Option<bool>("--dry-run") { Description = "Validate and report what would be built; write nothing" };
        var algorithm = new Option<string?>("--algorithm") { Description = "Advanced: chunking algorithm (fastcdc-v1)" };
        var minChunk = new Option<int?>("--min-chunk") { Description = "Advanced: minimum chunk size in bytes" };
        var avgChunk = new Option<int?>("--avg-chunk") { Description = "Advanced: average chunk size in bytes" };
        var maxChunk = new Option<int?>("--max-chunk") { Description = "Advanced: maximum chunk size in bytes" };

        var command = new Command("build", "Chunk and bundle the game files into a staged release version")
        {
            source, version, channel, key, baseVersion, managed, notes, tags, force, dryRun,
            algorithm, minChunk, avgChunk, maxChunk,
        };

        cli.SetAction(command, async (p, writer, ct) =>
        {
            ManagedSet? managedSet = null;
            if (p.GetValue(managed) is { } preset && !ManagedPresets.TryGet(preset, out managedSet))
                throw new UsageException($"Unknown managed preset '{preset}' (valid: {string.Join(", ", ManagedPresets.Names)}).");

            var request = new BuildRequest(
                cli.WorkspacePath(p),
                p.GetValue(source),
                Required(p.GetValue(version), "--version"),
                p.GetValue(channel) ?? "",
                SigningKeyPath: p.GetValue(key),
                Base: p.GetValue(baseVersion),
                Notes: p.GetValue(notes),
                Tags: p.GetValue(tags),
                Force: p.GetValue(force),
                DryRun: p.GetValue(dryRun),
                Algorithm: p.GetValue(algorithm),
                MinChunk: p.GetValue(minChunk) ?? 0,
                AvgChunk: p.GetValue(avgChunk) ?? 0,
                MaxChunk: p.GetValue(maxChunk) ?? 0,
                Managed: managedSet);

            ServiceResult<BuildResult> result = null!;
            if (cli.Host.IsTerminal && !writer.Json && !request.DryRun)
            {
                await AnsiConsole.Live(new Text("Starting build..."))
                    .AutoClear(false)
                    .StartAsync(async ctx => result = await cli.Services.Release.BuildAsync(request, new LiveBuildProgress(ctx), ct));
            }
            else
            {
                result = await cli.Services.Release.BuildAsync(request, request.DryRun ? null : writer.Progress, ct);
            }

            return writer.Write("build", result, HumanOutput.Build);
        });
        return command;
    }

    private static Command BuildAnalyzeCommand(Cli cli)
    {
        var newFolder = new Argument<string>("new") { Description = "The game files of the new version" };
        var oldFolder = new Argument<string?>("old") { Description = "The game files players have now", Arity = ArgumentArity.ZeroOrOne };
        var top = new Option<int?>("--top") { Description = $"The most files to list (default: {AnalyzeRequest.DefaultTop})" };
        var command = new Command("analyze", "Show which files make an update large, and why (writes nothing)") { newFolder, oldFolder, top };

        cli.SetAction(command, async (p, writer, ct) =>
        {
            var request = new AnalyzeRequest(p.GetValue(newFolder)!, p.GetValue(oldFolder), p.GetValue(top) ?? AnalyzeRequest.DefaultTop);
            return writer.Write("analyze", await cli.Services.Analyze.AnalyzeAsync(request, writer.Progress, ct), HumanOutput.Analyze);
        });
        return command;
    }

    private static Command BuildPublishCommand(Cli cli)
    {
        var version = new Option<string?>("--version", "-v") { Description = "Version to publish (default: the channel's newest staged, failed or interrupted version newer than the live one)" };
        var channel = new Option<string?>("--channel", "-c") { Description = "Channel (default: the workspace's default channel)" };
        var target = new Option<string?>("--target") { Description = "dir:<folder>, or a publish profile name (default: the channel's profile)" };
        var force = new Option<bool>("--force") { Description = "Re-upload everything, even over a different build published as this version" };
        var key = new Option<string?>("--key") { Description = "Sign with this private key file instead of signing.keyPath / CHUNKFERRY_SIGNING_KEY" };
        var skipChannelJson = new Option<bool>("--skip-channel-json") { Description = "Upload the version but leave channel.json alone (stage now, flip later)" };

        var command = new Command("publish", "Upload a built version, then make it current (channel.json last)")
        {
            version, channel, target, force, key, skipChannelJson,
        };

        cli.SetAction(command, async (p, writer, ct) =>
        {
            var request = new PublishRequest(cli.WorkspacePath(p), p.GetValue(channel), p.GetValue(version),
                PublishTarget.Parse(p.GetValue(target)), p.GetValue(force), p.GetValue(key), p.GetValue(skipChannelJson));
            var result = await cli.Services.Release.PublishAsync(request, writer.Progress, ct);
            result = await RetryWithEnteredCredentialsAsync(cli, p, writer, "publish", result,
                () => cli.Services.Release.PublishAsync(request, writer.Progress, ct), ct);
            return writer.Write("publish", result, HumanOutput.Publish);
        });
        return command;
    }

    private static Command BuildPromoteCommand(Cli cli)
    {
        var version = new Option<string?>("--version", "-v") { Description = "The built version to promote (required)" };
        var from = new Option<string?>("--from") { Description = "Source channel (required)" };
        var to = new Option<string?>("--to") { Description = "Target channel (required)" };
        var asVersion = new Option<string?>("--as") { Description = "Version name in the target channel (default: the same)" };
        var force = new Option<bool>("--force", "-f") { Description = "Replace a target version that already exists" };

        var command = new Command("promote", "Copy a built version to another channel as a staged version (publish uploads it)")
        {
            version, from, to, asVersion, force,
        };

        cli.SetAction(command, async (p, writer, ct) =>
        {
            var request = new PromoteRequest(cli.WorkspacePath(p), Required(p.GetValue(version), "--version"),
                Required(p.GetValue(from), "--from"), Required(p.GetValue(to), "--to"), p.GetValue(asVersion), p.GetValue(force));
            var result = await cli.Services.Release.PromoteAsync(request, ct);
            if (result.Error?.Code == "promote.targetExists" && cli.Interactive(p)
                && cli.Host.Confirm($"{request.ToChannel}/{request.As ?? request.Version} already exists. Replace it?", false, ct))
            {
                result = await cli.Services.Release.PromoteAsync(request with { Force = true }, ct);
            }

            return writer.Write("promote", result, HumanOutput.Promote);
        });
        return command;
    }

    private static Command BuildRollbackCommand(Cli cli)
    {
        var channel = new Option<string?>("--channel", "-c") { Description = "Channel (default: the workspace's default channel)" };
        var to = new Option<string?>("--to") { Description = "Published version to go back to (default in a terminal: the previous one, after a confirmation)" };
        var target = new Option<string?>("--target") { Description = "dir:<folder>, or a publish profile name (default: the channel's profile)" };
        var key = new Option<string?>("--key") { Description = "Sign channel.json with this private key file" };

        var command = new Command("rollback", "Point a channel back at a version published earlier (re-signs and uploads channel.json only)")
        {
            channel, to, target, key,
        };

        cli.SetAction(command, async (p, writer, ct) =>
        {
            var request = new RollbackRequest(cli.WorkspacePath(p), p.GetValue(channel) ?? "", p.GetValue(to),
                PublishTarget.Parse(p.GetValue(target)), p.GetValue(key));

            // Without --to, the target is resolved and shown first: never a silent rollback to a default version.
            if (string.IsNullOrWhiteSpace(request.ToVersion))
            {
                if (!cli.Interactive(p)) throw new UsageException("Missing required option: --to (only a terminal session may confirm the previous version).");

                var previewRequest = request with { DryRun = true };
                var preview = await cli.Services.Release.RollbackAsync(previewRequest, ct);
                preview = await RetryWithEnteredCredentialsAsync(cli, p, writer, "rollback", preview,
                    () => cli.Services.Release.RollbackAsync(previewRequest, ct), ct);
                if (!preview.Ok) return writer.Write("rollback", preview, HumanOutput.Rollback);
                var plan = preview.Data!;
                var left = preview.Warnings.FirstOrDefault(w => w.Code == ReleaseService.RollbackFilesLeftCode) is { } warning
                    ? warning.Message + Environment.NewLine
                    : "";
                if (!cli.Host.Confirm($"{left}Roll {plan.Channel} back from {plan.From} to {plan.To}? This re-signs and uploads channel.json.", false, ct))
                {
                    return writer.Write("rollback", ServiceResult<RollbackResult>.Fail(ExitCodes.Cancelled, "cancelled",
                        "Rollback declined; nothing was changed."), HumanOutput.Rollback);
                }

                request = request with { ToVersion = plan.To };
            }

            var result = await cli.Services.Release.RollbackAsync(request, ct);
            result = await RetryWithEnteredCredentialsAsync(cli, p, writer, "rollback", result,
                () => cli.Services.Release.RollbackAsync(request, ct), ct);
            return writer.Write("rollback", result, HumanOutput.Rollback);
        });
        return command;
    }

    /// <summary>
    /// After <c>credentials.missing</c> (publish, rollback, or a quickstart stopped at its publish step), a terminal
    /// session may enter the credentials once: saved to the credential store only if the owner agrees
    /// (<c>[Y/n]</c>), else used for this run only; then <paramref name="retry"/> runs. The TUI follows the same rule.
    /// Any other result, and every result outside a terminal, is returned as is. <paramref name="keepFirstWarnings"/>
    /// also keeps the failed run's warnings (once each).
    /// </summary>
    private static async Task<ServiceResult<T>> RetryWithEnteredCredentialsAsync<T>(Cli cli, ParseResult p, ResultWriter writer,
        string operation, ServiceResult<T> result, Func<Task<ServiceResult<T>>> retry, CancellationToken ct,
        bool keepFirstWarnings = false)
    {
        if (!MissingCredentials(result.Error) || !cli.Interactive(p) || cli.Host.PromptCredentials(ct) is not { } credentials)
            return result;

        var save = cli.Host.Confirm($"Save the credentials to {cli.Services.Credentials.Description}?", true, ct);
        var entered = CredentialEntry.Apply(cli.Services, credentials, save);
        if (entered.Data!.Saved)
            writer.Progress.Report(new OwnerNotice(operation, $"Credentials saved to {entered.Data.Store}.", false));

        var retried = await retry();
        IEnumerable<ServiceWarning> first = keepFirstWarnings ? result.Warnings : [];
        return retried with { Warnings = [.. first.Concat(entered.Warnings).Concat(retried.Warnings).Distinct()] };
    }

    private static bool MissingCredentials(ServiceError? error) =>
        error is { Code: "credentials.missing" } or { Code: "quickstart.stepFailed", Inner: "credentials.missing" };

    #endregion

    #region Keys: keygen, key export, key import, sign

    private static Command BuildKeygenCommand(Cli cli)
    {
        var output = new Option<string?>("--out", "-o") { Description = $"Private key file (default ./{KeyService.DefaultKeyFile}); the public key goes to <file>{KeyService.PublicKeySuffix}" };
        var plaintext = new Option<bool>("--plaintext") { Description = "Write a portable PEM instead of a DPAPI-protected file (Windows)" };
        var force = new Option<bool>("--force") { Description = "Overwrite existing key files" };

        var command = new Command("keygen", "Generate a release signing key pair") { output, plaintext, force };

        cli.SetAction(command, (p, writer, _) =>
        {
            var request = new KeygenRequest(p.GetValue(output) ?? KeyService.DefaultKeyFile, p.GetValue(force), p.GetValue(plaintext));
            return Task.FromResult(writer.Write("keygen", cli.Services.Keys.Keygen(request), HumanOutput.Keygen));
        });
        return command;
    }

    private static Command BuildKeyCommand(Cli cli)
    {
        var backupOut = new Option<string>("--out", "-o")
        {
            Description = "Backup file to write, for example on a USB stick (required)",
            Required = true,
        };
        var key = new Option<string?>("--key", "-k") { Description = "Private key file (default: the workspace's signing key)" };
        var replaceBackup = new Option<bool>("--force") { Description = "Replace an existing backup file" };
        var export = new Command("export", "Write a password-protected backup of the signing key that any PC can restore")
        {
            backupOut, key, replaceBackup,
        };
        cli.SetAction(export, async (p, writer, ct) =>
        {
            var request = new KeyExportRequest(cli.WorkspacePath(p), cli.FullPath(p.GetValue(backupOut)!), cli.KeyPassword(p, confirm: true, ct),
                p.GetValue(key) is { } path ? cli.FullPath(path) : null, p.GetValue(replaceBackup));
            return writer.Write("key export", await cli.Services.Keys.ExportAsync(request, ct), HumanOutput.KeyExport);
        });

        var backup = new Argument<string>("backup") { Description = "The file 'key export' wrote" };
        var keyOut = new Option<string?>("--out", "-o") { Description = "Private key file to write (default: the workspace's signing key)" };
        var plaintext = new Option<bool>("--plaintext") { Description = "Write a portable PEM instead of a DPAPI-protected file (Windows)" };
        var force = new Option<bool>("--force") { Description = "Replace an existing private key file (never another key's)" };
        var import = new Command("import", "Restore the signing key from a backup") { backup, keyOut, plaintext, force };
        cli.SetAction(import, async (p, writer, ct) =>
        {
            var request = new KeyImportRequest(cli.WorkspacePath(p), cli.FullPath(p.GetValue(backup)!), cli.KeyPassword(p, confirm: false, ct),
                p.GetValue(keyOut) is { } path ? cli.FullPath(path) : null, p.GetValue(force), p.GetValue(plaintext));
            return writer.Write("key import", await cli.Services.Keys.ImportAsync(request, ct), HumanOutput.Keygen);
        });

        return new Command("key", "Back up or restore the signing key") { export, import };
    }

    private static Command BuildSignCommand(Cli cli)
    {
        var path = new Argument<string>("path") { Description = "manifest.json.zst or channel.json, or a folder holding them" };
        var key = new Option<string[]>("--key", "-k")
        {
            Description = "Private key file; repeat for several keys (default: CHUNKFERRY_SIGNING_KEY)",
            AllowMultipleArgumentsPerToken = false,
        };
        var add = new Option<bool>("--add") { Description = "Keep existing signatures and add these (key rotation)" };

        var command = new Command("sign", "Sign manifest.json.zst and channel.json files") { path, key, add };

        cli.SetAction(command, async (p, writer, ct) =>
        {
            var request = new SignRequest(p.GetValue(path)!, p.GetValue(key) ?? [], p.GetValue(add));
            return writer.Write("sign", await cli.Services.Keys.SignAsync(request, ct), HumanOutput.Sign);
        });
        return command;
    }

    #endregion

    #region Player tools: patch, repair, scan, verify

    /// <summary>The options every player command shares.</summary>
    private sealed class PlayerOptions
    {
        private readonly Option<string?> _url = new("--url", "-u") { Description = "Channel root (holds channel.json and versions/): http(s) URL, file:// URI or folder (required)" };
        private readonly Option<string?> _install = new("--install") { Description = "Installation folder (required)" };
        private readonly Option<string?> _version = new("--version") { Description = "Release to use (default: channel.json's current version). An install updated from a channel accepts only the version it has" };
        private readonly Option<bool> _multiRange = new("--multi-range") { Description = "The CDN answers multi-range requests (fewer requests)" };
        private readonly Option<string[]> _trustedKey = new("--trusted-key")
        {
            Description = "Public key file (PEM or DER) trusted to sign releases; repeatable. Required unless --allow-unsigned",
            AllowMultipleArgumentsPerToken = false,
        };
        private readonly Option<bool> _allowUnsigned = new("--allow-unsigned") { Description = "Use releases without checking signatures, even with --trusted-key (development only)" };
        private readonly Option<string?> _channelId = new("--channel-id") { Description = "Refuse a channel.json that names another channel (for example prod)" };

        public PlayerOptions(Command command)
        {
            command.Add(_url);
            command.Add(_install);
            command.Add(_version);
            command.Add(_multiRange);
            command.Add(_trustedKey);
            command.Add(_allowUnsigned);
            command.Add(_channelId);
        }

        public PlayerRequest Request(ParseResult p, bool restoreModified = false) => new(
            Required(p.GetValue(_url), "--url"),
            Required(p.GetValue(_install), "--install"),
            p.GetValue(_version),
            p.GetValue(_trustedKey) ?? [],
            p.GetValue(_allowUnsigned),
            p.GetValue(_multiRange),
            restoreModified,
            p.GetValue(_channelId));
    }

    private static Command BuildPatchCommand(Cli cli)
    {
        var command = new Command("patch", "Update an installation to a release (scan shows what it would do)");
        var options = new PlayerOptions(command);

        cli.SetAction(command, async (p, writer, ct) => writer.Write("patch",
            await cli.Services.Player.PatchAsync(options.Request(p), HumanOutput.PhaseProgress(writer.Progress), ct), HumanOutput.Patch));
        return command;
    }

    private static Command BuildRepairCommand(Cli cli)
    {
        var restoreModified = new Option<bool>("--restore-modified")
        {
            Description = "Also restore UpdateIfNotModified files the player edited (CreateOnly files are always kept)",
        };
        var command = new Command("repair", "Re-hash every managed file and restore the ones that differ");
        var options = new PlayerOptions(command);
        command.Add(restoreModified);

        cli.SetAction(command, async (p, writer, ct) => writer.Write("repair",
            await cli.Services.Player.RepairAsync(options.Request(p, p.GetValue(restoreModified)), HumanOutput.PhaseProgress(writer.Progress), ct),
            HumanOutput.Repair));
        return command;
    }

    private static Command BuildScanCommand(Cli cli)
    {
        var details = new Option<bool>("--details", "-d") { Description = "List the files that would change" };
        var failIfOutdated = new Option<bool>("--fail-if-outdated") { Description = "Exit 7 when the install is not up to date (for scripts)" };
        var command = new Command("scan", "Show what a patch would download, reuse and change (the dry run of patch)");
        var options = new PlayerOptions(command);
        command.Add(details);
        command.Add(failIfOutdated);

        cli.SetAction(command, async (p, writer, ct) =>
        {
            var showDetails = p.GetValue(details);
            var result = await cli.Services.Player.ScanAsync(options.Request(p), p.GetValue(failIfOutdated), ct);
            return writer.Write("scan", result, (o, data) => HumanOutput.Scan(o, data, showDetails));
        });
        return command;
    }

    private static Command BuildVerifyCommand(Cli cli)
    {
        var command = new Command("verify", "Hash every file of an installation against a release (read-only; repair fixes)");
        var options = new PlayerOptions(command);

        cli.SetAction(command, async (p, writer, ct) =>
            writer.Write("verify", await cli.Services.Player.VerifyAsync(options.Request(p), ct), HumanOutput.Verify));
        return command;
    }

    #endregion

    #region UI: tui

    private static Command BuildTuiCommand(Cli cli)
    {
        var command = new Command("tui", "Open the terminal user interface on the workspace");

        cli.SetAction(command, async (p, _, ct) =>
        {
            if (p.GetValue(cli.Json)) throw new UsageException("The TUI has no --json output.");
            return await cli.Host.LaunchTui(cli.Services, p.GetValue(cli.Workspace), ct);
        });
        return command;
    }

    #endregion

    #region Shared

    private static string Required(string? value, string option) =>
        string.IsNullOrWhiteSpace(value) ? throw new UsageException($"Missing required option: {option}.") : value;

    /// <summary>A bad or missing argument found after parsing: exit 2, reported like a parse error.</summary>
    private sealed class UsageException(string message) : Exception(message);

    /// <summary>One command line's shared state: services, writers, host and the global options.</summary>
    private sealed class Cli(IOwnerServices services, Func<bool, ResultWriter> writers, Func<string, string?> getenv, CliHost host)
    {
        public const string JsonName = "--json";

        public IOwnerServices Services => services;

        public CliHost Host => host;

        public string? GetEnv(string name) => getenv(name);

        /// <summary>The run's writer.</summary>
        public ResultWriter Writer(bool json) => writers(json);

        public Option<string?> Workspace { get; } = new("--workspace", "-w")
        {
            Description = "Workspace folder (default: the current folder, or the nearest parent holding a workspace)",
            Recursive = true,
        };

        public Option<bool> Json { get; } = new(JsonName)
        {
            Description = "Write exactly one JSON result object to stdout (implies --non-interactive)",
            Recursive = true,
        };

        public Option<bool> NonInteractive { get; } = new("--non-interactive")
        {
            Description = "Never prompt; a missing input fails with exit 2 (implied by --json, redirected input or CI=true)",
            Recursive = true,
        };

        /// <summary>Prompts are allowed: a terminal, no <c>--json</c> or <c>--non-interactive</c>, and not <c>CI=true</c>.</summary>
        public bool Interactive(ParseResult p) =>
            host.IsTerminal && !p.GetValue(Json) && !p.GetValue(NonInteractive)
            && !string.Equals(getenv("CI"), "true", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// The backup password: <see cref="SigningKeyStore.PasswordEnvVar"/>, else asked for in a terminal. Never an
        /// option, which would end up in shell history.
        /// </summary>
        public string KeyPassword(ParseResult p, bool confirm, CancellationToken ct)
        {
            if (getenv(SigningKeyStore.PasswordEnvVar) is { Length: > 0 } fromEnvironment) return fromEnvironment;
            if (!Interactive(p))
                throw new UsageException($"No backup password: set {SigningKeyStore.PasswordEnvVar}, or run this in a terminal to be asked.");
            var password = host.PromptSecret("Backup password (not shown):", ct);
            if (confirm && host.PromptSecret("Repeat the password:", ct) != password)
                throw new UsageException("The passwords do not match.");
            return password;
        }

        /// <summary><c>--workspace</c>, else the current folder; the services walk up from it to the workspace.</summary>
        public string WorkspacePath(ParseResult p) => FullPath(p.GetValue(Workspace) ?? host.CurrentDirectory);

        public string FullPath(string path)
        {
            try
            {
                return Path.GetFullPath(path, host.CurrentDirectory);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                throw new UsageException($"Invalid path '{path}': {ex.Message}");
            }
        }

        /// <summary>
        /// Runs <paramref name="run"/> with the run's writer; every failure becomes one result, never a trace (the default
        /// exception handler is off). Usage error: 2. Cancelled by the user's token: 130. Any other cancellation (an HTTP
        /// timeout): 5 <c>network.timeout</c>. An invalid workspace config that escapes a service: 3
        /// <c>workspace.invalid</c>. Anything else: 1 <c>internal.unexpected</c>, message only; the stack trace goes to
        /// stderr only with <c>CHUNKFERRY_DEBUG=1</c>.
        /// </summary>
        public void SetAction(Command command, Func<ParseResult, ResultWriter, CancellationToken, Task<int>> run) =>
            command.SetAction(async (p, ct) =>
            {
                var writer = Writer(p.GetValue(Json));
                var name = CommandName(command);
                try
                {
                    return await run(p, writer, ct);
                }
                catch (UsageException ex)
                {
                    return Fail(writer, name, ExitCodes.Usage, "usage.invalid", ex.Message, $"run 'chunkferry {name} --help'");
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return Fail(writer, name, ExitCodes.Cancelled, "cancelled", "Cancelled.", null);
                }
                catch (OperationCanceledException ex)
                {
                    Debug(writer, ex);
                    return Fail(writer, name, ExitCodes.Network, "network.timeout", "A network operation timed out.",
                        "check the connection and run the command again");
                }
                catch (WorkspaceException ex)
                {
                    return Fail(writer, name, ExitCodes.NotConfigured, "workspace.invalid", ex.Message,
                        "fix chunkferry.workspace.json, or run 'chunkferry init'");
                }
                catch (Exception ex)
                {
                    Debug(writer, ex);
                    return Fail(writer, name, ExitCodes.Failure, "internal.unexpected", $"Unexpected error: {ex.Message}",
                        "set CHUNKFERRY_DEBUG=1 for the stack trace, and report it");
                }
            });

        private void Debug(ResultWriter writer, Exception ex)
        {
            if (getenv("CHUNKFERRY_DEBUG") == "1") writer.Diagnostic(ex.ToString());
        }

        /// <summary>The envelope's command: <c>chunkferry</c> for the root, <c>files set-strategy</c> for a subcommand.</summary>
        private static string CommandName(Command command) => command switch
        {
            RootCommand => RootName,
            _ when command.Parents.OfType<Command>().FirstOrDefault() is { } parent and not RootCommand => $"{parent.Name} {command.Name}",
            _ => command.Name,
        };

        private static int Fail(ResultWriter writer, string command, int exitCode, string code, string message, string? hint) =>
            writer.Write(command, ServiceResult<string>.Fail(exitCode, code, message, hint), static (_, _) => { });
    }

    #endregion
}
