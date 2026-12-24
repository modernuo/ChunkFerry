using System.Buffers;
using ChunkFerry.Common.Release;
using ChunkFerry.Common.Storage;
using ChunkFerry.SDK.Net;
using ChunkFerry.SDK.Release;
using ChunkFerry.SDK.Storage;

namespace ChunkFerry.SDK.Fetch;

/// <summary>
/// Receives verified chunks. Called concurrently from up to <see cref="ChunkFetcherOptions.MaxConcurrentRequests"/>
/// workers, so implementations must be thread-safe. <c>data</c> is valid only during the call.
/// Exceptions thrown here abort the fetch and propagate to the caller of <see cref="ChunkFetcher.FetchAsync"/>.
/// </summary>
internal interface IChunkSink
{
    ValueTask OnChunkAsync(int chunkIndex, ReadOnlyMemory<byte> data, CancellationToken ct);
}

internal sealed class ChunkFetcherOptions
{
    /// <summary>Requests in flight at once (each holds at most one chunk's frame and decoded bytes).</summary>
    public int MaxConcurrentRequests { get; init; } = 6;

    /// <summary>
    /// The single retry owner. After a round of requests, chunks that failed transiently are re-planned (only those)
    /// and fetched again until <see cref="RetryPolicy.MaxAttempts"/> rounds in a row have delivered nothing new (the
    /// last round that did counts as the first). Chunks still failing then stay in
    /// <see cref="FetchResult.Undelivered"/> with their last exception. Do not wrap <see cref="ChunkFetcher.FetchAsync"/> in
    /// <see cref="RetryPolicy.ExecuteAsync{T}"/>: sink exceptions (disk full) must abort, not retry.
    /// </summary>
    public RetryPolicy Retry { get; init; } = new();
}

/// <summary>
/// Outcome of a fetch. Every chunk of the plan ends in exactly one of <see cref="Delivered"/> and
/// <see cref="Undelivered"/> (when <see cref="ChunkFetcher.FetchAsync"/> returns rather than throws).
/// </summary>
/// <param name="BytesReceived">Range-body bytes the fetcher read (frames plus gap bytes skipped between them).</param>
/// <param name="Delivered">Chunks verified and handed to the sink.</param>
/// <param name="Undelivered">
/// Chunks not delivered and why. See <see cref="ChunkFetcher"/> for the exception taxonomy: corrupt data is
/// <see cref="ChunkIntegrityException"/> or <see cref="InvalidDataException"/>; transport failures are
/// <see cref="HttpRequestException"/>, <see cref="RangeNotSatisfiedException"/>, <see cref="IOException"/> or an
/// <see cref="OperationCanceledException"/> the caller did not request (an HttpClient timeout). Anything else is an
/// unexpected decode failure, kept here so the chunk is still accounted for.
/// </param>
/// <param name="Warnings">Non-fatal conditions, e.g. <c>multirange-unsupported</c>.</param>
internal sealed record FetchResult(
    long BytesReceived,
    IReadOnlyCollection<int> Delivered,
    IReadOnlyDictionary<int, Exception> Undelivered,
    IReadOnlyList<FetchWarning> Warnings);

internal sealed record FetchWarning(string Code, string Message)
{
    public const string MultiRangeUnsupported = "multirange-unsupported";
}

/// <summary>
/// Executes a <see cref="FetchPlan"/>: streams each request's range parts, mapping them to chunks by absolute
/// offset, and decodes and SHA-256-verifies every chunk before handing it to the sink. Per-chunk failures are
/// collected in <see cref="FetchResult.Undelivered"/>; only cancellation and sink exceptions are thrown.
/// If a multi-range request is answered with anything but the requested ranges, this fetcher stops using
/// multi-range requests for the rest of its lifetime and re-issues the affected spans one per request.
/// </summary>
/// <remarks>
/// Exception taxonomy across <see cref="ManifestLoader"/> and this fetcher:
/// <list type="bullet">
/// <item><b>Corrupt data</b> (per chunk, in <see cref="FetchResult.Undelivered"/>): <see cref="InvalidDataException"/>
/// (malformed zstd frame) and <see cref="ChunkIntegrityException"/> (SHA-256 mismatch).</item>
/// <item><b>Transport</b> (per chunk, in <see cref="FetchResult.Undelivered"/>; thrown from <see cref="ManifestLoader"/>):
/// <see cref="HttpRequestException"/>, <see cref="RangeNotSatisfiedException"/> (not a 206 with the requested
/// <c>Content-Range</c>) and <see cref="IOException"/> (truncated or short body); also an
/// <see cref="OperationCanceledException"/> whose token is not the caller's (an HttpClient timeout).</item>
/// <item><b>Invalid release</b> (thrown by <see cref="ManifestLoader"/>): <see cref="InvalidReleaseException"/>.</item>
/// <item><b>Verification</b> (thrown by <see cref="ManifestLoader"/>): <see cref="ManifestVerificationException"/>.</item>
/// <item><b>Cancellation</b> (thrown): <see cref="OperationCanceledException"/> when the caller's token is cancelled.</item>
/// <item><b>Sink</b> (thrown): whatever <see cref="IChunkSink.OnChunkAsync"/> throws, unchanged.</item>
/// </list>
/// </remarks>
internal sealed class ChunkFetcher
{
    private const int SkipBufferSize = 64 * 1024;

    private readonly IStorageProvider _storage;
    private readonly int _maxConcurrentRequests;
    private readonly RetryPolicy _retry;
    private int _multiRangeDisabled;

    public ChunkFetcher(IStorageProvider storage, ChunkFetcherOptions? options = null)
    {
        _storage = storage ?? throw new ArgumentNullException(nameof(storage));
        options ??= new ChunkFetcherOptions();
        _maxConcurrentRequests = options.MaxConcurrentRequests;
        _retry = options.Retry ?? throw new ArgumentException("Retry must not be null.", nameof(options));
        if (_maxConcurrentRequests < 1)
            throw new ArgumentOutOfRangeException(nameof(options), "MaxConcurrentRequests must be at least 1.");
    }

    private bool UseMultiRange => _storage.SupportsMultiRange && Volatile.Read(ref _multiRangeDisabled) == 0;

    /// <summary>
    /// Fetches every chunk of <paramref name="plan"/>. Once this fetcher instance has fallen back from multi-range
    /// requests (a host that claims multi-range support but does not honour it), it stays single-range for its
    /// lifetime, including later calls; create a new fetcher to probe multi-range again.
    /// </summary>
    public async Task<FetchResult> FetchAsync(LoadedRelease release, FetchPlan plan, IChunkSink sink, CancellationToken ct,
        PatchBaseReader? patchBases = null)
    {
        ArgumentNullException.ThrowIfNull(release);
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(sink);

        var session = new Session(release.Chunks, sink, patchBases);
        var current = plan;
        for (int attempt = 1; ; attempt++)
        {
            int before = session.Delivered.Count;
            await Parallel.ForEachAsync(
                current.Requests,
                new ParallelOptions { MaxDegreeOfParallelism = _maxConcurrentRequests, CancellationToken = ct },
                (request, token) => new ValueTask(FetchRequestAsync(session, request, token)));

            // A round that delivered something is a first attempt for what is left, so a link that keeps cutting long
            // responses still finishes. Bounded: every such round leaves fewer chunks.
            if (session.Delivered.Count > before) attempt = 1;
            if (attempt >= _retry.MaxAttempts) break;
            var retryable = session.TakeTransient(ct, out var retryAfter);
            if (retryable.Count == 0) break;

            await _retry.Delay(_retry.GetDelay(attempt, retryAfter), ct);
            var o = plan.Options ?? new FetchPlannerOptions { MultiRange = _storage.SupportsMultiRange };
            // A multi-range fallback re-issue stays inside its attempt; later attempts just stop asking for multi-range.
            var options = new FetchPlannerOptions
            {
                MaxGap = o.MaxGap,
                MaxSpanBytes = o.MaxSpanBytes,
                MaxRangesPerRequest = o.MaxRangesPerRequest,
                MaxRequestSpanBytes = o.MaxRequestSpanBytes,
                MultiRange = o.MultiRange && UseMultiRange,
            };
            current = BundleRangePlanner.Plan(release, retryable, options);
        }

        return new FetchResult(session.BytesReceived, session.Delivered, session.Undelivered, session.Warnings);
    }

    private async Task FetchRequestAsync(Session session, FetchRequest request, CancellationToken ct)
    {
        var work = new RequestWork(session.Table, request);
        var frame = ArrayPool<byte>.Shared.Rent(Math.Max(work.MaxCompressedLength, SkipBufferSize));
        var data = ArrayPool<byte>.Shared.Rent(Math.Max(work.MaxLength, 1));
        try
        {
            bool fallBack = false;
            if (request.Spans.Count > 1 && UseMultiRange)
            {
                var ranges = request.Spans.Select(s => new ByteRange(s.Offset, s.Length)).ToArray();
                try
                {
                    await ReadRangesAsync(session, work, request.Path, ranges, 0, work.Count, frame, data, ct);
                }
                catch (RangeNotSatisfiedException ex) when (!work.SinkActive)
                {
                    // The host does not honour multi-range (e.g. first range only, or a 200 full body).
                    DisableMultiRange(session, ex);
                    fallBack = true;
                }
                catch (Exception ex) when (IsTransferFailure(ex, work, ct))
                {
                    work.FailPending(0, work.Count, ex);
                }
            }
            else
            {
                fallBack = true;
            }

            if (fallBack)
            {
                for (int s = 0; s < request.Spans.Count; s++)
                {
                    var (from, to) = work.SpanBounds[s];
                    if (!work.AnyPending(from, to)) continue;
                    var span = request.Spans[s];
                    try
                    {
                        await ReadRangesAsync(session, work, request.Path, [new ByteRange(span.Offset, span.Length)], from, to, frame, data, ct);
                    }
                    catch (Exception ex) when (IsTransferFailure(ex, work, ct))
                    {
                        work.FailPending(from, to, ex);
                    }
                }
            }

            work.FailPending(0, work.Count, new IOException($"Range response for {request.Path} did not cover the chunk's frame."));
            session.Merge(work);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(frame);
            ArrayPool<byte>.Shared.Return(data);
        }
    }

    /// <summary>
    /// A failure of the transfer itself, collected per chunk. Sink exceptions and caller cancellation are not;
    /// an <see cref="OperationCanceledException"/> while <paramref name="ct"/> is not cancelled (an HttpClient
    /// timeout) is.
    /// </summary>
    private static bool IsTransferFailure(Exception ex, RequestWork work, CancellationToken ct) =>
        !work.SinkActive && !(ex is OperationCanceledException && ct.IsCancellationRequested);

    private void DisableMultiRange(Session session, RangeNotSatisfiedException ex)
    {
        if (Interlocked.Exchange(ref _multiRangeDisabled, 1) == 0)
            session.AddWarning(new FetchWarning(FetchWarning.MultiRangeUnsupported,
                $"The host claims multi-range support but did not honour a multi-range request ({ex.Message}); using single-range requests from now on."));
    }

    /// <summary>Reads the parts of one storage call and handles the pending chunks in [from, to) that they cover.</summary>
    private async Task ReadRangesAsync(
        Session session, RequestWork work, string path, IReadOnlyList<ByteRange> ranges, int from, int to,
        byte[] frame, byte[] data, CancellationToken ct)
    {
        await foreach (var part in _storage.GetRangesAsync(path, ranges, ct).WithCancellation(ct))
        {
            long pos = part.Offset;
            long partEnd = part.Offset + part.Length;
            for (int k = work.FirstAtOrAfter(part.Offset, from, to); k < to && work.End(k) <= partEnd; k++)
            {
                if (work.Done[k]) continue;
                ct.ThrowIfCancellationRequested();

                var (index, record) = work.Chunks[k];
                await SkipAsync(session, part.Body, record.Offset - pos, frame, ct);
                await part.Body.ReadExactlyAsync(frame.AsMemory(0, record.CompressedLength), ct);
                session.AddBytes(record.CompressedLength);
                pos = record.Offset + record.CompressedLength;
                // From here the chunk is settled: it ends in Undelivered (decode failure) or Delivered (sink returned).
                work.Done[k] = true;

                try
                {
                    var stored = frame.AsSpan(0, record.CompressedLength);
                    if (record.Transform == ChunkCodec.PatchTransform && session.PatchBases is { } bases)
                        ChunkCodec.DecodePatchAndVerify(record, index, stored, bases.Read(index), data.AsSpan(0, record.Length));
                    else
                        ChunkCodec.DecodeAndVerify(record, index, stored, data.AsSpan(0, record.Length));
                }
                catch (Exception ex)
                {
                    // Corrupt data (InvalidDataException, ChunkIntegrityException) or anything unexpected: the decode
                    // is synchronous and caller-independent, so every failure is recorded for this chunk alone.
                    work.Undelivered[index] = record.Transform == ChunkCodec.PatchTransform && session.PatchBases is not null
                        ? new PatchUnusableException(ex)
                        : ex;
                    continue;
                }

                work.SinkActive = true;
                await session.Sink.OnChunkAsync(index, data.AsMemory(0, record.Length), ct);
                work.SinkActive = false;
                work.Delivered.Add(index);
            }
        }
    }

    private static async Task SkipAsync(Session session, Stream body, long count, byte[] buffer, CancellationToken ct)
    {
        while (count > 0)
        {
            int want = (int)Math.Min(count, buffer.Length);
            await body.ReadExactlyAsync(buffer.AsMemory(0, want), ct);
            session.AddBytes(want);
            count -= want;
        }
    }

    /// <summary>Shared, lock-protected results of one <see cref="FetchAsync"/> call. Never calls out while locked.</summary>
    private sealed class Session(ChunkTable table, IChunkSink sink, PatchBaseReader? patchBases)
    {
        private readonly object _gate = new();
        private long _bytesReceived;

        public ChunkTable Table { get; } = table;
        public IChunkSink Sink { get; } = sink;
        public PatchBaseReader? PatchBases { get; } = patchBases;
        public HashSet<int> Delivered { get; } = new();
        public Dictionary<int, Exception> Undelivered { get; } = new();
        public List<FetchWarning> Warnings { get; } = new();
        public long BytesReceived => Interlocked.Read(ref _bytesReceived);

        public void AddBytes(long count) => Interlocked.Add(ref _bytesReceived, count);

        public void AddWarning(FetchWarning warning)
        {
            lock (_gate) Warnings.Add(warning);
        }

        /// <summary>
        /// Removes and returns the undelivered chunks whose failure is transient (to be fetched again), and the
        /// longest Retry-After any of them carried.
        /// </summary>
        public List<int> TakeTransient(CancellationToken ct, out TimeSpan? retryAfter)
        {
            retryAfter = null;
            var taken = new List<int>();
            lock (_gate)
            {
                foreach (var (index, ex) in Undelivered)
                {
                    if (!RetryPolicy.IsTransient(ex, ct)) continue;
                    taken.Add(index);
                    if (ex is TransientHttpException { RetryAfter: { } ra } && (retryAfter is null || ra > retryAfter))
                        retryAfter = ra;
                }
                foreach (var index in taken) Undelivered.Remove(index);
            }
            return taken;
        }

        public void Merge(RequestWork work)
        {
            lock (_gate)
            {
                foreach (var index in work.Delivered) Delivered.Add(index);
                foreach (var (index, ex) in work.Undelivered) Undelivered[index] = ex;
            }
        }
    }

    /// <summary>One request's chunks, ascending by bundle offset, and their per-request state (single worker).</summary>
    private sealed class RequestWork
    {
        public RequestWork(ChunkTable table, FetchRequest request)
        {
            var chunks = new List<(int Index, ChunkRecord Record)>();
            SpanBounds = new (int, int)[request.Spans.Count];
            long previousEnd = 0;
            for (int s = 0; s < request.Spans.Count; s++)
            {
                var span = request.Spans[s];
                if (span.Offset < previousEnd)
                    throw new ArgumentException($"Spans of {request.Path} must be ascending and non-overlapping.", nameof(request));
                previousEnd = span.Offset + span.Length;

                int start = chunks.Count;
                foreach (var index in span.ChunkIndices)
                {
                    var record = table.Chunks[index];
                    chunks.Add((index, record));
                    MaxCompressedLength = Math.Max(MaxCompressedLength, record.CompressedLength);
                    MaxLength = Math.Max(MaxLength, record.Length);
                }
                chunks.Sort(start, chunks.Count - start, Comparer<(int Index, ChunkRecord Record)>.Create((a, b) => a.Record.Offset.CompareTo(b.Record.Offset)));
                SpanBounds[s] = (start, chunks.Count);
            }
            Chunks = chunks.ToArray();
            Done = new bool[Chunks.Length];
        }

        public (int Index, ChunkRecord Record)[] Chunks { get; }
        public (int From, int To)[] SpanBounds { get; }
        public bool[] Done { get; }
        public int Count => Chunks.Length;
        public int MaxCompressedLength { get; }
        public int MaxLength { get; }
        public bool SinkActive { get; set; }
        public List<int> Delivered { get; } = new();
        public Dictionary<int, Exception> Undelivered { get; } = new();

        public long End(int k) => Chunks[k].Record.Offset + Chunks[k].Record.CompressedLength;

        /// <summary>First position in [from, to) whose chunk starts at or after <paramref name="offset"/>.</summary>
        public int FirstAtOrAfter(long offset, int from, int to)
        {
            int lo = from, hi = to;
            while (lo < hi)
            {
                int mid = (lo + hi) >>> 1;
                if (Chunks[mid].Record.Offset < offset) lo = mid + 1;
                else hi = mid;
            }
            return lo;
        }

        public bool AnyPending(int from, int to)
        {
            for (int k = from; k < to; k++)
                if (!Done[k]) return true;
            return false;
        }

        public void FailPending(int from, int to, Exception ex)
        {
            for (int k = from; k < to; k++)
            {
                if (Done[k]) continue;
                Done[k] = true;
                Undelivered[Chunks[k].Index] = ex;
            }
        }
    }
}
