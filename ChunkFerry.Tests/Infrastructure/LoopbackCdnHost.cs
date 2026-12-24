using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;

namespace ChunkFerry.Tests.Infrastructure;

/// <summary>
/// Serves a <see cref="FakeCdn"/> over a real loopback socket (minimal HTTP/1.1, one request per
/// connection) so tests can exercise the genuine <see cref="SocketsHttpHandler"/>, for example
/// to prove that no transparent decompression happens.
/// </summary>
public sealed class LoopbackCdnHost : IAsyncDisposable
{
    private readonly FakeCdn _cdn;
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _acceptLoop;
    private readonly List<Task> _connections = new();

    public LoopbackCdnHost(FakeCdn cdn)
    {
        _cdn = cdn;
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        BaseUrl = new Uri($"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/");
        _acceptLoop = Task.Run(AcceptLoopAsync);
    }

    public Uri BaseUrl { get; }

    private async Task AcceptLoopAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                var task = Task.Run(() => ServeAsync(client));
                lock (_connections) _connections.Add(task);
            }
        }
        // Closing the listener under a pending accept surfaces as a cancellation, a SocketException, an
        // ObjectDisposedException or "not listening", whichever wins the race. Outside shutdown they are real errors.
        catch (Exception e) when (_stop.IsCancellationRequested &&
            e is (OperationCanceledException or SocketException or InvalidOperationException)) { }
    }

    private async Task ServeAsync(TcpClient client)
    {
        using var _ = client;
        try
        {
            await using var stream = client.GetStream();
            var head = await ReadHeadAsync(stream);
            if (head is null) return;

            var lines = head.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
            var requestLine = lines[0].Split(' ');
            using var request = new HttpRequestMessage(new HttpMethod(requestLine[0]), new Uri(BaseUrl, requestLine[1]));
            foreach (var line in lines.Skip(1))
            {
                var colon = line.IndexOf(':');
                if (colon > 0 && line[..colon].Equals("Range", StringComparison.OrdinalIgnoreCase))
                    request.Headers.Range = RangeHeaderValue.Parse(line[(colon + 1)..].Trim());
            }

            using var response = _cdn.Handle(request);
            var header = new StringBuilder($"HTTP/1.1 {(int)response.StatusCode} {response.ReasonPhrase}\r\n");
            foreach (var h in response.Headers) header.Append($"{h.Key}: {string.Join(", ", h.Value)}\r\n");
            foreach (var h in response.Content.Headers) header.Append($"{h.Key}: {string.Join(", ", h.Value)}\r\n");
            header.Append("Connection: close\r\n\r\n");

            await stream.WriteAsync(Encoding.ASCII.GetBytes(header.ToString()));
            if (request.Method != HttpMethod.Head)
                await response.Content.CopyToAsync(stream, _stop.Token);
            await stream.FlushAsync();
            client.Client.Shutdown(SocketShutdown.Send);
        }
        catch (IOException) { }
        catch (SocketException) { }
        catch (OperationCanceledException) { }
    }

    private static async Task<string?> ReadHeadAsync(NetworkStream stream)
    {
        var sb = new StringBuilder();
        var one = new byte[1];
        while (!sb.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
        {
            if (await stream.ReadAsync(one) == 0) return null;
            sb.Append((char)one[0]);
            if (sb.Length > 16 * 1024) return null;
        }
        return sb.ToString();
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        _listener.Stop();
        await _acceptLoop;
        Task[] pending;
        lock (_connections) pending = _connections.ToArray();
        await Task.WhenAll(pending);
        _stop.Dispose();
    }
}
