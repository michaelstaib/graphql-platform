using System.Net;
using System.Net.Sockets;
using System.Text;
using HotChocolate.Buffers;
using HotChocolate.Fusion.Execution;

namespace HotChocolate.Fusion.Transport.Http;

public sealed class DirectHttp11ClientTests
{
    private const string DefaultAccept = "application/graphql-response+json; charset=utf-8, application/json; charset=utf-8";
    private const string Answer = """{"data":{"a":1}}""";

    [Fact]
    public async Task TryExecuteSingleAsync_Should_ParseContentLengthResponse_When_ResponseIsSmallJson()
    {
        // arrange
        var ct = TestContext.Current.CancellationToken;
        await using var server = new LoopbackHttpServer((stream, _) =>
        {
            var body = """{"data":{"hello":"world"}}"""u8.ToArray();
            var response =
                "HTTP/1.1 200 OK\r\n"
                + "Content-Type: application/graphql-response+json; charset=utf-8\r\n"
                + $"Content-Length: {body.Length}\r\n"
                + "\r\n";
            stream.Write(Encoding.ASCII.GetBytes(response));
            stream.Write(body);
            return true;
        });

        using var handler = new SocketsHttpHandler();
        var pool = CreatePool(server.Uri, handler);
        var client = CreateClient(server.Uri, handler, pool);
        using var arena = new MemoryArena();

        // act
        var outcome = await client.TryExecuteSingleAsync(
            "{ hello }"u8.ToArray(),
            VariableValues.Empty,
            onError: null,
            arena,
            shape: null,
            ct);

        // assert
        var expectedWireRequest =
            "POST /graphql HTTP/1.1\r\n"
            + $"Host: {server.Uri.Authority}\r\n"
            + "Content-Type: application/json; charset=utf-8\r\n"
            + $"Accept: {DefaultAccept}\r\n"
            + "Content-Length: 21\r\n"
            + "\r\n"
            + """{"query":"{ hello }"}""";

        Assert.True(outcome.Handled);
        Assert.Equal("application/graphql-response+json; charset=utf-8", outcome.RawContentType);
        Assert.Equal("""{"data":{"hello":"world"}}""", outcome.Document!.Root.ToString());
        Assert.Equal(expectedWireRequest, server.CapturedRequests[0]);
    }

    [Fact]
    public async Task TryExecuteSingleAsync_Should_StreamLargeContentLengthResponse_When_BodyExceedsSingleSpanLimit()
    {
        // arrange
        var ct = TestContext.Current.CancellationToken;
        var largeValue = new string('x', 24 * 1024);
        var payload = $"{{\"data\":{{\"blob\":\"{largeValue}\"}}}}";
        var bodyBytes = Encoding.UTF8.GetBytes(payload);

        await using var server = new LoopbackHttpServer((stream, _) =>
        {
            var response =
                "HTTP/1.1 200 OK\r\n"
                + "Content-Type: application/json; charset=utf-8\r\n"
                + $"Content-Length: {bodyBytes.Length}\r\n"
                + "\r\n";
            stream.Write(Encoding.ASCII.GetBytes(response));
            stream.Write(bodyBytes);
            return true;
        });

        using var handler = new SocketsHttpHandler();
        var pool = CreatePool(server.Uri, handler);
        var client = CreateClient(server.Uri, handler, pool);
        using var arena = new MemoryArena();

        // act
        var outcome = await client.TryExecuteSingleAsync(
            "{ blob }"u8.ToArray(),
            VariableValues.Empty,
            onError: null,
            arena,
            shape: null,
            ct);

        // assert
        Assert.True(outcome.Handled);
        Assert.Equal("application/json; charset=utf-8", outcome.RawContentType);
        Assert.Equal(payload, outcome.Document!.Root.ToString());
    }

    [Fact]
    public async Task TryExecuteSingleAsync_Should_DecodeChunkedResponseAndReuseSocket_When_MultipleChunksWithTrailers()
    {
        // arrange
        var ct = TestContext.Current.CancellationToken;
        var bigSegment = new string('a', 5000);
        var chunk1 = "{\"data\":{\"a\":\""u8.ToArray();
        var chunk2 = Encoding.ASCII.GetBytes(bigSegment);
        var chunk3 = "\",\"b\":42}}"u8.ToArray();
        var expected = $"{{\"data\":{{\"a\":\"{bigSegment}\",\"b\":42}}}}";

        await using var server = new LoopbackHttpServer((stream, _) =>
        {
            const string headers =
                "HTTP/1.1 200 OK\r\n"
                + "Content-Type: application/graphql-response+json; charset=utf-8\r\n"
                + "Transfer-Encoding: chunked\r\n"
                + "\r\n";
            stream.Write(Encoding.ASCII.GetBytes(headers));
            WriteChunk(stream, chunk1, ";ext=1");
            WriteChunk(stream, chunk2);
            WriteChunk(stream, chunk3);
            stream.Write("0\r\nX-Trailer: done\r\n\r\n"u8);
            return true;
        });

        using var handler = new SocketsHttpHandler { MaxConnectionsPerServer = 1 };
        var pool = CreatePool(server.Uri, handler);
        var client = CreateClient(server.Uri, handler, pool);
        using var arena1 = new MemoryArena();
        using var arena2 = new MemoryArena();

        // act
        var first = await client.TryExecuteSingleAsync("{ a b }"u8.ToArray(), VariableValues.Empty, null, arena1, null, ct);
        var second = await client.TryExecuteSingleAsync("{ a b }"u8.ToArray(), VariableValues.Empty, null, arena2, null, ct);

        // assert
        Assert.True(first.Handled);
        Assert.Equal(expected, first.Document!.Root.ToString());
        Assert.Equal(expected, second.Document!.Root.ToString());
        Assert.Equal(1, server.AcceptedConnections);
    }

    [Theory]
    [InlineData(int.MaxValue)]
    [InlineData(1)]
    public async Task TryExecuteSingleAsync_Should_UseNewConnection_When_PooledConnectionClosesIdle(
        int maxConnections)
    {
        // arrange
        var ct = TestContext.Current.CancellationToken;
        var requestCount = 0;

        await using var server = new LoopbackHttpServer((stream, _) =>
        {
            var n = Interlocked.Increment(ref requestCount);
            var body = Encoding.UTF8.GetBytes($"{{\"data\":{{\"n\":{n}}}}}");
            var response =
                "HTTP/1.1 200 OK\r\n"
                + "Content-Type: application/json; charset=utf-8\r\n"
                + $"Content-Length: {body.Length}\r\n"
                + "\r\n";
            stream.Write(Encoding.ASCII.GetBytes(response));
            stream.Write(body);
            // Close the first socket after replying without sending Connection: close so the client
            // pools a connection that has ended.
            return false;
        });

        using var handler = new SocketsHttpHandler { MaxConnectionsPerServer = maxConnections };
        var pool = CreatePool(server.Uri, handler);
        var client = CreateClient(server.Uri, handler, pool);
        using var arena1 = new MemoryArena();
        using var arena2 = new MemoryArena();

        // act
        var first = await ExecuteAsync(client, "{ n }", arena1, ct);
        await server.WaitForClosedConnectionAsync(TimeSpan.FromSeconds(5), ct);
        var second = await ExecuteAsync(client, "{ n }", arena2, ct);

        // assert
        new[] { first, second }.MatchInlineSnapshots(
        [
            """{"data":{"n":1}}""",
            """{"data":{"n":2}}"""
        ]);
        Assert.Equal(2, server.AcceptedConnections);
        Assert.Equal(2, server.CapturedRequests.Count);
    }

    [Fact]
    public async Task TryExecuteSingleAsync_Should_SendRequestOnce_When_ConnectionEndsUnanswered()
    {
        // arrange
        var ct = TestContext.Current.CancellationToken;
        await using var server = new LoopbackHttpServer((stream, request) =>
        {
            if (request.EndsWith("""{"query":"{ b }"}""", StringComparison.Ordinal))
            {
                return false;
            }

            LoopbackHttpServer.WriteJson(stream, Answer);
            return true;
        });

        using var handler = new SocketsHttpHandler { MaxConnectionsPerServer = 1 };
        var pool = CreatePool(server.Uri, handler);
        var client = CreateClient(server.Uri, handler, pool);
        using var arena = new MemoryArena();
        await ExecuteAsync(client, "{ a }", arena, ct);

        // act
        var exception = await Assert.ThrowsAsync<HttpRequestException>(
            () => ExecuteAsync(client, "{ b }", arena, ct));
        var next = await ExecuteAsync(client, "{ c }", arena, ct);

        // assert
        Assert.Equal(
            "The response ended prematurely while reading HTTP headers.",
            exception.Message);
        next.MatchInlineSnapshot(Answer);
        Assert.Equal(
            ["""{"query":"{ a }"}""", """{"query":"{ b }"}""", """{"query":"{ c }"}"""],
            server.CapturedRequests.Select(static r => r.Split("\r\n\r\n")[1]));
        Assert.Equal(2, server.AcceptedConnections);
        await AssertSingleConnectionAsync(pool, ct);
    }

    [Fact]
    public async Task TryExecuteSingleAsync_Should_FreeConnection_When_ServerAnswersTooEarly()
    {
        // arrange
        var ct = TestContext.Current.CancellationToken;
        var isFirst = true;
        await using var server = new LoopbackHttpServer(
            (stream, _) =>
            {
                // The socket is closed with unread bytes, which fails the pending send.
                LoopbackHttpServer.WriteJson(stream, Answer);
                var keepOpen = !isFirst;
                isFirst = false;
                return keepOpen;
            },
            readBody: false);

        using var handler = new SocketsHttpHandler { MaxConnectionsPerServer = 1 };
        var pool = CreatePool(server.Uri, handler);
        var client = CreateClient(server.Uri, handler, pool);
        using var arena = new MemoryArena();
        var largeQuery = $"{{ {new string('a', 16 * 1024 * 1024)} }}";

        // act
        var exception = await Assert.ThrowsAsync<HttpRequestException>(
            () => ExecuteAsync(client, largeQuery, arena, ct));
        var next = await ExecuteAsync(client, "{ a }", arena, ct);

        // assert
        Assert.IsType<SocketException>(exception.InnerException);
        next.MatchInlineSnapshot(Answer);
        Assert.Equal(2, server.AcceptedConnections);
        await AssertSingleConnectionAsync(pool, ct);
    }

    [Fact]
    public async Task TryExecuteSingleAsync_Should_FreeConnection_When_RequestIsCanceled()
    {
        // arrange
        var ct = TestContext.Current.CancellationToken;
        var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new LoopbackHttpServer((stream, _) =>
        {
            if (received.TrySetResult())
            {
                return true;
            }

            LoopbackHttpServer.WriteJson(stream, Answer);
            return true;
        });

        using var handler = new SocketsHttpHandler { MaxConnectionsPerServer = 1 };
        var pool = CreatePool(server.Uri, handler);
        var client = CreateClient(server.Uri, handler, pool);
        using var arena = new MemoryArena();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var canceled = ExecuteAsync(client, "{ a }", arena, cts.Token);
        await received.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

        // act
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceled);
        var next = await ExecuteAsync(client, "{ a }", arena, ct);

        // assert
        next.MatchInlineSnapshot(Answer);
        Assert.Equal(2, server.AcceptedConnections);
        await AssertSingleConnectionAsync(pool, ct);
    }

    [Theory]
    [InlineData("utf-8", "Content-Length: 16\r\n\r\n" + Answer + "HTTP/1.1")]
    [InlineData(
        "utf-8",
        "Transfer-Encoding: chunked\r\n\r\n10\r\n" + Answer + "\r\n0\r\n\r\nHTTP/1.1")]
    [InlineData(
        "utf-8",
        "Transfer-Encoding: chunked\r\n\r\n10\r\n" + Answer + "\r\n0\r\nX-A: b\r\n\r\nHTTP/1.1")]
    [InlineData("iso-8859-1", "Content-Length: 16\r\n\r\n" + Answer + "HTTP/1.1")]
    [InlineData(
        "iso-8859-1",
        "Transfer-Encoding: chunked\r\n\r\n10\r\n" + Answer + "\r\n0\r\n\r\nHTTP/1.1")]
    public async Task TryExecuteSingleAsync_Should_UseNewConnection_When_BytesFollowTheAnswer(
        string charset,
        string framedAnswer)
    {
        // arrange
        var ct = TestContext.Current.CancellationToken;
        await using var server = new LoopbackHttpServer((stream, _) =>
        {
            stream.Write(
                Encoding.ASCII.GetBytes(
                    "HTTP/1.1 200 OK\r\n"
                    + $"Content-Type: application/json; charset={charset}\r\n"
                    + framedAnswer));
            return true;
        });

        using var handler = new SocketsHttpHandler { MaxConnectionsPerServer = 1 };
        var pool = CreatePool(server.Uri, handler);
        var client = CreateClient(server.Uri, handler, pool);
        using var arena = new MemoryArena();

        // act
        var first = await ExecuteAsync(client, "{ a }", arena, ct);
        var second = await ExecuteAsync(client, "{ a }", arena, ct);

        // assert
        new[] { first, second }.MatchInlineSnapshots([Answer, Answer]);
        Assert.Equal(2, server.AcceptedConnections);
    }

    [Fact]
    public async Task TryExecuteSingleAsync_Should_UseNewConnection_When_BytesFollowDelayedEnd()
    {
        // arrange
        var ct = TestContext.Current.CancellationToken;
        using var allowFinalChunk = new ManualResetEventSlim(false);
        await using var server = new LoopbackHttpServer((stream, _) =>
        {
            WriteChunkedAnswer(stream, receivedEnd: "\r\n");
            allowFinalChunk.Wait(TimeSpan.FromSeconds(5));
            stream.Write("0\r\n\r\nHTTP/1.1 200 OK\r\n\r\n"u8);
            return true;
        });

        using var handler = new SocketsHttpHandler { MaxConnectionsPerServer = 1 };
        var pool = CreatePool(server.Uri, handler);
        var client = CreateClient(server.Uri, handler, pool);
        using var arena = new MemoryArena();

        // act
        var first = await ExecuteAsync(client, "{ a }", arena, ct);
        allowFinalChunk.Set();
        var second = await ExecuteAsync(client, "{ a }", arena, ct);

        // assert
        new[] { first, second }.MatchInlineSnapshots([Answer, Answer]);
        Assert.Equal(2, server.AcceptedConnections);
    }

    [Theory]
    [InlineData(0, "\r\n")]
    [InlineData(0, "\r\n0\r\n")]
    [InlineData(100, "")]
    [InlineData(100, "\r")]
    [InlineData(100, "\r\n")]
    [InlineData(100, "\r\n0\r\n")]
    [InlineData(10_000, "\r\n1\r\n")]
    [InlineData(10_000, "\r\n0x\r\n\r\n")]
    [InlineData(10_000, "\r\n0\rX")]
    [InlineData(10_000, "\r\n0\rX\r\n\r\n")]
    public async Task TryExecuteSingleAsync_Should_FreeConnection_When_FinalChunkNeverArrives(
        double drainTimeoutInMilliseconds,
        string receivedEnd)
    {
        // arrange
        var ct = TestContext.Current.CancellationToken;
        var requestCount = 0;
        await using var server = new LoopbackHttpServer((stream, _) =>
        {
            if (Interlocked.Increment(ref requestCount) == 1)
            {
                WriteChunkedAnswer(stream, receivedEnd);
            }
            else
            {
                LoopbackHttpServer.WriteJson(stream, Answer);
            }

            return true;
        });

        using var handler = new SocketsHttpHandler
        {
            MaxConnectionsPerServer = 1,
            ResponseDrainTimeout = TimeSpan.FromMilliseconds(drainTimeoutInMilliseconds)
        };
        var pool = CreatePool(server.Uri, handler);
        var client = CreateClient(server.Uri, handler, pool);
        using var arena = new MemoryArena();

        // act
        // The limit is below the default drain timeout of two seconds.
        var first = await ExecuteAsync(client, "{ a }", arena, ct);
        await server.WaitForClosedConnectionAsync(TimeSpan.FromSeconds(1.5), ct);
        var second = await ExecuteAsync(client, "{ a }", arena, ct);

        // assert
        new[] { first, second }.MatchInlineSnapshots([Answer, Answer]);
        Assert.Equal(2, server.AcceptedConnections);
        await AssertSingleConnectionAsync(pool, ct);
    }

    // Only the size of the receive buffer ends the first drain, and only the timeout the second.
    [Theory]
    [InlineData(0, Timeout.Infinite)]
    [InlineData(20, 100)]
    public async Task TryExecuteSingleAsync_Should_FreeConnection_When_TrailersNeverEnd(
        int pauseInMilliseconds,
        int drainTimeoutInMilliseconds)
    {
        // arrange
        var ct = TestContext.Current.CancellationToken;
        var requestCount = 0;
        await using var server = new LoopbackHttpServer((stream, _) =>
        {
            if (Interlocked.Increment(ref requestCount) > 1)
            {
                LoopbackHttpServer.WriteJson(stream, Answer);
                return true;
            }

            WriteChunkedAnswer(stream, receivedEnd: "\r\n0\r\nX: a\r\n");

            try
            {
                while (true)
                {
                    Thread.Sleep(pauseInMilliseconds);
                    stream.Write("X: a\r\n"u8);
                }
            }
            catch (IOException)
            {
                // The client has closed the connection.
                return false;
            }
        });

        using var handler = new SocketsHttpHandler
        {
            MaxConnectionsPerServer = 1,
            ResponseDrainTimeout = TimeSpan.FromMilliseconds(drainTimeoutInMilliseconds)
        };
        var pool = CreatePool(server.Uri, handler);
        var client = CreateClient(server.Uri, handler, pool);
        using var arena = new MemoryArena();

        // act
        // The limit is below the default drain timeout of two seconds.
        var first = await ExecuteAsync(client, "{ a }", arena, ct);
        await server.WaitForClosedConnectionAsync(TimeSpan.FromSeconds(1.5), ct);
        var second = await ExecuteAsync(client, "{ a }", arena, ct);

        // assert
        new[] { first, second }.MatchInlineSnapshots([Answer, Answer]);
        Assert.Equal(2, server.AcceptedConnections);
        await AssertSingleConnectionAsync(pool, ct);
    }

    [Theory]
    [InlineData("")]
    [InlineData("HTTP/1.1 200 OK\r\n\r\n")]
    public async Task TryStartReceive_Should_ReturnFalse_When_ServerHasWrittenOrClosed(
        string receivedBytes)
    {
        // arrange
        var ct = TestContext.Current.CancellationToken;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        using var connection = new DirectHttp11Connection(socket, createdAt: 0);
        await socket.ConnectAsync(listener.LocalEndpoint, ct);

        using (var accepted = await listener.AcceptSocketAsync(ct))
        {
            await accepted.SendAsync(Encoding.ASCII.GetBytes(receivedBytes), SocketFlags.None, ct);
        }

        var isReadable = socket.Poll(TimeSpan.FromSeconds(5), SelectMode.SelectRead);

        // act
        var started = connection.TryStartReceive(ct);

        // assert
        Assert.True(isReadable);
        Assert.False(started);
    }

    [Fact]
    public async Task AcquireAsync_Should_ReplaceConnection_When_WaiterGetsClosedConnection()
    {
        // arrange
        var ct = TestContext.Current.CancellationToken;
        await using var server = new LoopbackHttpServer((_, _) => false);
        using var handler = new SocketsHttpHandler { MaxConnectionsPerServer = 1 };
        var pool = CreatePool(server.Uri, handler);
        var closed = await pool.AcquireAsync(ct);
        var waiter = pool.AcquireAsync(ct).AsTask();
        await closed.Socket.SendAsync("GET / HTTP/1.1\r\n\r\n"u8.ToArray(), SocketFlags.None, ct);
        var received = await closed.TakeReceive();

        // act
        pool.Return(closed);
        var connection = await waiter.WaitAsync(TimeSpan.FromSeconds(5), ct);

        // assert
        Assert.Equal(0, received);
        Assert.NotSame(closed, connection);
        pool.Discard(connection);
    }

    [Fact]
    public async Task TryExecuteSingleAsync_Should_ReturnFallback_When_ServerRespondsWithRedirect()
    {
        // arrange
        var ct = TestContext.Current.CancellationToken;
        await using var server = CreateServerWithFirstResponse(
            "HTTP/1.1 307 Temporary Redirect\r\n"
            + "Location: /graphql-v2\r\n"
            + "Content-Length: 0\r\n"
            + "\r\n");
        using var handler = new SocketsHttpHandler { MaxConnectionsPerServer = 1 };
        var pool = CreatePool(server.Uri, handler);
        var client = CreateClient(server.Uri, handler, pool);
        using var arena = new MemoryArena();

        // act
        var outcome = await client.TryExecuteSingleAsync("{ x }"u8.ToArray(), VariableValues.Empty, null, arena, null, ct);
        var next = await ExecuteAsync(client, "{ x }", arena, ct);

        // assert
        Assert.False(outcome.Handled);
        Assert.Null(outcome.Document);
        next.MatchInlineSnapshot(Answer);
        await AssertSingleConnectionAsync(pool, ct);
    }

    [Theory]
    [InlineData("")]
    [InlineData("Content-Type: text/plain\r\n")]
    public async Task TryExecuteSingleAsync_Should_FreeConnection_When_ContentTypeIsUnexpected(
        string contentTypeHeader)
    {
        // arrange
        var ct = TestContext.Current.CancellationToken;
        await using var server = CreateServerWithFirstResponse(
            $"HTTP/1.1 200 OK\r\n{contentTypeHeader}Content-Length: 2\r\n\r\nok");
        using var handler = new SocketsHttpHandler { MaxConnectionsPerServer = 1 };
        var pool = CreatePool(server.Uri, handler);
        var client = CreateClient(server.Uri, handler, pool);
        using var arena = new MemoryArena();

        // act
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => ExecuteAsync(client, "{ a }", arena, ct));
        var next = await ExecuteAsync(client, "{ a }", arena, ct);

        // assert
        Assert.Equal(
            "Received a successful response with an unexpected content type.",
            exception.Message);
        next.MatchInlineSnapshot(Answer);
        await AssertSingleConnectionAsync(pool, ct);
    }

    [Fact]
    public async Task TryExecuteSingleAsync_Should_ThrowHttpRequestException_When_JsonResponseHasNonSuccessStatus()
    {
        // arrange
        var ct = TestContext.Current.CancellationToken;
        await using var server = new LoopbackHttpServer((stream, _) =>
        {
            var body = """{"errors":[{"message":"boom"}]}"""u8.ToArray();
            var response =
                "HTTP/1.1 500 Internal Server Error\r\n"
                + "Content-Type: application/json; charset=utf-8\r\n"
                + $"Content-Length: {body.Length}\r\n"
                + "\r\n";
            stream.Write(Encoding.ASCII.GetBytes(response));
            stream.Write(body);
            return false;
        });

        using var handler = new SocketsHttpHandler();
        var pool = CreatePool(server.Uri, handler);
        var client = CreateClient(server.Uri, handler, pool);
        using var arena = new MemoryArena();

        // act
        var ex = await Assert.ThrowsAsync<HttpRequestException>(async () =>
            await client.TryExecuteSingleAsync("{ x }"u8.ToArray(), VariableValues.Empty, null, arena, null, ct));

        // assert
        Assert.Equal(HttpStatusCode.InternalServerError, ex.StatusCode);
    }

    [Fact]
    public async Task TryExecuteSingleAsync_Should_ParseGraphQLResponseJson_When_StatusIs400()
    {
        // arrange
        var ct = TestContext.Current.CancellationToken;
        await using var server = new LoopbackHttpServer((stream, _) =>
        {
            var body = """{"errors":[{"message":"bad query"}]}"""u8.ToArray();
            var response =
                "HTTP/1.1 400 Bad Request\r\n"
                + "Content-Type: application/graphql-response+json; charset=utf-8\r\n"
                + $"Content-Length: {body.Length}\r\n"
                + "\r\n";
            stream.Write(Encoding.ASCII.GetBytes(response));
            stream.Write(body);
            return true;
        });

        using var handler = new SocketsHttpHandler();
        var pool = CreatePool(server.Uri, handler);
        var client = CreateClient(server.Uri, handler, pool);
        using var arena = new MemoryArena();

        // act
        var outcome = await client.TryExecuteSingleAsync("{ x }"u8.ToArray(), VariableValues.Empty, null, arena, null, ct);

        // assert
        Assert.True(outcome.Handled);
        Assert.Equal("""{"errors":[{"message":"bad query"}]}""", outcome.Document!.Root.ToString());
    }

    [Theory]
    [InlineData(10_000, "", "\r\n0\r\n\r\n")]
    [InlineData(10_000, "\r", "\n0\r\n\r\n")]
    [InlineData(10_000, "\r\n", "0\r\n\r\n")]
    [InlineData(10_000, "\r\n", "0;end=yes\r\n\r\n")]
    [InlineData(10_000, "\r\n0\r", "\n\r\n")]
    [InlineData(10_000, "\r\n0\r\n", "\r\n")]
    [InlineData(Timeout.Infinite, "\r\n", "0\r\n\r\n")]
    public async Task TryExecuteSingleAsync_Should_ReuseConnection_When_EndOfAnswerIsDelayed(
        double drainTimeoutInMilliseconds,
        string receivedEnd,
        string delayedEnd)
    {
        // arrange
        var ct = TestContext.Current.CancellationToken;
        using var allowFinalChunk = new ManualResetEventSlim(false);
        var finalChunkSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var server = new LoopbackHttpServer((stream, _) =>
        {
            WriteChunkedAnswer(stream, receivedEnd);
            allowFinalChunk.Wait(TimeSpan.FromSeconds(5));
            stream.Write(Encoding.ASCII.GetBytes(delayedEnd));
            finalChunkSent.TrySetResult();
            return true;
        });

        using var handler = new SocketsHttpHandler
        {
            MaxConnectionsPerServer = 1,
            ResponseDrainTimeout = TimeSpan.FromMilliseconds(drainTimeoutInMilliseconds)
        };
        var pool = CreatePool(server.Uri, handler);
        var client = CreateClient(server.Uri, handler, pool);
        using var arena1 = new MemoryArena();
        using var arena2 = new MemoryArena();

        // act
        var first = await ExecuteAsync(client, "{ a }", arena1, ct);
        var returnedBeforeTerminator = !finalChunkSent.Task.IsCompleted;
        allowFinalChunk.Set();
        var second = await ExecuteAsync(client, "{ a }", arena2, ct);

        // assert
        Assert.True(returnedBeforeTerminator);
        new[] { first, second }.MatchInlineSnapshots([Answer, Answer]);
        Assert.Equal(1, server.AcceptedConnections);
    }

    [Fact]
    public void TryCreate_Should_ReturnNull_When_CustomDelegatingHandlerIsPresent()
    {
        // arrange
        using var sockets = new SocketsHttpHandler();
        using var custom = new PassThroughDelegatingHandler(sockets);
        var uri = new Uri("http://127.0.0.1:5000/graphql");

        // act
        var client = DirectHttp11Client.TryCreate(
            custom,
            uri,
            DefaultAccept,
            DefaultAccept,
            static (_, key) => new DirectHttp11Pool(key));

        // assert
        Assert.Null(client);
    }

    private static DirectHttp11Client CreateClient(
        Uri uri,
        SocketsHttpHandler handler,
        DirectHttp11Pool pool)
        => DirectHttp11Client.TryCreate(
            handler,
            uri,
            DefaultAccept,
            DefaultAccept,
            (_, _) => pool)!;

    private static async Task<string> ExecuteAsync(
        DirectHttp11Client client,
        string query,
        MemoryArena arena,
        CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(10));
        var outcome = await client.TryExecuteSingleAsync(
            Encoding.UTF8.GetBytes(query),
            VariableValues.Empty,
            onError: null,
            arena,
            shape: null,
            cts.Token);
        return outcome.Document!.Root.ToString();
    }

    /// <summary>
    /// Verifies that a pool with one connection per server hands out one connection at a time.
    /// </summary>
    private static async Task AssertSingleConnectionAsync(
        DirectHttp11Pool pool,
        CancellationToken cancellationToken)
    {
        var limit = TimeSpan.FromSeconds(5);
        var held = await pool.AcquireAsync(cancellationToken)
            .AsTask()
            .WaitAsync(limit, cancellationToken);
        var waiter = pool.AcquireAsync(cancellationToken).AsTask();
        await held.Socket.SendAsync(
            "GET / HTTP/1.1\r\n\r\n"u8.ToArray(),
            SocketFlags.None,
            cancellationToken);
        var answer = Encoding.ASCII.GetBytes(Answer);
        var received = await held.TakeReceive().AsTask().WaitAsync(limit, cancellationToken);

        while (!held.RecvBuffer.AsSpan(0, received).EndsWith(answer))
        {
            var count = await held.Socket
                .ReceiveAsync(
                    held.RecvBuffer.AsMemory(received),
                    SocketFlags.None,
                    cancellationToken)
                .AsTask()
                .WaitAsync(limit, cancellationToken);
            Assert.NotEqual(0, count);
            received += count;
        }

        pool.Return(held);
        var next = await waiter.WaitAsync(limit, cancellationToken);
        Assert.Same(held, next);
        pool.Discard(next);
    }

    private static LoopbackHttpServer CreateServerWithFirstResponse(string response)
    {
        var requestCount = 0;
        return new LoopbackHttpServer((stream, _) =>
        {
            if (Interlocked.Increment(ref requestCount) == 1)
            {
                stream.Write(Encoding.ASCII.GetBytes(response));
            }
            else
            {
                LoopbackHttpServer.WriteJson(stream, Answer);
            }

            return true;
        });
    }

    /// <summary>
    /// Writes the answer as one chunk. The given end starts with the line break after its data.
    /// </summary>
    private static void WriteChunkedAnswer(NetworkStream stream, string receivedEnd)
        => stream.Write(
            Encoding.ASCII.GetBytes(
                "HTTP/1.1 200 OK\r\n"
                + "Content-Type: application/json; charset=utf-8\r\n"
                + "Transfer-Encoding: chunked\r\n"
                + "\r\n"
                + $"{Answer.Length:x}\r\n{Answer}{receivedEnd}"));

    private static DirectHttp11Pool CreatePool(Uri uri, SocketsHttpHandler handler)
        => new(new DirectHttp11PoolKey(
            uri.IdnHost,
            uri.Port,
            handler.MaxConnectionsPerServer,
            handler.ConnectTimeout,
            handler.PooledConnectionLifetime,
            handler.PooledConnectionIdleTimeout));

    private static void WriteChunk(NetworkStream stream, byte[] payload, string extension = "")
    {
        var header = Encoding.ASCII.GetBytes($"{payload.Length:x}{extension}\r\n");
        stream.Write(header);
        stream.Write(payload);
        stream.Write("\r\n"u8);
    }

    private sealed class PassThroughDelegatingHandler(HttpMessageHandler inner) : DelegatingHandler(inner);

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

        public static void WriteJson(NetworkStream stream, string body)
            => stream.Write(
                Encoding.ASCII.GetBytes(
                    "HTTP/1.1 200 OK\r\n"
                    + "Content-Type: application/json; charset=utf-8\r\n"
                    + $"Content-Length: {body.Length}\r\n"
                    + "\r\n"
                    + body));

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
                        var read = await stream.ReadAsync(buffer.AsMemory(total, contentLength - bodyHave), _cts.Token);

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
}
