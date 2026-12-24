using System.Security.Cryptography;

namespace ChunkFerry.Common.Signing;

internal static class PemBlocks
{
    /// <summary>Finds the first PEM block with <paramref name="label"/> and returns its decoded bytes.</summary>
    public static bool TryDecode(ReadOnlySpan<char> pem, string label, out byte[] der)
    {
        while (PemEncoding.TryFind(pem, out var fields))
        {
            if (pem[fields.Label].SequenceEqual(label))
            {
                der = new byte[fields.DecodedDataLength];
                if (Convert.TryFromBase64Chars(pem[fields.Base64Data], der, out var written) && written == der.Length)
                    return true;
                CryptographicOperations.ZeroMemory(der);
                break;
            }

            pem = pem[fields.Location.End..];
        }

        der = [];
        return false;
    }

    /// <summary>Counts the PEM blocks with <paramref name="label"/>.</summary>
    public static int Count(ReadOnlySpan<char> pem, string label)
    {
        var count = 0;
        while (PemEncoding.TryFind(pem, out var fields))
        {
            if (pem[fields.Label].SequenceEqual(label))
                count++;
            pem = pem[fields.Location.End..];
        }

        return count;
    }
}
