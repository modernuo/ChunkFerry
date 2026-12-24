using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace ChunkFerry.CLI.Storage;

/// <summary>AWS Signature Version 4 (header-based), with S3 path rules: segments encoded once, no normalization.</summary>
internal static class SigV4
{
    public const string Algorithm = "AWS4-HMAC-SHA256";
    public const string UnsignedPayload = "UNSIGNED-PAYLOAD";

    internal sealed record Signature(
        string CanonicalRequest, string StringToSign, string SignedHeaders, string Value, string Authorization);

    /// <param name="headers">Every header to sign (names in any case); <c>host</c> must be among them.</param>
    /// <param name="payloadHash">Lowercase hex SHA-256 of the body, or <see cref="UnsignedPayload"/>.</param>
    public static Signature Sign(
        string method, Uri uri, IEnumerable<KeyValuePair<string, string>> headers, string payloadHash, DateTime utc,
        string region, string service, string accessKey, string secretKey)
    {
        var amzDate = utc.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        var dateStamp = utc.ToString("yyyyMMdd", CultureInfo.InvariantCulture);

        var canonical = headers
            .GroupBy(h => h.Key.Trim().ToLowerInvariant(), StringComparer.Ordinal)
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => (Name: g.Key, Value: string.Join(',', g.Select(h => TrimValue(h.Value)))))
            .ToList();
        var signedHeaders = string.Join(';', canonical.Select(h => h.Name));
        var canonicalHeaders = string.Concat(canonical.Select(h => $"{h.Name}:{h.Value}\n"));

        var canonicalRequest =
            $"{method.ToUpperInvariant()}\n{CanonicalUri(uri)}\n{CanonicalQuery(uri)}\n{canonicalHeaders}\n{signedHeaders}\n{payloadHash}";
        var scope = $"{dateStamp}/{region}/{service}/aws4_request";
        var stringToSign = $"{Algorithm}\n{amzDate}\n{scope}\n{Hex(SHA256.HashData(Encoding.UTF8.GetBytes(canonicalRequest)))}";

        var key = Hmac(Encoding.UTF8.GetBytes("AWS4" + secretKey), dateStamp);
        key = Hmac(key, region);
        key = Hmac(key, service);
        key = Hmac(key, "aws4_request");
        var signature = Hex(Hmac(key, stringToSign));

        return new Signature(canonicalRequest, stringToSign, signedHeaders, signature,
            $"{Algorithm} Credential={accessKey}/{scope}, SignedHeaders={signedHeaders}, Signature={signature}");
    }

    /// <summary>Each path segment decoded, then RFC 3986 encoded once (unreserved characters kept).</summary>
    internal static string CanonicalUri(Uri uri)
    {
        var path = uri.AbsolutePath;
        if (path.Length == 0) return "/";
        return string.Join('/', path.Split('/').Select(s => Uri.EscapeDataString(Uri.UnescapeDataString(s))));
    }

    /// <summary>Parameters decoded, re-encoded, sorted by name then value; a bare name gets an empty value.</summary>
    internal static string CanonicalQuery(Uri uri)
    {
        var query = uri.Query.TrimStart('?');
        if (query.Length == 0) return "";
        return string.Join('&', query.Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(p =>
            {
                var eq = p.IndexOf('=');
                var name = eq < 0 ? p : p[..eq];
                var value = eq < 0 ? "" : p[(eq + 1)..];
                return (Name: Encode(name), Value: Encode(value));
            })
            .OrderBy(p => p.Name, StringComparer.Ordinal)
            .ThenBy(p => p.Value, StringComparer.Ordinal)
            .Select(p => $"{p.Name}={p.Value}"));
    }

    private static string Encode(string s) => Uri.EscapeDataString(Uri.UnescapeDataString(s));

    /// <summary>Trims and collapses runs of spaces to one.</summary>
    private static string TrimValue(string value)
    {
        var sb = new StringBuilder(value.Length);
        var space = false;
        foreach (var c in value.Trim())
        {
            if (c == ' ')
            {
                if (!space) sb.Append(' ');
                space = true;
            }
            else
            {
                sb.Append(c);
                space = false;
            }
        }
        return sb.ToString();
    }

    private static byte[] Hmac(byte[] key, string data) => HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(data));

    private static string Hex(byte[] bytes) => Convert.ToHexStringLower(bytes);
}
