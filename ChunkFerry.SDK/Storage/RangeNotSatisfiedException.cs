namespace ChunkFerry.SDK.Storage;

/// <summary>
/// A range request was not answered with exactly the requested bytes
/// (a 200 full-body response, a Content-Range mismatch, or a length mismatch).
/// </summary>
public sealed class RangeNotSatisfiedException : IOException
{
    public RangeNotSatisfiedException(string message) : base(message) { }
}
