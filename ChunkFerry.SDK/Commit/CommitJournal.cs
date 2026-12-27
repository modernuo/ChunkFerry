using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using ChunkFerry.Common.Manifest;
using ChunkFerry.Common.Release;
using ChunkFerry.SDK.Install;
using ChunkFerry.SDK.Internal;

namespace ChunkFerry.SDK.Commit;

/// <param name="From">Install-relative staged file, always <c>.chunkferry/staging/fNNNNNN.part</c>.</param>
/// <param name="Sha256">Hex SHA-256, verified before the journal was written.</param>
/// <param name="Replaces">Only for a file the player may edit: the hex SHA-256 of the file on disk when the journal was
/// written, or <see cref="Absent"/>. Recovery keeps a file that is neither this nor the new one. Older clients ignore it.</param>
internal sealed record JournalMove(string From, string To, string Sha256,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Replaces = null)
{
    public const string Absent = "absent";
}

/// <summary>
/// <c>.chunkferry/journal.json</c>: everything needed to finish a commit after a crash. Once it exists the commit
/// always runs to completion.
/// </summary>
/// <param name="OldNames">Installed files the release lists in another letter case or Unicode form. Deleted after the
/// moves, where the disk holds both spellings. Null when there are none; older clients ignore it.</param>
internal sealed record CommitJournal(
    int Schema,
    string Version,
    string ManifestSha256,
    IReadOnlyList<JournalMove> Moves,
    IReadOnlyList<string> Deletes,
    InstallState State,
    ManagedSet Managed,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? OldNames = null)
{
    public const int CurrentSchema = 1;
}

/// <summary>Reads and writes <c>.chunkferry/journal.json</c>. The file is untrusted on read.</summary>
internal static partial class CommitJournalStore
{
    // A larger file is treated as corrupt without being read. The journal repeats each path and hash of the manifest a few
    // times, so its limit is well above the manifest's 64 MiB: a journal this client wrote is never refused.
    internal const long MaxJournalBytes = 512L * 1024 * 1024;

    /// <summary>
    /// Writes the journal atomically (tmp, fsync, rename, directory fsync). Once this returns the commit is decided.
    /// </summary>
    /// <remarks>
    /// The caller guarantees every staged file has passed its SHA-256 check and its handles are closed. The journal is
    /// validated as <see cref="TryRead"/> would, so an invalid one never reaches the disk.
    /// </remarks>
    /// <exception cref="ArgumentException">The journal is invalid.</exception>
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
    /// Reads and validates the journal. Returns null with no warning when there is none, and null with a warning when it
    /// is oversized, unparsable or invalid: such a journal is discarded whole, never partially applied.
    /// </summary>
    /// <remarks>I/O errors propagate: a journal that cannot be read is not corrupt.</remarks>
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

    /// <summary>Validates every entry of an untrusted journal; every path must resolve inside the root.</summary>
    /// <param name="normalized">The journal with a case-insensitive hash dictionary in its state.</param>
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
                if (move.Replaces is { } replaces && replaces != JournalMove.Absent && !Sha256Pattern().IsMatch(replaces))
                    return Fail($"bad replaced SHA-256 for '{move.To}'", out problem);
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

            foreach (var old in journal.OldNames ?? [])
            {
                if (!IsContainedManifestPath(installRoot, old, out var reason))
                    return Fail($"unsafe old name '{old}': {reason}", out problem);
            }

            if (journal.Managed is null) return Fail("no managed set", out problem);
            try { ManagedScope.Create(journal.Managed, []); }
            catch (InvalidReleaseException ex) { return Fail($"invalid managed set: {ex.Message}", out problem); }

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
    [GeneratedRegex(@"^\.chunkferry/staging/f[0-9]{6}\.part\z", RegexOptions.CultureInvariant)]
    private static partial Regex StagedPartPattern();

    [GeneratedRegex(@"^[0-9a-fA-F]{64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Sha256Pattern();
}

[JsonSourceGenerationOptions(RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(CommitJournal))]
internal sealed partial class CommitJournalJsonContext : JsonSerializerContext;
