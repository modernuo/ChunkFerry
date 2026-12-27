# SDK integration guide

This guide is for launcher developers: how to add ChunkFerry to a launcher so that it brings a player's game folder
to the release its owner publishes. The owner's side (building, signing and publishing releases) is in the
[quickstart](quickstart.md).

A runnable version of everything here is [samples/MinimalLauncher](../samples/MinimalLauncher/README.md). Its patch
step is copied below unchanged (a test keeps the two identical).

## Install

```bash
dotnet add package ChunkFerry.SDK
```

That is all most games need. Only for Ultima Online files, add the format plugin for them:

```bash
dotnet add package ChunkFerry.Formats.Uop       # vanilla UO .uop containers
dotnet add package ChunkFerry.Formats.UoPack    # ModernUO client packs
```

- **`ChunkFerry.SDK`**: the client (`ChunkFerryClient`), the storage providers (`HttpStorageProvider`,
  `LocalStorageProvider`) and the plugin registry (`FormatRegistry`). It brings in `ChunkFerry.Common` (release
  manifest, hashing, signing primitives such as `TrustedKey`). This is all a launcher needs to patch correctly.
- **`ChunkFerry.Formats.Uop`**: the `uop-v1` format plugin (`UopFormat`) for vanilla UO `.uop` containers. Each
  entry's stored data is one unit, so an entry whose data did not change is copied from the player's own file even when the
  entries around it moved.
- **`ChunkFerry.Formats.UoPack`**: the `uopack-v1` format plugin (`UoPackFormat`) for ModernUO client packs. Each
  compressed frame (atlas pages, map regions) and each compressed record payload (gumps, fonts, cliloc, ...) is one
  unit, reused the same way.

Register the plugins the releases are built with (the launcher snippet of `chunkferry init --quickstart` has the right
ones). The plugins only change how much is downloaded, never what
is installed: a client without a plugin indexes those files as plain files, still produces byte-identical files, and
reports the warning `format-not-registered` once per missing format. It just downloads more.

## The patch flow

The whole update is three calls: open the channel, load its current release, patch the install folder to it. The code
below registers both UO plugins; for another game, leave out the `Formats` line and the `ChunkFerry.Formats.*` packages.

<!-- patch-flow: samples/MinimalLauncher/Program.cs -->
```csharp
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
```

What it does:

1. **Storage.** The channel URL is the channel root: `channel.json` and `versions/` sit directly under it (for example
   `https://patch.example.com/prod/`, not the bucket root). `HttpStorageProvider` serves http(s); `LocalStorageProvider`
   serves a local folder, which is handy for testing against `chunkferry init --quickstart` output.
2. **Options.** `TrustedKeys` with `RequireSignature = true` (the default) make a valid signature mandatory
   ([below](#trusted-keys-and-signatures)); `ExpectedChannelId` (recommended) names the channel this launcher is for,
   so a validly signed `channel.json` of another channel served at this URL is refused with
   `ChannelMismatchException`; `MinimumChannelSequence` (optional, [below](#installs-only-go-forward)) refuses an old
   `channel.json` on a new install; `Formats` registers the plugins (leave it out when you use none). Other options: `Retry` (a `RetryPolicy`, default 5
   attempts with exponential backoff and jitter, 30 s cap, used for the release load and for chunk downloads),
   `MaxConcurrency` (parallelism of indexing and local copies, default the processor count) and
   `MaxConcurrentRequests` (HTTP range requests in flight while downloading, default 6, at least 1; the constructor
   throws `ArgumentOutOfRangeException` otherwise).
3. **`GetUpdateAsync(installDir)`** reads `channel.json` at the channel root, checks its signature, and loads and verifies
   the release it names as current. When the channel has an update pack from the installed version, it downloads only the
   differences, and `PatchAsync` can use small patches; otherwise it loads the whole release, so it is always safe to call. The manifest's SHA-256 must equal the one `channel.json` names, so a different
   (even validly signed) manifest at that version is refused. It is `GetChannelAsync` (returns a `ChannelInfo` with
   `ChannelId`, `Sequence`, `CurrentVersion` and `CurrentManifestSha256`) followed by
   `GetChannelUpdateAsync(channel, installDir)`. Call those two yourself to show the version before updating, or
   `GetReleaseAsync(version)` to install a specific version into an empty folder. The returned `LoadedRelease` has the parsed manifest in
   `release.Manifest`, and `ChannelId` and `ChannelSequence` when it came from `channel.json` (null from
   `GetReleaseAsync`).
4. **`PatchAsync`** brings the folder to the release, creating it if it does not exist. Before touching any file it
   refuses, with `StaleChannelException`, a release from an older `channel.json` (lower `sequence`) of the channel
   the install was last updated from: an attacker or a stale cache replaying an old signed file cannot downgrade the
   install. The same sequence (re-patch, repair) and another channel are allowed. A release loaded by version is refused
   too, with `InstallFollowsChannelException`, unless it is the installed one: [installs only go
   forward](#installs-only-go-forward). It returns a `PatchResult`:
   `FilesCommitted`, `FilesDeleted`, `BytesDownloaded` (bytes received from the CDN), `BytesFromLocal` (bytes copied
   from files already on disk), `BytesResumed` (bytes an interrupted earlier run had already downloaded and
   verified), `Summary` (the executed plan), `Decisions` (per file), `Warnings` and `ElapsedTime`. Failures throw
   ([errors](#errors)).
5. **`Dispose`** the client when you are done; it disposes the storage provider too.

## Installs only go forward

An install records the channel it was last updated from and that `channel.json`'s `sequence`, which every change of the
channel raises. From then on, `PatchAsync`, `RepairAsync` and `ScanAsync` refuse:

- an older `channel.json` of that channel (`StaleChannelException`);
- a release loaded with `GetReleaseAsync(version)` (`InstallFollowsChannelException`), older or newer, because a version
  number does not say which release came first. The release that is installed is still accepted, so you can repair by
  version.

A launcher that updates with `GetUpdateAsync` never sees the second one. To get a specific version, use an empty folder.
An install that never used a channel accepts any version. `VerifyAsync` changes nothing, so it accepts any release.

A new install has no recorded sequence, so whoever controls the CDN could serve it an old `channel.json` that you
really signed. To stop that, compile a minimum into the launcher:

```csharp
ExpectedChannelId = "prod",
MinimumChannelSequence = 42, // the prod channel's sequence when this launcher was built
```

- A `channel.json` with a lower `sequence` is refused with `ChannelBelowMinimumException` before anything it names is used.
- Sequences are counted per channel, so `ExpectedChannelId` is required: without it, or with a value below 1, the
  constructor throws `ArgumentException`.
- To find the current value, open the live `channel.json` (for example `https://cdn.example.com/prod/channel.json`) and
  read `sequence`, or read `ChannelInfo.Sequence` from `GetChannelAsync`.
- Raise it when you build a new launcher, above all after a release with a security problem: use the `sequence` of the
  `channel.json` that replaced it. Never use a number the channel has not reached yet, or every update is refused.
- It is a check on `channel.json`, so `GetReleaseAsync(version)` does not use it.

**Game servers must check the client version themselves.** These rules protect against mistakes, launcher bugs and a
compromised CDN, not against the player. Players control their own PC: they can delete `.chunkferry/state.json`, switch
to another channel or copy old files back.

## Trusted keys and signatures

The shard owner signs every `manifest.json.zst` and `channel.json`. Your launcher ships the owner's public key and refuses
anything not signed by it, so a compromised CDN or bucket cannot push files to players.

- Ship the public key in the launcher (a constant, an embedded resource, a config file you install). Never download
  it from the CDN: whoever controls the CDN would then choose the key.
- `PatchClientOptions.ParseTrustedKeys` takes one string per key: the base64 key `chunkferry init --quickstart` and
  `chunkferry keygen` print, or a `PUBLIC KEY` PEM block. It throws `ArgumentException` for anything else.
- **`RequireSignature` defaults to `true`**; the sample also sets it explicitly. With `true`, an empty `TrustedKeys`
  (including default or `null` options) makes the `ChunkFerryClient` constructor throw `ArgumentException`
  (`ParamName` is `TrustedKeys`), so a launcher whose key configuration went missing fails closed instead of patching
  unverified.
- **`RequireSignature = false` skips verification entirely and is for development only**, for example patching from
  an unsigned local build. It is the only way to read an unsigned channel. With it, anyone who can write to the CDN
  (or intercept the connection) can replace game files on every player's machine. Never ship it.
- With signatures required, `PatchAsync`, `ScanAsync`, `RepairAsync` and `VerifyAsync` refuse a `LoadedRelease` that
  was not authenticated (built by hand, or loaded with a custom verifier that does not check signatures).
- **Key rotation**: a launcher trusts a list of keys, and a release can carry signatures from several keys. To
  rotate, ship launcher builds that trust both the old and the new key while the owner signs with both, then drop the
  old key in a later build. The full procedure is in [Signing and keys](signing-and-keys.md#5-key-rotation).

`GetVerifiedChannelBytesAsync` is the lower-level read behind `GetChannelAsync`: it returns the raw bytes of a small
signed file (normally `channel.json`, at most `MaxChannelFileBytes`) after checking its `.sig`. Use it only if you
need fields of `channel.json` that `ChannelInfo` does not expose. See [Signing and keys](signing-and-keys.md#sdk) for
the verifier hooks.

## Progress for a UI

`PatchAsync`, `ScanAsync` and `RepairAsync` take an `IProgress<PatchProgress>`; `VerifyAsync` takes an
`IProgress<VerifyProgress>`.

- `Phase`: `Recovering` (finishing an interrupted commit), `Indexing` (hashing local files; `BytesHashed` counts
  cache misses), `Planning`, `Staging` (copying reusable data from local files), `Downloading`, `Verifying`
  (hashing every staged file), `Committing`, `Complete`.
- `BytesComplete` of `BytesTotal` counts bytes staged so far, whether resumed, copied locally or downloaded;
  `OverallPercentage` is that ratio (0.0 to 1.0). `BytesDownloaded` is the compressed size downloaded so far,
  `BytesCopied` the bytes copied from local files, `BytesResumed` the bytes kept from an earlier
  run, and `LocalReusePercentage` the share of completed bytes that came from local copies.
- `FilesComplete`/`FilesTotal` and `CurrentFile` name the file being worked on where there is one.
- `PatchProgress` is a class with init-only properties: later versions may add properties, so read the ones you need
  by name.
- Reports are made synchronously on the SDK's worker threads, from more than one thread at a time (indexing and
  downloads run in parallel), and frequently. Keep the handler cheap and thread-safe. The sample's `ConsoleProgress`
  shows the thread-safe version for a console.
- In a GUI, create `new Progress<PatchProgress>(...)` on the UI thread so reports are posted to it, and throttle
  repaints. `Progress<T>` posts asynchronously, so reports can arrive after `PatchAsync` has returned or thrown:
  ignore them once the operation has completed (for example, check a flag your completion handler sets).
- During `Committing` nothing is reported until the commit is done.

## Download size before patching

`ScanAsync` computes exactly the plan `PatchAsync` would run and changes nothing (apart from finishing an interrupted
commit, see below), so a launcher can show "Update: 120 MB to download" and ask before starting. The install folder
must exist (`DirectoryNotFoundException` otherwise); for a first install, create the empty folder first.

The `ScanReport`:

| Field | Meaning |
|---|---|
| `IsUpToDate` | Nothing to update or delete. |
| `Summary.WireBytes` | Bytes the patch will download, on a fault-free run (no retries) with the host behaving as the storage provider declares. |
| `Summary.RequestCount` | HTTP range requests the patch will make. |
| `Summary.FilesToUpdate`, `FilesToDelete`, `FilesUpToDate`, `FilesSkipped` | File counts; skipped files are the player's (see [repair](#repair-verify-and-the-managed-set)). |
| `Summary.BytesFromLocal` | Bytes reused from local files instead of downloaded. |
| `Summary.BytesAlreadyStaged` | Bytes an interrupted run already downloaded and verified. |
| `Summary.StagingBytesRequired` | Sum of the sizes of the files to stage (an upper bound). |
| `FreeSpaceBytes`, `FreeSpaceRequiredBytes`, `HasEnoughFreeSpace` | Free space on the install volume now, what the patch needs at most (staging plus a 64 MiB margin), and whether it fits. |
| `Files` | The decision for every file of the release. |
| `RecoveredInterruptedCommit` | The scan finished an interrupted update's commit before planning. |
| `Warnings` | Non-fatal notes ([warnings](#warnings)). |

The patch itself checks disk space before downloading anything and throws `InsufficientDiskSpaceException`
(`Required`, `Available`) when it does not fit.

## Cancel and resume

Pass a `CancellationToken` and cancel it when the player clicks Cancel or closes the launcher.

- **Before the commit**, cancelling throws `OperationCanceledException`. The install folder is unchanged. Downloaded
  and verified data stays in `.chunkferry/staging/` inside the install.
- **Resume** is a re-run: call `PatchAsync` again with the same release and it keeps what was already downloaded and
  verified, downloading only the rest (`BytesResumed` says how much was kept). Staging progress is checkpointed
  every 16 MiB or 2 seconds of staged data and again when a cooperative cancel arrives, so a cancel keeps everything
  downloaded so far and a killed process or a power cut loses only about the last 16 MiB or 2 seconds. Staged data
  belongs to one release: if the channel moved to a newer release in the meantime, the next patch to it starts staging
  afresh (it still reuses the player's existing files).
- **Once the commit has started** (the journal `.chunkferry/journal.json` is written), cancellation is ignored.
  If the process dies, the next `PatchAsync`, `RepairAsync` or `ScanAsync` replays the journal first.
  `VerifyAsync` refuses an install with a pending journal (`PendingCommitException`).
- If a staged file disappears before installation and the target does not already match, the SDK clears
  the installed version and throws `PatchIncompleteException`. Other files may already have changed.
  Retry the patch or repair and wait for success before launching or switching launcher folders.
- Download failures that survive the retries throw `PatchDownloadException`; staging is kept, so "Retry" in your UI is
  simply another `PatchAsync`.
- Do not delete `.chunkferry/` while an update is pending.

## Repair, verify and the managed set

A release owns only its **managed set**: the files it lists, plus the rules the owner configured (see
[managed rules](cli-reference.md#managed-rules)). `PatchAsync` and `RepairAsync` never read, write or delete files
outside it, apart from the client's own `.chunkferry/` folder. With the `vanilla-uo` preset, for example, `*.cfg`,
`Desktop/**`, `Data/Profiles/**`, logs and screenshots are outside it; a ModernUO pack release manages exactly the
pack files and never touches overrides kept elsewhere. Player configuration and override files therefore survive
every patch and repair byte for byte.

Within the managed set, the owner can mark files as the player's: an existing `CreateOnly` file is never overwritten,
and an `UpdateIfNotModified` file the player edited is kept (`FileDecision.SkipLocallyModified`).
Both are checked again just before the update is applied, so an edit made during the download is kept too.

- **`VerifyAsync`** hashes every file of the release in full and returns a `VerifyResult`: `Passed`, `Allowed` (files
  the player may change and did), `Outdated` and `Failed` (missing or damaged), with `Success` when nothing is
  missing, damaged or outdated. It is read-only.
- **`RepairAsync`** re-hashes every managed file in full (the local hash cache is not trusted), downloads and replaces
  only the files that differ or are missing, and deletes files the release lists for deletion that are still
  present. Player files are kept unless `new RepairOptions { RestoreModified = true }`, which also overwrites edited
  `UpdateIfNotModified` files (existing `CreateOnly` files are always kept). The `RepairResult` lists `Repaired`,
  `Kept` and `Deleted` paths, `FilesVerified`, and the run itself in `Patch`. Unlike `PatchAsync`, it needs an
  existing folder.

A "Repair" button is `RepairAsync` against the current release; offer `RestoreModified` as an explicit "reset my
settings" choice. How owners choose what is managed is in the [quickstart](quickstart.md) and the
[CLI reference](cli-reference.md#managed-rules).

## Single and multi-range hosts

By default the client sends one byte range per HTTP request, which every CDN that supports range requests handles.
Some hosts also answer several ranges in one request (`multipart/byteranges`), which cuts the request count:

```csharp
var storage = new HttpStorageProvider(new Uri("https://patch.example.com/prod/"), supportsMultiRange: true);
```

Enable it only for a host you have tested. If the host answers a multi-range request with anything but the ranges
asked for, the client falls back to one range per request for the rest of the run and reports the warning
`multirange-unsupported`. Every range response must be `206 Partial Content` with a matching `Content-Range` and no
`Content-Encoding`; anything else is refused (see [server ignores ranges](troubleshooting.md#server-ignores-ranges)
and your [hosting guide](README.md#hosting)). To use your own `HttpClient`, pass it to
`new HttpStorageProvider(httpClient, supportsMultiRange)`: it must have `BaseAddress` set to the channel root and
must not decompress responses automatically.

## Timeouts and redirects

- **Idle timeout.** `HttpStorageProvider.IdleTimeout` (default 30 seconds) bounds the wait for response headers and
  for each read of a response body. A server that stops sending mid-download fails the request with an
  `OperationCanceledException` that is not from your token (a `TaskCanceledException` wrapping a `TimeoutException`),
  and the request is retried like any other timeout. A slow download that keeps delivering bytes is never cut off.
  Set it with `new HttpStorageProvider(uri) { IdleTimeout = TimeSpan.FromMinutes(1) }`;
  `Timeout.InfiniteTimeSpan` turns it off. Cancelling your own token still stops the operation at once.
- **Redirects.** Redirects are followed, up to five, when they keep the scheme or upgrade `http` to `https`, so a
  CDN may redirect to another host. A redirect from `https` to `http` is refused, as is a chain longer than five:
  the request fails with an `HttpRequestException` and is not retried. After a redirect, a range request must still
  be answered with `206` and the requested `Content-Range`. With your own `HttpClient`, its handler's redirect
  settings apply, but a response that arrived over `http` for an `https` channel is still refused.

## HTTP version

ChunkFerry downloads over HTTP/1.1, with one connection per parallel request. HTTP/2 puts all requests on one connection;
in our measurements it was never clearly faster, and often slower. To use it anyway, set the version on your own `HttpClient`:

```csharp
var http = new HttpClient
{
    BaseAddress = new Uri("https://patch.example.com/prod/"),
    Timeout = TimeSpan.FromMinutes(30),
    DefaultRequestVersion = HttpVersion.Version20,
    DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
};
using var client = new ChunkFerryClient(new HttpStorageProvider(http), options);
```

With `RequestVersionOrLower`, a host without HTTP/2 is used over HTTP/1.1.

## Private buckets, auth headers and proxies

The default constructor sends anonymous requests. For a private bucket, an authenticating CDN or a proxy, build your
own `HttpClient` and pass it to `new HttpStorageProvider(httpClient, supportsMultiRange)`. A `DelegatingHandler` adds
the credential to every request:

```csharp
sealed class BearerTokenHandler(string token) : DelegatingHandler(new SocketsHttpHandler
{
    AutomaticDecompression = DecompressionMethods.None,      // range responses must stay raw bytes
    Proxy = new WebProxy("http://proxy.example.com:8080"),   // only if the player needs a proxy
})
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return base.SendAsync(request, ct);
    }
}

var http = new HttpClient(new BearerTokenHandler(token)) { BaseAddress = new Uri("https://patch.example.com/prod/") };
using var client = new ChunkFerryClient(new HttpStorageProvider(http), options);
```

For signed URLs, do the same but rewrite `request.RequestUri` in the handler to append the signature query string,
signing each request's own path. `HttpClientHandler.Proxy` works the same way if you use `HttpClientHandler` instead
of `SocketsHttpHandler`.

- **The base URL stays fixed.** `BaseAddress` is the channel root and must not carry a query string: the SDK builds
  every request from it and refuses a path that resolves outside it. Rewrite only the query (or headers) in the
  handler, never the host or path.
- **Redirects follow your handler's rules** (see [Timeouts and redirects](#timeouts-and-redirects)); a response that
  arrived over `http` for an `https` channel is still refused. A token-protected host that redirects to another host
  may fail if your handler does not resend the credential. The final response must still be `206 Partial Content` with a matching `Content-Range`.
- **You own the client.** Disposing the ChunkFerry client disposes the storage provider, but not an `HttpClient` you
  passed in. Set its `Timeout` (the default constructor uses 30 minutes) and a `User-Agent` yourself.
- **Keep tokens short-lived and per player.** Anything shipped inside a launcher can be extracted. Signature checks
  protect the files players install whoever serves them; auth only limits who can download.

## Where to install

The install folder must be writable by the player's account without elevation: ChunkFerry stages downloads in
`.chunkferry/staging/` inside it and replaces files by renaming them into place (same volume, so the switch is atomic),
and keeps its lock, journal, state and hash cache in `.chunkferry/`. Use a per-user location such as
`%LOCALAPPDATA%\YourShard` on Windows or `~/.local/share/yourshard` on Linux, not `Program Files`. The disk-space
check applies to that volume.

Do not run the launcher as administrator (or root) on a folder that other users can write to. They could swap files or folders
while an update is applied, and have the launcher write somewhere else with its rights.

## Updating the launcher itself

`PatchAsync` cannot replace the running launcher, so the launcher needs its own update step. Run it first, before the game
update, at every start. Whatever you use must check the update independently of the bucket; read
[Protect the launcher](signing-and-keys.md#6-protect-the-launcher) before choosing.

ChunkFerry does not recommend a particular tool for this yet. Two ways to do it:

**An installer or updater tool** installs and updates the launcher in its own app folder (for example
`%LOCALAPPDATA%\YourShardLauncher`) from its own release feed. Find out what the tool checks before it applies an update: a
checksum from that same feed is not enough. If it checks nothing more, check the code signature yourself first, or
host the feed on a separate account.

**A ChunkFerry channel for the launcher** needs no other tool. Sign it with a separate launcher key:

1. Create a workspace whose source folder is the launcher, with its own key and the channel id `launcher`:
   `chunkferry init launcher-ws --quickstart --source ./launcher --target dir:./cdn --channel launcher`. Back up its key and
   keep it offline.
2. Compile the launcher's public key into the launcher, next to the game's.
3. Update with [`LauncherUpdate.cs`](../samples/MinimalLauncher/LauncherUpdate.cs) from the sample. A running program
   cannot be replaced on Windows, so two folders take turns: `UpdateAsync` installs into the one that is not running and
   returns it, and the launcher starts the program there and exits.
4. Point the player's shortcut at a small program that calls `GetCurrentFolderAsync` and starts the launcher in that
   folder. That program is not updated this way, so keep it minimal.

Either way, keep the launcher and the game in separate folders. Never point ChunkFerry's install folder at the
launcher's app folder of another tool: each replaces files in its folder and would undo the other's changes.

### When the game needs a newer launcher

A later ChunkFerry may add features that older launchers cannot read. A release that uses one says so, and an older launcher gets
`ClientTooOldException` before it downloads any game file. Ship the new launcher first, on a channel older launchers can
still read, and use the new features for the game after that. To check without an exception:

```csharp
var channel = await client.GetChannelAsync();
if (!channel.IsSupported) { /* update the launcher, then try again */ }
```

### When an update fails

A failed or refused update must not stop people playing. `GetInstalledAsync` reads the installed version without the
network; offer Play when it returns one whose `HasPendingCommit` is false:

```csharp
var installed = await client.GetInstalledAsync(installDir);
var canPlay = installed is { HasPendingCommit: false };
```

`HasPendingCommit` means a crash left an update half-applied, so the files may be a mix of two versions until the
next patch or repair finishes it. After an `InstallLockedException` another update is running, so wait instead. The sample's
`GetPlayableVersionAsync` does this. If you link to a download page, compile its address into the launcher.

## Threading and the install lock

- The client operations are asynchronous: await them, and do not block the UI thread on them.
- Every operation on an install (`PatchAsync`, `ScanAsync`, `RepairAsync`, `VerifyAsync`) takes an exclusive lock,
  `.chunkferry/lock`. A second operation on the same install, from this launcher, another launcher instance or the
  `chunkferry` CLI, fails at once with `InstallLockedException` and touches nothing; it does not wait. Run one operation
  per install at a time, and show "another launcher is updating this folder" when it happens.
- The OS releases the lock if the holder dies. On Linux and macOS the lock is advisory, it is disabled by
  `DOTNET_SYSTEM_IO_DISABLEFILELOCKING=1`, and it is unreliable on network filesystems.
- On Windows, files open in another program (usually the running game) make the patch fail with
  `InstallFilesInUseException` before anything changes. The check opens each file exclusively (`FileShare.None`),
  so it only detects other programs on Windows; on Linux and macOS an open file does not block the commit. Patch
  before starting the game either way.

## Warnings

Non-fatal problems come back in `PatchResult.Warnings` and `ScanReport.Warnings` as `PatchWarning` (`Path`,
`Message`, `Code`). None of them means the install is wrong. The stable codes (`PatchWarningCodes`, plus the fetcher's
code):

| Code | Meaning |
|---|---|
| `format-not-registered` | The release uses a format plugin this client has not registered; those files were indexed as plain files (more download, same result). Once per format, with an empty `Path`. |
| `format-plugin-failed` | A plugin failed on the local file in `Path`; it was indexed as a plain file. |
| `no-base-hash` | An `UpdateIfNotModified` file differs and there is no base hash to tell whether the player edited it, so it was kept. |
| `dropped-file-kept` | The release no longer has this file, but the player edited it, so it was kept. |
| `changed-during-update` | The player created or edited this `CreateOnly` or `UpdateIfNotModified` file while the update ran, or before the next run finished an interrupted one, so it was kept. |
| `delete-target-is-directory` | A delete entry names a directory; directories are never deleted. |
| `link-in-path` | A pending move or delete runs through a symlink or junction, so it was skipped. |
| `multirange-unsupported` | Multi-range was enabled but the host did not honour it; single ranges were used. |

Warnings without a code carry a message and usually a `Path`: for example `.chunkferry/chunkcache.bin` or
`.chunkferry/state.json` when the hash cache or install state could not be read or saved and was rebuilt. Log them.

## Errors

Every failure throws. The table maps each exception to what a launcher should tell the player, and to the exit code
the `chunkferry` CLI (and the sample) uses for it, so scripts can treat a launcher and the CLI alike. The CLI's codes
are listed in the [CLI reference](cli-reference.md#exit-codes).

The exceptions have no common ChunkFerry base class: each derives from the closest .NET type (`IOException`,
`InvalidOperationException`, `FormatException` and so on), so catch the specific types below and treat anything
else as a generic failure.

| Exception | What to show | CLI exit |
|---|---|---|
| `OperationCanceledException` from your token | Cancelled; "Update" resumes. | 130 |
| `OperationCanceledException` not from your token | The server did not answer in time (HTTP timeout after retries); retry. | 5 |
| `PatchDownloadException` (`UndeliveredChunks`) | Download failed after retries; "Retry" resumes. | 5 |
| `HttpRequestException` (not 404), `RangeNotSatisfiedException` | Network or CDN error after retries; retry. A `RangeNotSatisfiedException` that persists is a host problem for the shard owner. | 5 |
| `HttpRequestException` with 404, `FileNotFoundException` | The channel or release was not found: the launcher's channel URL is wrong, or the release is not uploaded. | 1 |
| `ManifestSignatureException` (`Reason`: `Missing`, `Malformed`, `NoTrustedSignature`, `Invalid`; `SignedPath`) | Update rejected: not signed by the shard's key. Do not offer to continue. | 4 |
| `ChannelMismatchException` (`ExpectedChannelId`, `ChannelId`) | Update rejected: the URL serves another channel's `channel.json`. A launcher misconfiguration or a tampered CDN; do not offer to continue. | 4 (`channel.mismatch`) |
| `StaleChannelException` (`ChannelId`, `Sequence`, `InstalledSequence`) | Update rejected: `channel.json` is older than the one this install already used (a replay or a stale CDN cache). Nothing was changed; retry later. | 4 (`channel.replayed`) |
| `InstallFollowsChannelException` (`ChannelId`, `Version`) | A launcher bug: it loaded a release by version for an install that follows a channel. Nothing was changed. Update with `GetUpdateAsync`, or use an empty folder for a specific version. | 4 (`channel.versionRefused`) |
| `ChannelBelowMinimumException` (`ChannelId`, `Sequence`, `MinimumSequence`) | Update rejected: `channel.json` is older than the launcher's `MinimumChannelSequence` (a replay, a stale CDN cache, or a minimum set too high). Nothing was changed; retry later. | none: the CLI has no such option (the sample exits with 4) |
| `ManifestVerificationException` (base of the five above) | Update rejected: the release failed verification, or its manifest is not the one `channel.json` names. | 4 |
| `ClientTooOldException` (`Version`, `MissingFeatures`) | This update needs a newer launcher: update the launcher first. The release is not damaged, nothing was changed, and the installed game still works. | 1 (`client.tooOld`) |
| `InvalidReleaseException`, `UnsafeManifestPathException` | Update rejected: the release or `channel.json` is malformed. Nothing was changed. | 4 |
| `PatchVerificationException` (`Path`), `ChunkIntegrityException` | Update rejected: downloaded data does not match the signed release (the release on the CDN may be damaged). Nothing was committed. | 4 |
| `InstallLockedException` | Another launcher or the CLI is using this folder; close it and try again. | 1 |
| `InstallFilesInUseException` (`Paths`) | Close the game; nothing was changed and the download is kept. | 1 |
| `PatchIncompleteException` (`Paths`) | Some files could not be installed. Retry before launching. | 1 |
| `InsufficientDiskSpaceException` (`Required`, `Available`) | Not enough disk space; nothing was downloaded. | 1 |
| `PendingCommitException` | An interrupted update could not be finished (a file is in use); close the game and run again. | 1 |
| `InstallPathConflictException` | A file or folder in the install blocks a path of the release; remove or rename it. | 1 |
| `UnsafeInstallPathException` | A symlink or junction sits where ChunkFerry writes (for example `.chunkferry` or a file in it); show the message. Nothing was changed. | 1 |
| `UnsafeCommitJournalException` | A pending journal deletes a path outside the managed files, so it is not applied; show the message. Nothing was changed. | 1 |
| `DirectoryNotFoundException` | `ScanAsync`, `RepairAsync` or `VerifyAsync` on a folder that does not exist: offer an install instead. | 1 |
| `ArgumentException` from `ParseTrustedKeys` (bad key), or from the `ChunkFerryClient` constructor with `ParamName` `TrustedKeys` (`RequireSignature`, the default, with no key) | A launcher configuration bug: no valid trusted key. Do not patch. | 3, as the CLI's `trust.keyInvalid` (the sample maps both cases to 3) |

Anything else (I/O errors, access denied) is exit 1: show the message. The sample's `DescribeFailure` in
[Program.cs](../samples/MinimalLauncher/Program.cs) is a working mapping; a test checks it against the CLI's. One
difference: the CLI reports a 403 on `channel.json` as "no channel.json" (exit 1), while a launcher that calls
`GetCurrentReleaseAsync` sees the plain `HttpRequestException` (exit 5).

## Client reference

| Method | Purpose |
|---|---|
| `GetChannelAsync` | Read and verify `channel.json`; returns `ChannelInfo` (`ChannelId`, `Sequence`, `CurrentVersion`, `CurrentManifestSha256`). Checks `ExpectedChannelId` and `MinimumChannelSequence`. |
| `GetUpdateAsync` | `GetChannelAsync`, then `GetChannelUpdateAsync`. Use this one to update an install. |
| `GetChannelUpdateAsync` | As `GetChannelReleaseAsync`, but from the installed release and an update pack when possible. Reads the install, changes nothing. |
| `GetCurrentReleaseAsync` | `GetChannelAsync`, then `GetChannelReleaseAsync`. |
| `GetChannelReleaseAsync` | Load and verify the release a `ChannelInfo` names; its manifest must have the SHA-256 `channel.json` names. Pass a `ChannelInfo` from this client's `GetChannelAsync`: one that was not verified with this client's trusted keys is refused with `ManifestSignatureException`, and `ExpectedChannelId` and `MinimumChannelSequence` are checked again. |
| `GetReleaseAsync` | Load and verify a given version from `versions/{version}/` (no channel). For an empty folder, an install that never used a channel, or the version that is installed ([why](#installs-only-go-forward)). |
| `GetInstalledAsync` | What an install was last patched or repaired to (`InstalledRelease`: `Version`, `ChannelId`, `ChannelSequence`, `InstalledAtUtc`, `HasPendingCommit`), or null when nothing is installed or the state is unreadable. Read-only, no lock. |
| `GetVerifiedChannelBytesAsync` | Raw bytes of a small signed file, signature checked. |
| `PatchAsync` | Bring an install to a release. |
| `ScanAsync` | What a patch would do and download, without doing it. |
| `RepairAsync` | Re-hash every managed file and restore the ones that differ. |
| `VerifyAsync` | Hash every file and report, read-only. |
| `Dispose` | Release the client and its storage provider. |
