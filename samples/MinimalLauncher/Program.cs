using System.Net;
using ChunkFerry.Common.Manifest;
using ChunkFerry.Common.Release;
using ChunkFerry.Common.Signing;
using ChunkFerry.Common.Storage;
using ChunkFerry.Formats.UoPack;
using ChunkFerry.Formats.Uop;
using ChunkFerry.SDK.Client;
using ChunkFerry.SDK.Engine;
using ChunkFerry.SDK.Formats;
using ChunkFerry.SDK.Install;
using ChunkFerry.SDK.Storage;

namespace MinimalLauncher;

/// <summary>
/// The patch step of a shard launcher: read the signed channel, load the signed release, bring the install folder to
/// it. Exit codes match the <c>chunkferry</c> CLI, so scripts treat both alike.
/// </summary>
public static class Program
{
    public const int Success = 0, Failure = 1, Usage = 2, NotConfigured = 3, VerificationFailed = 4, Network = 5, Cancelled = 130;

    /// <summary>Your own website, never an address read from the CDN.</summary>
    public const string OfficialDownloadPage = "https://www.example.com/download";

    public static async Task<int> Main(string[] args)
    {
        using var cts = new CancellationTokenSource();
        // The first Ctrl+C cancels the update; a second one ends the process at once.
        ConsoleCancelEventHandler onCancel = (_, e) =>
        {
            if (cts.IsCancellationRequested) return;
            e.Cancel = true;
            cts.Cancel();
        };
        Console.CancelKeyPress += onCancel;
        try
        {
            return await RunAsync(args, Console.Out, cts.Token);
        }
        finally
        {
            Console.CancelKeyPress -= onCancel;
        }
    }

    public static async Task<int> RunAsync(string[] args, TextWriter output, CancellationToken ct = default)
    {
        var positional = new List<string>();
        var multiRange = false;
        string? channelId = null;
        var badOption = false;
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == "--multi-range") multiRange = true;
            else if (args[i] == "--channel-id" && i + 1 < args.Length) channelId = args[++i];
            else if (args[i].StartsWith("--", StringComparison.Ordinal)) badOption = true;
            else positional.Add(args[i]);
        }
        if (badOption || positional.Count != 3)
        {
            output.WriteLine("usage: MinimalLauncher <channelUrlOrPath> <installDir> <publicKeyBase64> [--channel-id <id>] [--multi-range]");
            return Usage;
        }
        var (channelUrl, installDir, publicKey) = (positional[0], positional[1], positional[2]);

        TrustedKey[] trustedKeys;
        try
        {
            // The base64 public key `chunkferry quickstart` prints (a PUBLIC KEY PEM block works too).
            trustedKeys = PatchClientOptions.ParseTrustedKeys([publicKey]);
        }
        catch (ArgumentException ex)
        {
            output.WriteLine($"bad public key: {ex.Message}");
            return NotConfigured;
        }

        try
        {
            await UpdateAsync(channelUrl, installDir, trustedKeys, channelId, multiRange, output, ct);
            return Success;
        }
        catch (Exception ex)
        {
            var (code, message) = DescribeFailure(ex, ct);
            output.WriteLine(message);
            // An update that fails or is refused must not stop people playing. If it did, whoever controls the CDN could
            // break updates to make players reinstall, and a first download is the one step no built-in key protects.
            if (ex is not InstallLockedException && await GetPlayableVersionAsync(installDir, trustedKeys) is { } version)
                output.WriteLine($"You can still play: version {version} is installed.");
            if (code == VerificationFailed)
                output.WriteLine($"If this keeps happening, get help or a new launcher only from {OfficialDownloadPage}");
            return code;
        }
    }

    /// <summary>
    /// The installed version when the game can be started without an update; null when nothing is installed or a crash
    /// left an update half-applied (the files may then be a mix of two versions).
    /// </summary>
    public static async Task<string?> GetPlayableVersionAsync(string installDir, IReadOnlyList<TrustedKey> trustedKeys)
    {
        // Reads only the install folder, so it works offline. A launcher that keeps its client can use that one.
        using var client = new ChunkFerryClient(new LocalStorageProvider(installDir), new PatchClientOptions { TrustedKeys = trustedKeys });
        return await client.GetInstalledAsync(installDir) is { HasPendingCommit: false } installed ? installed.Version : null;
    }

    // docs:begin patch-flow
    /// <summary>
    /// Brings <paramref name="installDir"/> to the channel's current release. <paramref name="trustedKeys"/> come from
    /// <see cref="PatchClientOptions.ParseTrustedKeys"/> of your public key, and <paramref name="channelId"/> is the
    /// channel the URL serves (for example <c>prod</c>); failures throw (see DescribeFailure).
    /// </summary>
    public static async Task UpdateAsync(string channelUrl, string installDir, IReadOnlyList<TrustedKey> trustedKeys,
        string? channelId, bool multiRange, TextWriter output, CancellationToken ct)
    {
        // The channel root: an http(s) URL in production; a folder (or file:// URI) for local testing.
        IStorageProvider storage = Uri.TryCreate(channelUrl, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https"
            ? new HttpStorageProvider(uri, supportsMultiRange: multiRange)
            : new LocalStorageProvider(uri is { IsFile: true } ? uri.LocalPath : channelUrl);

        var options = new PatchClientOptions
        {
            // An unsigned, untrusted or tampered release is refused. Several keys are allowed (key rotation).
            TrustedKeys = trustedKeys,
            // Fail closed: with an empty key list the constructor throws instead of patching without verification.
            RequireSignature = true,
            // A validly signed channel.json of another channel (same key) served at this URL is refused.
            ExpectedChannelId = channelId,
            Formats = FormatRegistry.Empty.Add(new UopFormat()).Add(new UoPackFormat()),
        };
        using var client = new ChunkFerryClient(storage, options); // the client disposes the storage

        // Reads channel.json at the channel root (signature checked), then loads and verifies its current release.
        // PatchAsync refuses an older channel.json than the one this install was last updated from (a replay).
        var release = await client.GetUpdateAsync(installDir, ct);
        var result = await client.PatchAsync(installDir, release, new ConsoleProgress(output), ct);

        var version = release.Manifest.Version;
        output.WriteLine(result.FilesCommitted == 0 && result.FilesDeleted == 0
            ? $"Already up to date ({version})."
            : $"Updated to {version}: {result.FilesCommitted} files, {result.BytesDownloaded} bytes downloaded, " +
              $"{result.BytesFromLocal} bytes reused, {result.BytesResumed} bytes resumed.");
    }

    /// <summary>
    /// Prints a line when the phase, whole percentage or file count changes. It runs on the reporting thread; a GUI
    /// launcher would use <c>new Progress&lt;PatchProgress&gt;(...)</c> created on the UI thread instead.
    /// </summary>
    private sealed class ConsoleProgress(TextWriter output) : IProgress<PatchProgress>
    {
        private readonly Lock _gate = new();
        private string? _last;

        public void Report(PatchProgress p)
        {
            var line = $"{p.Phase} {p.OverallPercentage:P0} (files {p.FilesComplete}/{p.FilesTotal})";
            lock (_gate)
            {
                if (line == _last) return;
                _last = line;
                output.WriteLine(line);
            }
        }
    }
    // docs:end patch-flow

    /// <summary>
    /// The exit code and message for a failed update, mapped the way the <c>chunkferry</c> CLI maps the same exceptions
    /// (PlayerToolsService.MapFailure).
    /// </summary>
    public static (int ExitCode, string Message) DescribeFailure(Exception ex, CancellationToken ct) => ex switch
    {
        // Ctrl+C. A cancel before the commit leaves the install as it was; the next run reuses what was downloaded
        // up to the last checkpoint. Once the commit has started it is completed (here or by the next run).
        OperationCanceledException when ct.IsCancellationRequested =>
            (Cancelled, "cancelled: run again to resume."),
        // RequireSignature = true with no trusted key: the launcher is misconfigured (exit 3, as the CLI
        // exits for an invalid trusted key, trust.keyInvalid).
        ArgumentException { ParamName: nameof(PatchClientOptions.TrustedKeys) } =>
            (NotConfigured, $"no trusted public key is configured: {ex.Message}"),
        InstallLockedException =>
            (Failure, "another launcher or the chunkferry CLI is using this install; close it and try again."),
        PatchVerificationException or ChunkIntegrityException =>
            (VerificationFailed, $"update rejected: downloaded data does not match the release: {ex.Message}"),
        PatchDownloadException =>
            (Network, $"download failed: {ex.Message} Run again to resume."),
        // channel.json is for another channel or too old, or the release was loaded by version on a channel's install.
        ChannelMismatchException or StaleChannelException or ChannelBelowMinimumException or InstallFollowsChannelException =>
            (VerificationFailed, $"update rejected: {ex.Message}"),
        // channel.json or manifest.json.zst is unsigned, signed by a key you do not trust, or tampered with.
        ManifestSignatureException s =>
            (VerificationFailed, $"update rejected: signature ({s.Reason}): {s.Message}"),
        // The release is fine, but made for a newer ChunkFerry than this launcher has. Update the launcher (LauncherUpdate.cs).
        ClientTooOldException =>
            (Failure, $"this update needs a newer launcher: {ex.Message} Update the launcher, then run it again."),
        // A release (or channel.json) that fails its own checks. Nothing was changed.
        ManifestVerificationException or InvalidReleaseException or UnsafeManifestPathException =>
            (VerificationFailed, $"update rejected: invalid release: {ex.Message}"),
        HttpRequestException { StatusCode: HttpStatusCode.NotFound } or FileNotFoundException =>
            (Failure, $"not found: {ex.Message} Check the channel URL."),
        // After retries. An OperationCanceledException that is not Ctrl+C is an HTTP timeout.
        HttpRequestException or RangeNotSatisfiedException or OperationCanceledException =>
            (Network, $"download failed: {ex.Message} Run again to resume."),
        // Files in use, disk full, a path conflict, an interrupted commit that could not be finished, ...
        _ => (Failure, $"update failed: {ex.Message}"),
    };
}
