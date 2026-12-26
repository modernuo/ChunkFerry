using System.Buffers.Binary;
using Microsoft.Win32.SafeHandles;

namespace ChunkFerry.CLI.Build;

/// <summary>
/// Recognises files that are compressed as one stream, from their structure only. Data that merely looks random is never
/// reported: files whose assets are compressed one by one look the same.
/// </summary>
internal static class CompressedStreamDetector
{
    private const int HeadSize = 512;
    private const int MaxUnityBlockInfo = 16 << 20;

    /// <summary>What the file is (for example <c>gzip</c>), or null when it is not certainly one compressed stream.</summary>
    /// <exception cref="IOException">The file cannot be read.</exception>
    public static string? Detect(string path)
    {
        using var file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var length = RandomAccess.GetLength(file);
        Span<byte> buffer = stackalloc byte[HeadSize];
        var head = buffer[..ReadUpTo(file, buffer, 0)];

        // FLG.FEXTRA is left out: block-based gzip variants such as BGZF use it for their block sizes.
        if (head.Length >= 10 && head[0] == 0x1F && head[1] == 0x8B && head[2] == 8 && (head[3] & 4) == 0) return "gzip";
        if (head.StartsWith((ReadOnlySpan<byte>)[0xFD, 0x37, 0x7A, 0x58, 0x5A, 0x00])) return "xz";
        if (head.StartsWith((ReadOnlySpan<byte>)[0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C])) return "7z";
        if (IsSingleZstdFrame(file, head, length)) return "zstd";
        if (head.StartsWith("UnityFS\0"u8) && IsUnityLzma(file, head, length)) return "Unity LZMA";
        return null;
    }

    private static int ReadUpTo(SafeFileHandle file, Span<byte> buffer, long offset)
    {
        var read = 0;
        while (read < buffer.Length && RandomAccess.Read(file, buffer[read..], offset + read) is var n and > 0) read += n;
        return read;
    }

    /// <summary>Whether one zstd frame covers the whole file: walks its block headers (RFC 8878), 3 bytes per block.</summary>
    private static bool IsSingleZstdFrame(SafeFileHandle file, ReadOnlySpan<byte> head, long length)
    {
        if (head.Length < 6 || BinaryPrimitives.ReadUInt32LittleEndian(head) != 0xFD2FB528) return false;
        var descriptor = head[4];
        var singleSegment = (descriptor & 0x20) != 0;
        var contentSize = (descriptor >> 6) switch { 0 => singleSegment ? 1 : 0, 1 => 2, 2 => 4, _ => 8 };
        var dictionaryId = (descriptor & 3) switch { 0 => 0, 1 => 1, 2 => 2, _ => 4 };
        long pos = 5 + (singleSegment ? 0 : 1) + dictionaryId + contentSize;
        Span<byte> header = stackalloc byte[3];
        while (true)
        {
            if (ReadUpTo(file, header, pos) != 3) return false;
            var block = header[0] | header[1] << 8 | header[2] << 16;
            var type = block >> 1 & 3;
            if (type == 3) return false;
            pos += 3 + (type == 1 ? 1 : block >> 3); // RLE blocks store one byte
            if ((block & 1) != 0) return pos + ((descriptor & 4) != 0 ? 4 : 0) == length;
        }
    }

    /// <summary>
    /// Whether a Unity asset bundle holds LZMA data. The bundle header only says how its block table is compressed; the
    /// table says how the data is.
    /// </summary>
    private static bool IsUnityLzma(SafeFileHandle file, ReadOnlySpan<byte> head, long length)
    {
        var pos = 8;
        if (head.Length < pos + 4) return false;
        var version = BinaryPrimitives.ReadUInt32BigEndian(head[pos..]);
        pos += 4;
        for (var i = 0; i < 2; i++) // two version strings
        {
            var end = head[pos..].IndexOf((byte)0);
            if (end < 0) return false;
            pos += end + 1;
        }
        if (head.Length < pos + 20) return false;
        var stored = BinaryPrimitives.ReadUInt32BigEndian(head[(pos + 8)..]);
        var size = BinaryPrimitives.ReadUInt32BigEndian(head[(pos + 12)..]);
        var flags = BinaryPrimitives.ReadUInt32BigEndian(head[(pos + 16)..]);
        pos += 20;
        if (stored is 0 or > MaxUnityBlockInfo || size is < 20 or > MaxUnityBlockInfo || stored > length) return false;

        var offset = (flags & 0x80) != 0 ? length - stored : version >= 7 ? (pos + 15) & ~15 : pos;
        var table = new byte[stored];
        if (ReadUpTo(file, table, offset) != table.Length) return false;
        switch (flags & 0x3F)
        {
            case 0: break;
            case 2 or 3:
                var raw = new byte[size];
                if (!TryDecodeLz4(table, raw)) return false;
                table = raw;
                break;
            default: return false; // an LZMA block table: how the data is stored cannot be told
        }

        // 16 bytes of hash, the block count, then per block: size, stored size (u32) and flags (u16), all big-endian.
        if (table.Length < 20) return false;
        var count = BinaryPrimitives.ReadUInt32BigEndian(table.AsSpan(16));
        if (count > (table.Length - 20) / 10) return false;
        for (var i = 0; i < count; i++)
            if ((BinaryPrimitives.ReadUInt16BigEndian(table.AsSpan(20 + i * 10 + 8)) & 0x3F) == 1) return true;
        return false;
    }

    /// <summary>Decodes one LZ4 block that must fill <paramref name="output"/> exactly; false on any malformed input.</summary>
    internal static bool TryDecodeLz4(ReadOnlySpan<byte> input, Span<byte> output)
    {
        int src = 0, dst = 0;
        while (src < input.Length)
        {
            var token = input[src++];
            if (!TryReadLength(input, ref src, token >> 4, output.Length, out var literals)) return false;
            if (literals > input.Length - src || literals > output.Length - dst) return false;
            input.Slice(src, literals).CopyTo(output[dst..]);
            src += literals;
            dst += literals;
            if (src == input.Length) return dst == output.Length; // the last sequence has literals only

            if (input.Length - src < 2) return false;
            var distance = input[src] | input[src + 1] << 8;
            src += 2;
            if (distance == 0 || distance > dst) return false;
            if (!TryReadLength(input, ref src, token & 15, output.Length, out var match)) return false;
            match += 4;
            if (match > output.Length - dst) return false;
            for (var end = dst + match; dst < end; dst++) output[dst] = output[dst - distance];
        }
        return false;
    }

    private static bool TryReadLength(ReadOnlySpan<byte> input, ref int src, int nibble, int max, out int length)
    {
        length = nibble;
        if (nibble != 15) return true;
        byte b;
        do
        {
            if (src >= input.Length || length > max) return false;
            b = input[src++];
            length += b;
        } while (b == 255);
        return true;
    }
}
