using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace SmartReader.AdversarialHarness;

public sealed class AdversarialHttpServer : IDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _acceptLoop;
    private readonly ConcurrentDictionary<string, int> _hits = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _cookies = new(StringComparer.OrdinalIgnoreCase);

    private AdversarialHttpServer()
    {
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        BaseUri = new Uri($"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/");
        _acceptLoop = Task.Run(AcceptLoopAsync);
    }

    public Uri BaseUri { get; }

    public static AdversarialHttpServer Start() => new();

    public int GetHits(string pathPrefix)
    {
        return _hits.Where(pair => pair.Key.StartsWith(pathPrefix, StringComparison.OrdinalIgnoreCase))
            .Sum(pair => pair.Value);
    }

    public string? GetCookie(string path)
    {
        return _cookies.TryGetValue(path, out var cookie) ? cookie : null;
    }

    private async Task AcceptLoopAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                var client = await _listener.AcceptTcpClientAsync(_stop.Token).ConfigureAwait(false);
                _ = Task.Run(() => HandleClientAsync(client, _stop.Token));
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested)
            {
                break;
            }
            catch (ObjectDisposedException) when (_stop.IsCancellationRequested)
            {
                break;
            }
            catch
            {
                // The harness server is deliberately best-effort: a malformed client must not
                // terminate the accept loop and obscure the result of the probe itself.
            }
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken cancellationToken)
    {
        using (client)
        {
            try
            {
                var stream = client.GetStream();
                var requestText = await ReadRequestHeadersAsync(stream, cancellationToken).ConfigureAwait(false);
                if (requestText is null)
                    return;

                var lines = requestText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
                var requestParts = lines[0].Split(' ');
                if (requestParts.Length < 2)
                    return;

                var method = requestParts[0];
                var rawPath = requestParts[1];
                var path = rawPath.Split('?', '#')[0];
                _hits.AddOrUpdate(path, 1, static (_, count) => count + 1);

                foreach (var line in lines.Skip(1))
                {
                    var separator = line.IndexOf(':');
                    if (separator <= 0)
                        continue;

                    if (line.AsSpan(0, separator).Equals("Cookie", StringComparison.OrdinalIgnoreCase))
                        _cookies[path] = line[(separator + 1)..].Trim();
                }

                if (path == "/slow")
                {
                    await WriteSlowDripAsync(stream, cancellationToken).ConfigureAwait(false);
                    return;
                }

                if (path == "/redirect")
                {
                    await WriteResponseAsync(
                        stream,
                        302,
                        "Found",
                        "text/html; charset=utf-8",
                        Array.Empty<byte>(),
                        method != "HEAD",
                        cancellationToken,
                        new Dictionary<string, string> { ["Location"] = "/redirect" }).ConfigureAwait(false);
                    return;
                }

                if (path == "/charset")
                {
                    await WriteResponseAsync(
                        stream,
                        200,
                        "OK",
                        "text/html; charset=not-a-real-charset",
                        Encoding.UTF8.GetBytes(AdversarialFixtures.CreateArticleDocument(title: "charset probe")),
                        method != "HEAD",
                        cancellationToken).ConfigureAwait(false);
                    return;
                }

                if (path == "/set-cookie")
                {
                    await WriteResponseAsync(
                        stream,
                        200,
                        "OK",
                        "text/html; charset=utf-8",
                        Encoding.UTF8.GetBytes(AdversarialFixtures.CreateArticleDocument(title: "cookie setter")),
                        method != "HEAD",
                        cancellationToken,
                        new Dictionary<string, string> { ["Set-Cookie"] = "adversarial=1; Path=/" }).ConfigureAwait(false);
                    return;
                }

                if (path == "/cookie-echo")
                {
                    await WriteResponseAsync(
                        stream,
                        200,
                        "OK",
                        "text/html; charset=utf-8",
                        Encoding.UTF8.GetBytes(AdversarialFixtures.CreateArticleDocument(title: "cookie echo")),
                        method != "HEAD",
                        cancellationToken).ConfigureAwait(false);
                    return;
                }

                if (path == "/fake.jpg")
                {
                    var marker = "this is not image bytes; it is an HTML error page that must not be inlined as an image. ";
                    var body = Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat(marker, 80_000 / marker.Length + 1)).AsSpan(0, 80_000).ToString());
                    await WriteResponseAsync(
                        stream,
                        200,
                        "OK",
                        "text/html; charset=utf-8",
                        body,
                        method != "HEAD",
                        cancellationToken).ConfigureAwait(false);
                    return;
                }

                if (path == "/huge")
                {
                    var body = Encoding.ASCII.GetBytes(AdversarialFixtures.CreateHugeHtmlPage(12 * 1024 * 1024));
                    await WriteResponseAsync(
                        stream,
                        200,
                        "OK",
                        "text/html; charset=utf-8",
                        body,
                        method != "HEAD",
                        cancellationToken).ConfigureAwait(false);
                    return;
                }

                await WriteResponseAsync(
                    stream,
                    200,
                    "OK",
                    "text/html; charset=utf-8",
                    Encoding.UTF8.GetBytes(AdversarialFixtures.CreateArticleDocument()),
                    method != "HEAD",
                    cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
            }
            catch (IOException)
            {
            }
            catch (SocketException)
            {
            }
            catch
            {
                // See the accept-loop comment: probe servers must not fail before the probe result is written.
            }
        }
    }

    private static async Task<string?> ReadRequestHeadersAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        var buffer = new byte[4096];
        using var request = new MemoryStream();

        while (request.Length < 64 * 1024)
        {
            var read = await stream.ReadAsync(buffer, 0, buffer.Length, cancellationToken).ConfigureAwait(false);
            if (read == 0)
                return null;

            request.Write(buffer, 0, read);
            var text = Encoding.ASCII.GetString(request.GetBuffer(), 0, (int)request.Length);
            if (text.Contains("\r\n\r\n", StringComparison.Ordinal))
                return text;
        }

        return null;
    }

    private async Task WriteResponseAsync(
        NetworkStream stream,
        int status,
        string reason,
        string contentType,
        byte[] body,
        bool includeBody,
        CancellationToken cancellationToken,
        IReadOnlyDictionary<string, string>? extraHeaders = null)
    {
        var headers = new StringBuilder()
            .Append("HTTP/1.1 ").Append(status).Append(' ').Append(reason).Append("\r\n")
            .Append("Content-Type: ").Append(contentType).Append("\r\n")
            .Append("Content-Length: ").Append(body.Length).Append("\r\n")
            .Append("Connection: close\r\n");

        if (extraHeaders is not null)
        {
            foreach (var header in extraHeaders)
                headers.Append(header.Key).Append(": ").Append(header.Value).Append("\r\n");
        }

        headers.Append("\r\n");

        var headerBytes = Encoding.ASCII.GetBytes(headers.ToString());
        await stream.WriteAsync(headerBytes, 0, headerBytes.Length, cancellationToken).ConfigureAwait(false);

        if (includeBody)
            await stream.WriteAsync(body, 0, body.Length, cancellationToken).ConfigureAwait(false);
    }

    private static async Task WriteSlowDripAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        var headers = Encoding.ASCII.GetBytes(
            "HTTP/1.1 200 OK\r\n" +
            "Content-Type: text/html; charset=utf-8\r\n" +
            "Connection: close\r\n" +
            "\r\n");
        await stream.WriteAsync(headers, 0, headers.Length, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);

        var bytes = Encoding.ASCII.GetBytes("<html><body><p>slow drip</p>");
        foreach (var b in bytes)
        {
            await stream.WriteAsync(new[] { b }, 0, 1, cancellationToken).ConfigureAwait(false);
            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            await Task.Delay(100, cancellationToken).ConfigureAwait(false);
        }

        // Intentionally keep the connection open. A correct client-side timeout or
        // cancellation token must be able to abandon this response.
        while (!cancellationToken.IsCancellationRequested)
            await Task.Delay(1_000, cancellationToken).ConfigureAwait(false);
    }

    public void Dispose()
    {
        _stop.Cancel();
        _listener.Stop();
        _stop.Dispose();
    }
}
