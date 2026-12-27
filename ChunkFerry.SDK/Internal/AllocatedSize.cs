using System.Runtime.InteropServices;

namespace ChunkFerry.SDK.Internal;

/// <summary>How much of a file's length is really allocated on the disk: less than its length when it is sparse or compressed.</summary>
internal static partial class AllocatedSize
{
    /// <summary>At most the file's length; the length itself where the OS does not say (macOS, or the call failed).</summary>
    public static long Get(FileInfo file)
    {
        var length = file.Length;
        try
        {
            if (OperatingSystem.IsWindows())
            {
                var low = GetCompressedFileSize(file.FullName, out var high);
                if (low == uint.MaxValue && Marshal.GetLastPInvokeError() != 0) return length;
                return Math.Min(length, ((long)high << 32) | low);
            }
            if (OperatingSystem.IsLinux()
                && StatX(AtFdCwd, file.FullName, 0, StatxBlocks, out var stat) == 0 && (stat.Mask & StatxBlocks) != 0)
                return (long)Math.Min((ulong)length, stat.Blocks * 512);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { }
        return length;
    }

    private const int AtFdCwd = -100;
    private const uint StatxBlocks = 0x400;

    // struct statx has the same layout on every Linux architecture, unlike struct stat.
    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct StatxResult
    {
        [FieldOffset(0)] public uint Mask;
        [FieldOffset(48)] public ulong Blocks;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "GetCompressedFileSizeW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial uint GetCompressedFileSize(string path, out uint high);

    [LibraryImport("libc", EntryPoint = "statx", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int StatX(int directory, string path, int flags, uint mask, out StatxResult result);
}
