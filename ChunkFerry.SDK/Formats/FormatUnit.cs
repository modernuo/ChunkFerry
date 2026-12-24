namespace ChunkFerry.SDK.Formats;

/// <summary>
/// A unit of a format file: a byte range that should be one chunk (or, when it is too large, be split on its own).
/// </summary>
/// <param name="Offset">Start of the unit in the file.</param>
/// <param name="Length">Length in bytes; must be positive.</param>
/// <param name="Splittable">
/// The stored bytes are uncompressed, so content-defined splitting keeps their unchanged parts. Only matters for a unit
/// longer than the chunking <c>MaxSize</c>; see <see cref="UnitTiler"/>.
/// </param>
public readonly record struct FormatUnit(long Offset, long Length, bool Splittable);
