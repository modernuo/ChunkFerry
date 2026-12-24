using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace ChunkFerry.Tests.Infrastructure;

/// <summary>A scripted response: status line, headers and body.</summary>
public sealed record ScriptedResponse(int Status, IReadOnlyList<(string Name, string Value)> Headers, byte[] Body)
{
    public static ScriptedResponse Redirect(Uri location, int status = 302) =>
        new(status, [("Location", location.ToString())], []);

    public static ScriptedResponse Partial(byte[] body, long from, long total) =>
        new(206, [("Content-Range", $"bytes {from}-{from + body.Length - 1}/{total}")], body);

    public static ScriptedResponse Ok(byte[] body) => new(200, [], body);
}

/// <summary>
/// Minimal HTTP/1.1 server on loopback (one request per connection), optionally over TLS with a self-signed
/// certificate, answering each request from a script. For redirect and transport tests that need real sockets.
/// </summary>
public sealed class ScriptedHttpServer : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly X509Certificate2? _certificate;
    private readonly Func<string, string?, ScriptedResponse> _respond;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _acceptLoop;
    private readonly List<Task> _connections = new();
    private readonly List<string> _paths = new();

    /// <param name="respond">Called with the request path and its Range header (if any).</param>
    public ScriptedHttpServer(Func<string, string?, ScriptedResponse> respond, bool tls = false)
    {
        _respond = respond;
        _certificate = tls ? CreateCertificate() : null;
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        var port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        BaseUrl = new Uri($"{(tls ? "https" : "http")}://127.0.0.1:{port}/");
        _acceptLoop = Task.Run(AcceptLoopAsync);
    }

    public Uri BaseUrl { get; }

    public IReadOnlyList<string> Paths
    {
        get { lock (_paths) return _paths.ToArray(); }
    }

    /// <summary>Accepts the self-signed certificate of any <see cref="ScriptedHttpServer"/>.</summary>
    public static void TrustTestCertificates(SocketsHttpHandler handler) =>
        handler.SslOptions.RemoteCertificateValidationCallback = (_, _, _, _) => true;

    private static X509Certificate2 CreateCertificate()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=127.0.0.1", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(san.Build());
        using var ephemeral = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        // Windows SChannel cannot serve with an ephemeral key; a PFX round trip gives it a persisted one.
        return X509CertificateLoader.LoadPkcs12(ephemeral.Export(X509ContentType.Pfx), null);
    }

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
            Stream stream = client.GetStream();
            if (_certificate is not null)
            {
                var ssl = new SslStream(stream, leaveInnerStreamOpen: false);
                await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = _certificate }, _stop.Token);
                stream = ssl;
            }
            await using var __ = stream;

            var head = await ReadHeadAsync(stream);
            if (head is null) return;
            var lines = head.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
            var path = lines[0].Split(' ')[1];
            string? range = null;
            foreach (var line in lines.Skip(1))
            {
                var colon = line.IndexOf(':');
                if (colon > 0 && line[..colon].Equals("Range", StringComparison.OrdinalIgnoreCase))
                    range = line[(colon + 1)..].Trim();
            }
            lock (_paths) _paths.Add(path);

            var response = _respond(path, range);
            var header = new StringBuilder($"HTTP/1.1 {response.Status} Scripted\r\n");
            foreach (var (name, value) in response.Headers) header.Append($"{name}: {value}\r\n");
            header.Append($"Content-Length: {response.Body.Length}\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(Encoding.ASCII.GetBytes(header.ToString()));
            await stream.WriteAsync(response.Body);
            await stream.FlushAsync();
        }
        catch (IOException) { }
        catch (SocketException) { }
        catch (OperationCanceledException) { }
        catch (System.Security.Authentication.AuthenticationException) { }
    }

    private static async Task<string?> ReadHeadAsync(Stream stream)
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
        _certificate?.Dispose();
    }
}
