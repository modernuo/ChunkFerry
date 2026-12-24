using System.Buffers.Binary;

namespace ChunkFerry.SDK.Release;

/// <summary>
/// Whether a file is a Unix program, judged from its first bytes: the publisher may run on Windows, where files have no
/// executable bit, and the same tree must give the same manifest on every OS.
/// </summary>
internal static class ExecutableDetector
{
    public const int HeadLength = 8;

    public static bool IsExecutable(ReadOnlySpan<byte> head)
    {
        if (head.StartsWith("#!/"u8) || head.StartsWith("#! /"u8)) return true;
        if (head.StartsWith("\u007fELF"u8)) return true;
        if (head.Length < HeadLength) return false;
        return BinaryPrimitives.ReadUInt32BigEndian(head) switch
        {
            // Mach-O, 32 and 64 bit, either byte order.
            0xFEEDFACE or 0xFEEDFACF or 0xCEFAEDFE or 0xCFFAEDFE => true,
            // Universal Mach-O shares its magic with Java classes: the next word is an architecture count (a handful)
            // there, and the class-file version (45 or more) here.
            0xCAFEBABE or 0xCAFEBABF => BinaryPrimitives.ReadUInt32BigEndian(head[4..]) is > 0 and < 45,
            _ => false,
        };
    }
}
