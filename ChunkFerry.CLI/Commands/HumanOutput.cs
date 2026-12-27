using ChunkFerry.CLI.Services;
using ChunkFerry.CLI.Workspace;
using ChunkFerry.Common.Manifest;
using ChunkFerry.Common.Release;
using ChunkFerry.SDK.Client;
using ChunkFerry.SDK.Planning;
using static ChunkFerry.CLI.Services.PlayerToolsService;

namespace ChunkFerry.CLI.Commands;

/// <summary>
/// The human (non-<c>--json</c>) rendering of each command's result <c>data</c>. Plain text only: <see
/// cref="Services.Output.ResultWriter"/> passes it to stdout with control characters removed; warnings and errors are its own.
/// </summary>
internal static class HumanOutput
{
    /// <summary>How many changed files <c>scan --details</c> lists.</summary>
    private const int DetailRows = 50;

    #region Workspace

    public static void Init(TextWriter output, InitResult result)
    {
        if (result.AlreadyExisted)
        {
            output.WriteLine($"A workspace already exists at {result.WorkspacePath}; it was not overwritten.");
            if (result.Updated) output.WriteLine("Updated its configuration.");
            return;
        }

        output.WriteLine($"Workspace initialized at {result.WorkspacePath}");
        output.WriteLine($"  Channels: {string.Join(", ", result.Channels)} (default: {result.Channel})");
        output.WriteLine($"  Config:   {Path.Combine(result.WorkspacePath, WorkspaceManager.WorkspaceConfigFileName)}");
        output.WriteLine();
        output.WriteLine("Next steps:");
        var step = 1;
        if (!result.StorageConfigured)
            output.WriteLine($"  {step++}. chunkferry init --endpoint <url> --bucket <name> --public-url <url> to configure storage");
        output.WriteLine($"  {step}. chunkferry build --channel {result.Channel} --version 1.0.0 --source <folder> to create your first build");
    }

    public static void Status(TextWriter output, StatusResult status)
    {
        if (status.Workspace is { } workspace)
        {
            output.WriteLine($"{workspace.ProjectName} ({workspace.ProjectId})");
            output.WriteLine($"Workspace: {workspace.Path}");
            output.WriteLine();
        }

        foreach (var channel in status.Channels)
        {
            output.WriteLine($"{channel.DisplayName} ({channel.Id}){(channel.IsDefault ? " [default]" : "")}");
            output.WriteLine(channel.CurrentVersion is null
                ? "  No published version"
                : $"  Live: {channel.CurrentVersion}{(channel.PublishedAt is { } at ? $" (published {at:g})" : "")}");
            if (channel.ManifestUrl is not null) output.WriteLine($"  URL:  {channel.ManifestUrl}");
            foreach (var pending in channel.Pending)
            {
                output.WriteLine(pending.Kind == "build"
                    ? $"  Building: {pending.Version} (since {pending.Since:g})"
                    : $"  Pending publish: {pending.Version} (built {pending.Since:g})");
            }
            output.WriteLine();
        }

        if (status.Versions is { } versions)
        {
            output.WriteLine("Versions:");
            if (versions.Count == 0) output.WriteLine("  (none built)");
            foreach (var v in versions)
            {
                var chunks = v.UniqueChunks is { } n ? $"{n} chunks" : "-";
                var stored = v.StoredBytes is { } bytes ? FormatBytes(bytes) : "-";
                output.WriteLine(
                    $"  {v.Channel,-8} {v.Version,-20} {v.Status,-10} built {v.BuiltAt:g}  {v.FileCount} files  {FormatBytes(v.TotalSize)}  {chunks}  stored {stored}");
            }
            output.WriteLine();
        }

        if (status.Files is { } files)
        {
            output.WriteLine($"Files in {files.Channel}/{files.Version}:");
            foreach (var file in files.Entries.OrderBy(f => f.Path, StringComparer.Ordinal))
            {
                output.WriteLine($"  {file.Path}  {FormatBytes(file.Size)}  {file.Strategy}{(file.IsOverride ? "*" : "")}");
            }
            output.WriteLine($"  {files.Entries.Count} files, {FormatBytes(files.Entries.Sum(f => f.Size))} total");
            output.WriteLine();
        }

        if (status.ManifestInfo is { } info)
        {
            output.WriteLine($"Release manifest (v2): {info.Source}");
            output.WriteLine($"  Version:       {info.Version}");
            output.WriteLine($"  Build date:    {info.BuildDate:yyyy-MM-dd HH:mm:ss} UTC");
            output.WriteLine($"  Chunking:      {info.ChunkingAlgorithm}");
            output.WriteLine($"  Files:         {info.Files} ({FormatBytes(info.TotalSize)})");
            output.WriteLine($"  Unique chunks: {info.UniqueChunks:N0}");
            output.WriteLine($"  Bundles:       {info.Bundles} ({FormatBytes(info.StoredBytes)} stored)");
            output.WriteLine(info.Signed
                ? $"  Signed:        yes, key {string.Join(", ", info.KeyIds)} (not verified)"
                : "  Signed:        no");
        }
    }

    public static void Quickstart(TextWriter output, QuickstartResult r)
    {
        output.WriteLine($"Published {r.Channel}/{r.Version} from the workspace at {r.WorkspacePath}.");
        if (r.BuildReused) output.WriteLine("  (the build from an earlier run was reused)");
        output.WriteLine($"  Channel URL: {r.ChannelUrl}");
        output.WriteLine($"  Signing key: {r.KeyPath} ({r.KeyId}{(r.KeyReused ? ", reused" : ", new")})");
        output.WriteLine($"  Public key:  {r.PublicKeyBase64}");
        output.WriteLine();
        output.WriteLine("Launcher configuration:");
        output.WriteLine(r.LauncherSnippet);
    }

    #endregion

    #region Release

    public static void Build(TextWriter output, BuildResult r)
    {
        if (r.DryRun)
        {
            output.WriteLine("Dry run - no files were created");
            output.WriteLine($"  Channel:   {r.Channel}");
            output.WriteLine($"  Version:   {r.Version}");
            output.WriteLine($"  Input:     {r.InputPath}");
            output.WriteLine($"  Output:    {r.VersionPath}");
            output.WriteLine($"  Algorithm: {r.Algorithm}");
            WriteComparison(output, r.Comparison);
            return;
        }

        output.WriteLine($"Built {r.Channel}/{r.Version} (staged) in {r.DurationSeconds:F1}s");
        WriteComparison(output, r.Comparison);
        output.WriteLine($"  Files:          {r.Files}");
        output.WriteLine($"  Managed:        {(r.ManagedMode == ManagedMode.Exact ? "exact (the listed files)" : $"rules ({r.ManagedRules})")}");
        if (r.DeleteEntries > 0) output.WriteLine($"  Delete entries: {r.DeleteEntries}");
        output.WriteLine($"  Total size:     {FormatBytes(r.RawBytes)}");
        output.WriteLine($"  Unique chunks:  {r.UniqueChunks:N0}");
        output.WriteLine($"  After dedup:    {FormatBytes(r.UniqueRawBytes)}{SavingsSuffix(r.RawBytes, r.UniqueRawBytes)}");
        output.WriteLine($"  Stored (zstd):  {FormatBytes(r.StoredBytes)} in {r.Bundles} bundle(s)");
        output.WriteLine($"  Signature:      {(r.Signed ? $"signed ({string.Join(", ", r.KeyIds)})" : "unsigned")}");
        output.WriteLine(r.PreviousRelease is { } previous
            ? $"Delete entries computed against {previous}."
            : "Note: no earlier version with build metadata and no --base: no delete entries were computed.");
        output.WriteLine($"Next: chunkferry publish --channel {r.Channel} --version {r.Version}");
    }

    public static void Publish(TextWriter output, PublishResult result)
    {
        output.WriteLine($"Published {result.Channel}/{result.Version}: {result.UploadedObjects} uploaded ({FormatBytes(result.UploadedBytes)}), " +
                         (result.CopiedObjects > 0 ? $"{result.CopiedObjects} copied on the remote, " : "") + $"{result.SkippedObjects} already there.");
        output.WriteLine(result.Signed ? $"Signed by: {string.Join(", ", result.KeyIds)}" : "Unsigned release.");
        if (result.UpdatePacks.Count > 0)
            output.WriteLine($"Update packs: {result.UpdatePacks.Count} (newest earlier version first: {string.Join(", ", result.UpdatePacks.Select(FormatBytes))})");
        if (result.ManifestUrl is not null) output.WriteLine($"Manifest:     {result.ManifestUrl}");
        if (result.ChannelJsonUpdated)
        {
            output.WriteLine($"channel.json: {result.ChannelJsonUrl}");
            output.WriteLine("Players now receive this version.");
        }
        else
        {
            output.WriteLine("channel.json was not changed (--skip-channel-json): publish again without it to make this version live.");
        }
    }

    public static void Promote(TextWriter output, PromoteResult result)
    {
        output.WriteLine($"Promoted {result.SourceChannel}/{result.SourceVersion} -> {result.Channel}/{result.NewVersion} (staged).");
        output.WriteLine($"Next: chunkferry publish --channel {result.Channel} --version {result.NewVersion}");
    }

    public static void Republish(TextWriter output, RepublishResult result)
    {
        if (result.Publish is not { } publish)
        {
            output.WriteLine($"Dry run - {result.Channel}/{result.SourceVersion} would be published again as {result.Version}, replacing {result.ReplacedVersion}.");
            return;
        }
        output.WriteLine($"{result.Channel}/{result.Version} has the files of {result.SourceVersion} and replaces {result.ReplacedVersion}.");
        Publish(output, publish);
    }

    private static void WriteComparison(TextWriter output, BuildComparison? c)
    {
        if (c is not null)
            output.WriteLine($"  Base {c.BaseChannel}/{c.BaseVersion}: {c.New} new, {c.Modified} modified, {c.Deleted} deleted, {c.Unchanged} unchanged");
    }

    private static string SavingsSuffix(long before, long after) =>
        before > 0 && after < before ? $" ({100.0 * (before - after) / before:F0}% saved)" : "";

    #endregion

    #region Keys

    public static void Keygen(TextWriter output, KeygenResult key)
    {
        output.WriteLine($"keyId:       {key.KeyId}");
        output.WriteLine($"private key: {key.PrivatePath} ({(key.DpapiProtected ? "DPAPI-protected, this Windows user only" : "plaintext PEM")})");
        output.WriteLine($"public key:  {key.PublicPemPath}");
        output.WriteLine("Never commit or upload the private key. Give clients the public key.");
    }

    public static void KeyExport(TextWriter output, KeyBackupResult backup)
    {
        output.WriteLine($"Backed up key {backup.KeyId} to {backup.BackupPath}");
        output.WriteLine("Keep the file and its password in different places; without the password the backup is useless.");
        output.WriteLine("Restore it on any PC with: chunkferry key import <file>");
    }

    public static void Sign(TextWriter output, SignResult result)
    {
        var ids = string.Join(", ", result.KeyIds);
        foreach (var sig in result.Signed) output.WriteLine($"{sig}  (signed with {ids})");
    }

    #endregion

    #region Player tools

    public static void Patch(TextWriter output, PatchOutcome o)
    {
        WriteTrust(output, o.TrustedKeyIds);
        output.WriteLine(o.Message);
        output.WriteLine($"Version:         {o.Version}");
        output.WriteLine($"Files updated:   {o.FilesCommitted}");
        output.WriteLine($"Files deleted:   {o.FilesDeleted}");
        output.WriteLine($"Downloaded:      {FormatBytes(o.BytesDownloaded)} in {o.RequestCount} request(s)");
        output.WriteLine($"Reused locally:  {FormatBytes(o.BytesFromLocal)}");
        output.WriteLine($"Resumed:         {FormatBytes(o.BytesResumed)}");
        output.WriteLine($"Elapsed:         {TimeSpan.FromSeconds(o.ElapsedSeconds):hh\\:mm\\:ss}");
    }

    public static void Repair(TextWriter output, RepairOutcome o)
    {
        var patch = o.Patch;
        WriteTrust(output, patch.TrustedKeyIds);
        output.WriteLine($"Verified {o.FilesVerified} managed files against {patch.Version}.");
        WriteList(output, $"Repaired {o.Repaired.Count}", o.Repaired.Select(p => (p, (string?)null)));
        WriteList(output, $"Kept {o.Kept.Count} player-modified", o.Kept.Select(k => (k.Path, (string?)KeptReason(k.Decision))));
        WriteList(output, $"Deleted {o.Deleted.Count}", o.Deleted.Select(p => (p, (string?)null)));
        var requests = patch.RequestCount;
        output.WriteLine($"Downloaded {FormatBytes(patch.BytesDownloaded)} in {requests} request{(requests == 1 ? "" : "s")}; " +
            $"reused {FormatBytes(patch.BytesFromLocal)} locally.");

        if (!o.RestoreModified && o.Kept.Any(k => k.Decision == FileDecision.SkipLocallyModified))
            output.WriteLine("Run with --restore-modified to overwrite the player-modified files as well.");

        output.WriteLine(o.Repaired.Count == 0 && o.Deleted.Count == 0
            ? "Installation verified: nothing needed repair."
            : "Installation repaired.");
    }

    public static void Analyze(TextWriter output, AnalyzeResult a)
    {
        output.WriteLine($"{a.Files} files, {FormatBytes(a.Size)}");
        if (a.EstimatedDownload is { } download)
            output.WriteLine($"Estimated update: {FormatBytes(download)} without update packs ({a.ChangedFiles} files changed, {a.AddedFiles} added)");
        if (a.TopFiles.Count == 0)
        {
            output.WriteLine(a.OldFolder is null ? "No file is compressed as one stream. Pass the old version too, to see what an update costs."
                : "Nothing to download.");
            return;
        }

        output.WriteLine();
        output.WriteLine($"  {"Download",10}  {"Size",10}  {"New",5}  File");
        foreach (var f in a.TopFiles)
            output.WriteLine($"  {(f.Download is { } d ? FormatBytes(d) : "-"),10}  {FormatBytes(f.Size),10}  " +
                             $"{(f.NewShare is { } s ? $"{Math.Round(s * 100)}%" : "-"),5}  {f.Path}{(f.Cause is null ? "" : $"  <- {f.Cause}")}");
    }

    public static void Scan(TextWriter output, ScanOutcome s, bool showDetails)
    {
        WriteTrust(output, s.TrustedKeyIds);
        if (s.RecoveredInterruptedCommit)
            output.WriteLine("An interrupted update was completed before scanning.");
        output.WriteLine($"Scan against {s.Version}:");
        output.WriteLine($"  Up to date:  {s.FilesUpToDate}");
        output.WriteLine($"  To update:   {s.FilesToUpdate}");
        output.WriteLine($"  To delete:   {s.FilesToDelete}");
        if (s.FilesSkipped > 0) output.WriteLine($"  Skipped (create-only or locally modified): {s.FilesSkipped}");

        if (showDetails && s.Changes.Count > 0)
        {
            output.WriteLine("Files:");
            foreach (var c in s.Changes.Take(DetailRows))
                output.WriteLine($"  {ScanAction(c.Decision),-28} {FormatBytes(c.Size),10}  {c.Path}");
            if (s.Changes.Count > DetailRows)
                output.WriteLine($"  ... and {s.Changes.Count - DetailRows} more files");
        }

        if (s.UpToDate)
        {
            output.WriteLine("Installation is up to date.");
            return;
        }

        output.WriteLine(
            $"Update required: download about {FormatBytes(s.WireBytes)} in {s.RequestCount} request(s), " +
            $"reuse {FormatBytes(s.BytesFromLocal)} locally, resume {FormatBytes(s.BytesAlreadyStaged)}, " +
            $"needs {FormatBytes(s.StagingBytesRequired)} free ({FormatBytes(s.FreeSpaceBytes)} available).");
        if (s.FilesToUpdate > 0)
        {
            var enough = s.FreeSpaceBytes >= s.FreeSpaceRequiredBytes ? "" : " NOT ENOUGH FREE SPACE.";
            // FreeSpaceRequiredBytes is the staging bytes plus the SDK's preflight margin.
            var margin = s.FreeSpaceRequiredBytes - s.StagingBytesRequired;
            output.WriteLine($"Free space required, including the {FormatBytes(margin)} margin: " +
                $"{FormatBytes(s.FreeSpaceRequiredBytes)}.{enough}");
        }
        output.WriteLine("Estimates assume no network faults, retries or multi-range fallback. Run 'chunkferry patch' to apply the update.");
    }

    public static void Verify(TextWriter output, VerifyOutcome o)
    {
        WriteTrust(output, o.TrustedKeyIds);
        foreach (var f in o.Allowed)
            output.WriteLine($"Modified (allowed): {f.Path} ({f.Strategy})");
        foreach (var f in o.Outdated)
            output.WriteLine($"OUTDATED  {f.Path}  (not updated to {o.Version}; expected {Short(f.ExpectedHash)}, found {Short(f.LocalHash)})");
        foreach (var f in o.Mismatched)
        {
            output.WriteLine(f.Status == FileStatusType.Missing
                ? $"MISSING   {f.Path}"
                : $"MISMATCH  {f.Path}  (expected {Short(f.ExpectedHash)}, found {Short(f.LocalHash)})");
        }

        if (o.Outdated.Count == 0 && o.Mismatched.Count == 0)
        {
            output.WriteLine(o.Allowed.Count == 0
                ? $"All {o.Checked} files match {o.Version}."
                : $"{o.Passed} files match {o.Version}; {o.Allowed.Count} modified (allowed).");
            return;
        }

        var missing = o.Mismatched.Count(f => f.Status == FileStatusType.Missing);
        output.WriteLine($"Verification found issues: {o.Passed} matched, {o.Allowed.Count} modified (allowed), " +
            $"{o.Outdated.Count} outdated, {missing} missing, {o.Mismatched.Count - missing} mismatched.");
    }

    /// <summary>
    /// Human-mode player progress: phase changes and notices only (the service reports up to once per percent, which
    /// would flood a terminal with lines).
    /// </summary>
    public static IProgress<OwnerEvent> PhaseProgress(IProgress<OwnerEvent> target) => new PhaseFilter(target);

    /// <summary>The trust line every player command prints first.</summary>
    private static void WriteTrust(TextWriter output, IReadOnlyList<string> trustedKeyIds)
    {
        if (trustedKeyIds.Count > 0)
            output.WriteLine($"Signature verified against trusted key(s) {string.Join(", ", trustedKeyIds)}");
    }

    private static string ScanAction(FileDecision decision) => decision switch
    {
        FileDecision.Stage => "update",
        FileDecision.Delete => "delete",
        FileDecision.SkipCreateOnly => "skip (create-only)",
        FileDecision.SkipLocallyModified => "skip (locally modified)",
        _ => decision.ToString(),
    };

    private static string KeptReason(FileDecision decision) => decision switch
    {
        FileDecision.SkipCreateOnly => "CreateOnly: the player's copy is never replaced",
        FileDecision.SkipLocallyModified => "UpdateIfNotModified: modified by the player",
        _ => "kept",
    };

    private static void WriteList(TextWriter output, string heading, IEnumerable<(string Path, string? Reason)> items)
    {
        var list = items.ToList();
        output.WriteLine(list.Count == 0 ? $"{heading}." : $"{heading}:");
        foreach (var (path, reason) in list)
            output.WriteLine(reason is null ? $"  {path}" : $"  {path} ({reason})");
    }

    private static string Short(string? hash) => hash is null ? "nothing" : hash.Length > 8 ? hash[..8] + "..." : hash;

    private sealed class PhaseFilter(IProgress<OwnerEvent> target) : IProgress<OwnerEvent>
    {
        private readonly Lock _lock = new();
        private string? _phase;

        public void Report(OwnerEvent value)
        {
            if (value is OwnerProgress p)
            {
                lock (_lock)
                {
                    if (p.Phase == _phase) return;
                    _phase = p.Phase;
                }
                target.Report(p with { Item = null });
                return;
            }
            target.Report(value);
        }
    }

    #endregion

    #region Maintenance

    public static void FileStrategy(TextWriter output, FileStrategyResult r)
    {
        output.WriteLine($"{r.Channel}/{r.Version}: {r.Changed.Count} file(s) matching {r.Pattern} changed.");
        foreach (var change in r.Changed)
            output.WriteLine($"  {change.Path}  {change.Previous} -> {change.Strategy}");
    }

    public static void ManagedRules(TextWriter output, ManagedRulesResult r)
    {
        var verb = r.Include ? "Managed" : "Excluded";
        output.WriteLine(r.Changed
            ? $"{verb}: {r.Pattern} (applies from the next build)."
            : $"No change: {r.Pattern} was already {(r.Include ? "included" : "excluded")}.");
        output.WriteLine($"Mode: {r.Mode}{(r.Preset is null ? "" : $", preset {r.Preset}")}");
        foreach (var rule in r.Rules)
            output.WriteLine($"  {rule.Kind,-8} {rule.Pattern}{(rule.Strategy is { } s ? $"  ({s})" : "")}");
        foreach (var exclude in r.Exclude)
            output.WriteLine($"  exclude  {exclude}");
    }

    public static void VersionsCleanup(TextWriter output, VersionsCleanupResult r)
    {
        var verb = r.DryRun ? "Would delete" : "Deleted";
        if (r.Deleted.Count == 0)
            output.WriteLine($"{r.Channel}: nothing to delete (keeping the {r.Keep} most recent).");
        else
            output.WriteLine($"{r.Channel}: {verb} {r.Deleted.Count} local version(s), {FormatBytes(r.BytesFreed)} (remote objects untouched).");
        foreach (var v in r.Deleted)
            output.WriteLine($"  {v.Version,-20} {v.Status?.ToString() ?? "unknown",-10} {FormatBytes(v.Bytes)}");
        foreach (var v in r.Protected)
            output.WriteLine($"  kept {v.Version} ({v.Status?.ToString() ?? "locked"})");
    }

    public static void CredentialsCleared(TextWriter output, CredentialsClearResult r) =>
        output.WriteLine(r.Deleted ? $"Deleted the stored credentials ({r.Store})." : $"No stored credentials ({r.Store}).");

    #endregion
}
