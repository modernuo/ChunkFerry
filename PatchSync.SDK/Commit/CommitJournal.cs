using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using PatchSync.Common.Manifest;
using PatchSync.Common.Release;
using PatchSync.SDK.Install;
using PatchSync.SDK.Internal;

namespace PatchSync.SDK.Commit;

/// <summary>One commit move: a verified staged file (<c>.patchsync/staging/f{index:D6}.part</c>) onto its target path.</summary>
/// <param name="From">Install-relative staged file, always <c>.patchsync/staging/fNNNNNN.part</c>.</param>
/// <param name="To">Manifest path of the target file.</param>
/// <param name="Sha256">The file's SHA-256 (hex), as verified before the journal was written.</param>
internal sealed record JournalMove(string From, string To, string Sha256);

/// <summary>
/// The commit journal (<c>.patchsync/journal.json</c>): everything needed to finish a commit after a crash.
/// Once it exists the commit always runs to completion (<see cref="JournalReplayer"/>).
/// </summary>
/// <param name="Managed">
/// The release's managed set. Replay refuses a <c>rules</c> journal that deletes a path outside it and outside the
/// previous install's managed files. Absent (older journals) = <c>exact</c>, whose scope is the listed paths.
/// </param>
internal sealed record CommitJournal(
    int Schema,
    string Version,
    string ManifestSha256,
    IReadOnlyList<JournalMove> Moves,
    IReadOnlyList<string> Deletes,
    InstallState State,
    ManagedSet? Managed = null)
{
    public const int CurrentSchema = 1;
}

/// <summary>Reads and writes <c>.patchsync/journal.json</c>. The file is untrusted on read.</summary>
internal static partial class CommitJournalStore
{
    /// <summary>Upper bound on the journal file; a larger file is treated as corrupt without being read.</summary>
    internal const long MaxJournalBytes = 64L * 1024 * 1024;

    /// <summary>
    /// Writes the journal atomically: tmp file, <c>Flush(true)</c>, then <see cref="File.Move(string, string, bool)"/>
    /// over <c>journal.json</c> and a directory fsync on POSIX. Once this returns, the commit is decided and replay will
    /// finish it.
    /// </summary>
    /// <remarks>
    /// Precondition (the caller guarantees it): every staged file named by a move has passed its whole-file SHA-256
    /// check and its <c>.part</c> handles are closed. The journal is validated first, exactly as <see cref="TryRead"/>
    /// would, so an invalid journal never reaches the disk.
    /// </remarks>
    /// <exception cref="ArgumentException">The journal is invalid (unsafe path, duplicate target, bad schema, ...).</exception>
    public static async Task WriteAsync(string installRoot, CommitJournal journal, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(journal);
        if (!TryValidate(installRoot, journal, out _, out var problem))
            throw new ArgumentException($"Invalid commit journal: {problem}.", nameof(journal));

        Directory.CreateDirectory(InstallLayout.StateDir(installRoot));
        var path = InstallLayout.JournalPath(installRoot);
        var tmp = path + ".tmp";
        await using (var stream = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 4096, true))
        {
            await JsonSerializer.SerializeAsync(stream, journal, CommitJournalJsonContext.Default.CommitJournal, ct)
                .ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
            stream.Flush(true);
        }
        ct.ThrowIfCancellationRequested();
        File.Move(tmp, path, overwrite: true);
        DirectorySync.Flush(InstallLayout.StateDir(installRoot));
    }

    /// <summary>
    /// Reads and validates the journal. Returns <see langword="null"/> with a <see langword="null"/> warning when there is
    /// no journal (a leftover <c>journal.json.tmp</c> is ignored: the write never completed). Returns
    /// <see langword="null"/> with a warning when the content is oversized, unparsable or invalid in any entry: such a
    /// journal must be discarded as a whole, never partially applied. A returned journal has every path validated
    /// and contained in <paramref name="installRoot"/>, and its state's <see cref="InstallState.OriginalHashes"/> is
    /// case-insensitive. I/O errors (permissions, sharing) propagate: a journal that cannot be read is not corrupt.
    /// </summary>
    public static CommitJournal? TryRead(string installRoot, out string? warning)
    {
        warning = null;
        var path = InstallLayout.JournalPath(installRoot);
        if (!File.Exists(path)) return null;

        CommitJournal? journal;
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            if (stream.Length > MaxJournalBytes)
            {
                warning = $"Discarding oversized commit journal ({stream.Length} bytes).";
                return null;
            }

            try
            {
                journal = JsonSerializer.Deserialize(stream, CommitJournalJsonContext.Default.CommitJournal);
            }
            catch (JsonException ex)
            {
                warning = $"Discarding corrupt commit journal: {ex.Message}";
                return null;
            }
        }

        if (journal is null)
        {
            warning = "Discarding empty commit journal.";
            return null;
        }
        if (!TryValidate(installRoot, journal, out var normalized, out var problem))
        {
            warning = $"Discarding invalid commit journal: {problem}.";
            return null;
        }
        return normalized;
    }

    /// <summary>
    /// Validates every entry of an (untrusted) journal: schema, non-null fields, <c>From</c> matching
    /// <c>.patchsync/staging/fNNNNNN.part</c>, every <c>To</c>/<c>Delete</c> valid per <see cref="ManifestPath"/> and
    /// resolving inside the root, no duplicate source or target, no target also deleted, a 64-hex SHA-256, and a
    /// valid state. <paramref name="normalized"/> carries the state with a case-insensitive hash dictionary.
    /// </summary>
    internal static bool TryValidate(string installRoot, CommitJournal journal, out CommitJournal normalized, out string? problem)
    {
        normalized = journal;
        problem = null;
        try
        {
            if (journal.Schema != CommitJournal.CurrentSchema) return Fail($"unknown schema {journal.Schema}", out problem);
            if (journal.Version is null || journal.ManifestSha256 is null || journal.Moves is null ||
                journal.Deletes is null || journal.State is null)
                return Fail("missing field", out problem);

            var sources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var move in journal.Moves)
            {
                if (move is null || move.From is null || move.To is null || move.Sha256 is null)
                    return Fail("null move entry", out problem);
                if (!StagedPartPattern().IsMatch(move.From))
                    return Fail($"move source '{move.From}' is not a staged file", out problem);
                if (!IsContainedManifestPath(installRoot, move.To, out var reason))
                    return Fail($"unsafe move target '{move.To}': {reason}", out problem);
                if (!Sha256Pattern().IsMatch(move.Sha256))
                    return Fail($"bad SHA-256 for '{move.To}'", out problem);
                if (!sources.Add(move.From)) return Fail($"duplicate move source '{move.From}'", out problem);
                if (!targets.Add(move.To)) return Fail($"duplicate move target '{move.To}'", out problem);
            }

            var deletes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var delete in journal.Deletes)
            {
                if (!IsContainedManifestPath(installRoot, delete, out var reason))
                    return Fail($"unsafe delete '{delete}': {reason}", out problem);
                if (targets.Contains(delete)) return Fail($"'{delete}' is both moved and deleted", out problem);
                if (!deletes.Add(delete)) return Fail($"duplicate delete '{delete}'", out problem);
            }

            if (journal.Managed is not null)
            {
                try { ManagedScope.Create(journal.Managed, []); }
                catch (InvalidReleaseException ex) { return Fail($"invalid managed set: {ex.Message}", out problem); }
            }

            if (!InstallState.TryNormalize(journal.State, out var state, out var stateProblem))
                return Fail($"state with {stateProblem}", out problem);

            normalized = journal with { State = state };
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NullReferenceException or InvalidOperationException)
        {
            return Fail($"malformed content: {ex.Message}", out problem);
        }

        static bool Fail(string message, out string? problem)
        {
            problem = message;
            return false;
        }
    }

    /// <summary>Full path of a validated staged-file source (<c>.patchsync/staging/fNNNNNN.part</c>).</summary>
    internal static string ResolveStaged(string installRoot, string from) =>
        Path.Combine(InstallLayout.StagingDir(Path.GetFullPath(installRoot)), Path.GetFileName(from));

    private static bool IsContainedManifestPath(string installRoot, string? path, out string? reason)
    {
        if (!ManifestPath.IsValid(path, out reason)) return false;
        try
        {
            ManifestPath.Resolve(installRoot, path!);
            return true;
        }
        catch (UnsafeManifestPathException ex)
        {
            reason = ex.Message;
            return false;
        }
    }

    // [0-9] and \z, not \d and $: \d matches any Unicode digit and $ also matches before a trailing newline.
    [GeneratedRegex(@"^\.patchsync/staging/f[0-9]{6}\.part\z", RegexOptions.CultureInvariant)]
    private static partial Regex StagedPartPattern();

    [GeneratedRegex(@"^[0-9a-fA-F]{64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Sha256Pattern();
}

[JsonSourceGenerationOptions(RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(CommitJournal))]
internal sealed partial class CommitJournalJsonContext : JsonSerializerContext;
