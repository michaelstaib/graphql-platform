using System.Net;
using System.Net.Sockets;
using System.Text;

namespace HotChocolate.Fusion.Transport.Http;

/// <summary>
/// An HTTP/1.1 server on the loopback interface whose handler writes the raw response of each
/// request and returns whether the connection stays open.
/// </summary>
internal sealed class LoopbackHttpServer : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly Func<NetworkStream, string, bool> _handler;
    private readonly bool _readBody;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _closedConnections = new(0);
    private readonly Task _acceptLoop;
    private int _acceptedConnections;

    public LoopbackHttpServer(
        Func<NetworkStream, string, bool> handler,
        bool readBody = true)
    {
        _handler = handler;
        _readBody = readBody;
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        var port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        Uri = new Uri($"http://127.0.0.1:{port}/graphql");
        _acceptLoop = Task.Run(AcceptLoopAsync);
    }

    public Uri Uri { get; }

    public int AcceptedConnections => Volatile.Read(ref _acceptedConnections);

    public List<string> CapturedRequests { get; } = [];

    /// <summary>
    /// Gets for each POST request whether the direct transport or <see cref="HttpClient"/> has sent
    /// it, and the cookies that came with it.
    /// </summary>
    public IEnumerable<string> GetSenders()
        => CapturedRequests
            .Where(static request => request.StartsWith("POST ", StringComparison.Ordinal))
            .Select(static request =>
            {
                // HttpClient writes the Accept header before the Content-Type header.
                var lines = request.Split("\r\n");
                var sender = lines[2].StartsWith("Content-Type:", StringComparison.Ordinal)
                    ? "direct"
                    : "HttpClient";
                var cookies = lines.Where(
                    static line => line.StartsWith("Cookie:", StringComparison.Ordinal));
                return string.Join(", ", cookies.Prepend(sender));
            });

    /// <summary>
    /// Writes a successful response that declares the length of <paramref name="json"/> and keeps
    /// the connection open.
    /// </summary>
    public static bool WriteJsonResponse(NetworkStream stream, string json)
    {
        var body = Encoding.UTF8.GetBytes(json);
        var headers =
            "HTTP/1.1 200 OK\r\n"
            + "Content-Type: application/json; charset=utf-8\r\n"
            + $"Content-Length: {body.Length}\r\n"
            + "\r\n";
        stream.Write(Encoding.ASCII.GetBytes(headers));
        stream.Write(body);
        return true;
    }

    public async Task WaitForClosedConnectionAsync(
        TimeSpan limit,
        CancellationToken cancellationToken)
        => Assert.True(
            await _closedConnections.WaitAsync(limit, cancellationToken),
            "The server did not close a connection.");

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;

            try
            {
                client = await _listener.AcceptTcpClientAsync(_cts.Token);
            }
            catch
            {
                break;
            }

            Interlocked.Increment(ref _acceptedConnections);
            _ = Task.Run(async () =>
            {
                try
                {
                    await HandleClientAsync(client);
                }
                finally
                {
                    _closedConnections.Release();
                }
            });
        }
    }

    private async Task HandleClientAsync(TcpClient client)
    {
        using (client)
        {
            await using var stream = client.GetStream();
            // Ends a handler that still writes when the server is disposed.
            await using var registration = _cts.Token.Register(client.Dispose);
            var buffer = new byte[16 * 1024];

            while (!_cts.IsCancellationRequested)
            {
                var total = 0;
                var headerEnd = -1;

                while (headerEnd < 0)
                {
                    var read = await stream.ReadAsync(buffer.AsMemory(total), _cts.Token);

                    if (read == 0)
                    {
                        return;
                    }

                    total += read;
                    headerEnd = buffer.AsSpan(0, total).IndexOf("\r\n\r\n"u8);
                }

                var headerText = Encoding.ASCII.GetString(buffer, 0, headerEnd + 4);
                var contentLength = _readBody ? ParseContentLength(headerText) : 0;
                var bodyHave = total - (headerEnd + 4);

                while (bodyHave < contentLength)
                {
                    var read = await stream.ReadAsync(
                        buffer.AsMemory(total, contentLength - bodyHave),
                        _cts.Token);

                    if (read == 0)
                    {
                        return;
                    }

                    total += read;
                    bodyHave += read;
                }

                var fullRequest = Encoding.UTF8.GetString(buffer, 0, headerEnd + 4 + contentLength);

                lock (CapturedRequests)
                {
                    CapturedRequests.Add(fullRequest);
                }

                // A handler may block, so it runs on a thread that completes no sockets.
                var keepOpen = await Task.Run(() => _handler(stream, fullRequest));
                await stream.FlushAsync(_cts.Token);

                if (!keepOpen)
                {
                    return;
                }
            }
        }
    }

    private static int ParseContentLength(string headers)
    {
        foreach (var line in headers.Split("\r\n"))
        {
            if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
            {
                return int.Parse(line["Content-Length:".Length..].Trim());
            }
        }

        return 0;
    }

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync();
        _listener.Stop();

        try
        {
            await _acceptLoop;
        }
        catch
        {
            // Ignore shutdown exceptions.
        }

        _cts.Dispose();
    }
}
