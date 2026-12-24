using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using ChunkFerry.Common.Storage;

namespace ChunkFerry.SDK.Storage;

/// <summary>
/// Streaming parser for <c>multipart/byteranges</c> bodies. Part lengths come from each part's
/// Content-Range, so bodies are never scanned for the boundary or buffered: memory stays at one
/// read buffer however large the response is. Parts are reported with their absolute offsets.
/// </summary>
internal static class MultipartByteRangesReader
{
    private const int MaxPreambleBytes = 64 * 1024;

    /// <summary>
    /// Yields each part as it is reached. <see cref="RangePart.Body"/> is valid until the enumerator
    /// advances; unread bytes are skipped then. Malformed, truncated or oversized bodies throw
    /// <see cref="RangeNotSatisfiedException"/>.
    /// </summary>
    /// <param name="body">The raw response body (not disposed by this method).</param>
    /// <param name="boundary">The boundary parameter without quotes.</param>
    /// <param name="maxTotalBytes">Upper bound on the sum of all part lengths.</param>
    public static async IAsyncEnumerable<RangePart> ReadAsync(
        Stream body,
        string boundary,
        long maxTotalBytes,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(body);
        if (string.IsNullOrEmpty(boundary) || boundary.Contains('\r') || boundary.Contains('\n'))
            throw new RangeNotSatisfiedException("Missing or invalid boundary in multipart response");

        var delimiter = "--" + boundary;
        var source = new BufferedSource(body);
        long total = 0;
        var parts = 0;

        // Preamble (including a leading CRLF) is ignored up to the first delimiter line.
        var closing = await SkipToDelimiterAsync(source, delimiter, cancellationToken);

        while (!closing)
        {
            var (from, to) = await ReadPartHeadersAsync(source, cancellationToken);
            var length = to - from + 1;
            if (length > maxTotalBytes - total)
                throw new RangeNotSatisfiedException(
                    $"Multipart parts total more than the {maxTotalBytes} bytes that were requested");

            total += length;
            var partBody = new LimitedStream(source, length, leaveOpen: true);
            yield return new RangePart(from, length, partBody);
            parts++;

            await partBody.DrainAsync(cancellationToken);

            // body CRLF delimiter
            var terminator = await source.ReadLineAsync(cancellationToken);
            if (terminator is null)
                throw new RangeNotSatisfiedException("Multipart response ended after a part body");
            if (terminator.Length != 0)
                throw new RangeNotSatisfiedException("Malformed multipart response: part body not followed by a delimiter");
            closing = await ReadDelimiterAsync(source, delimiter, cancellationToken);
        }

        if (parts == 0)
            throw new RangeNotSatisfiedException("Multipart response contains no parts");
    }

    private static async Task<bool> SkipToDelimiterAsync(BufferedSource source, string delimiter, CancellationToken ct)
    {
        var skipped = 0;
        while (true)
        {
            var line = await source.ReadLineAsync(ct)
                ?? throw new RangeNotSatisfiedException("Multipart response contains no parts");
            skipped += line.Length + 2;
            if (skipped > MaxPreambleBytes)
                throw new RangeNotSatisfiedException("Multipart preamble is too long");
            if (TryMatchDelimiter(line, delimiter, out var closing))
                return closing;
        }
    }

    private static async Task<bool> ReadDelimiterAsync(BufferedSource source, string delimiter, CancellationToken ct)
    {
        var line = await source.ReadLineAsync(ct)
            ?? throw new RangeNotSatisfiedException("Multipart response ended before the closing delimiter");
        if (!TryMatchDelimiter(line, delimiter, out var closing))
            throw new RangeNotSatisfiedException("Malformed multipart response: expected a boundary delimiter");
        return closing;
    }

    private static bool TryMatchDelimiter(string line, string delimiter, out bool closing)
    {
        closing = false;
        var trimmed = line.TrimEnd(' ', '\t');
        if (trimmed == delimiter) return true;
        if (trimmed == delimiter + "--")
        {
            closing = true;
            return true;
        }
        return false;
    }

    private static async Task<(long From, long To)> ReadPartHeadersAsync(BufferedSource source, CancellationToken ct)
    {
        (long From, long To)? range = null;
        var count = 0;
        while (true)
        {
            var line = await source.ReadLineAsync(ct)
                ?? throw new RangeNotSatisfiedException("Multipart response ended inside part headers");
            if (line.Length == 0) break;
            if (++count > 32)
                throw new RangeNotSatisfiedException("Malformed multipart response: too many part headers");

            var colon = line.IndexOf(':');
            if (colon <= 0 || !line.AsSpan(0, colon).Trim().Equals("Content-Range", StringComparison.OrdinalIgnoreCase))
                continue;
            if (!ContentRangeHeaderValue.TryParse(line.AsSpan(colon + 1).Trim().ToString(), out var cr)
                || cr.From is null || cr.To is null
                || !string.Equals(cr.Unit, "bytes", StringComparison.OrdinalIgnoreCase)
                || cr.From < 0 || cr.To < cr.From || cr.To == long.MaxValue)
                throw new RangeNotSatisfiedException($"Multipart part has an invalid Content-Range '{line}'");
            range = (cr.From.Value, cr.To.Value);
        }

        return range ?? throw new RangeNotSatisfiedException("Multipart part is missing a valid Content-Range header");
    }
}
