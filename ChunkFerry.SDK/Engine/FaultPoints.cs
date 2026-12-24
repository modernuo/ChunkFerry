namespace ChunkFerry.SDK.Engine;

/// <summary>
/// Test seam for crash testing: called at the named <see cref="FaultPoints"/>, always after the preceding durable
/// step has been flushed and never while a lock is held. A test throws from <see cref="At"/> at the k-th hit, which
/// in-process is equivalent to killing the process at that point.
/// </summary>
internal interface IPatchFaultHook
{
    void At(string point);
}

/// <summary>Names of the points at which <see cref="IPatchFaultHook.At"/> is called.</summary>
internal static class FaultPoints
{
    /// <summary>A local chunk was copied into a <c>.part</c> file (one hit per copied slot).</summary>
    public const string LocalCopied = "stage.local-copied";

    /// <summary>A fetched chunk was written to every placement (one hit per delivered chunk).</summary>
    public const string ChunkDelivered = "fetch.chunk-delivered";

    /// <summary>A checkpoint completed: dirty <c>.part</c> files flushed, slot records appended and flushed.</summary>
    public const string Checkpoint = "stage.checkpoint";

    public const string FileVerified = "verify.file";
    public const string JournalWritten = "journal.written";
    public const string Move = "commit.move";
    public const string Delete = "commit.delete";
    public const string StateSaved = "commit.state";
    public const string Cleanup = "commit.cleanup";
}
