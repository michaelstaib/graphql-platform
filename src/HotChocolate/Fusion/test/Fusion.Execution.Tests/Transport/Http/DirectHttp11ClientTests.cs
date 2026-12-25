using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using HotChocolate.Buffers;
using HotChocolate.Fusion.Execution;
using HotChocolate.Fusion.Text.Json;
using HotChocolate.Language;
using HotChocolate.Text.Json;
using Microsoft.Extensions.Primitives;

namespace HotChocolate.Fusion.Transport.Http;

public sealed class DirectHttp11ClientTests
{
    private const string DefaultAccept =
        "application/graphql-response+json; charset=utf-8, application/json; charset=utf-8";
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
        var largeValue = new string('x', 160 * 1024);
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

    [Theory]
    [InlineData(200)]
    [InlineData((16 * 1024) + 1)]
    [InlineData(JsonMemory.BufferSize - 1)]
    public async Task TryExecuteSingleAsync_Should_ReadBodyIntoOneChunk_When_ContentLengthIsDeclared(
        int payloadLength)
    {
        // arrange
        var payload = CreatePayload(payloadLength);
        await using var server = new LoopbackHttpServer(
            (stream, _) => LoopbackHttpServer.WriteJsonResponse(stream, payload));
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
            TestContext.Current.CancellationToken);

        // assert
        var document = outcome.Document!;
        Assert.Equal(payload, document.Root.ToString());
        Assert.Equal(payloadLength, document.GetDataSegment(0).Length);
    }

    [Fact]
    public async Task TryExecuteSingleAsync_Should_ReadBodyIntoDataChunks_When_LargePageHasNoRoom()
    {
        // arrange
        var payload = CreatePayload(24 * 1024);
        await using var server = new LoopbackHttpServer(
            (stream, _) => LoopbackHttpServer.WriteJsonResponse(stream, payload));
        using var handler = new SocketsHttpHandler();
        var pool = CreatePool(server.Uri, handler);
        var client = CreateClient(server.Uri, handler, pool);
        using var arena = new MemoryArena();
        arena.Rent(JsonMemory.BufferSize - 1024);

        // act
        var outcome = await client.TryExecuteSingleAsync(
            "{ blob }"u8.ToArray(),
            VariableValues.Empty,
            onError: null,
            arena,
            shape: null,
            TestContext.Current.CancellationToken);

        // assert
        var document = outcome.Document!;
        Assert.Equal(payload, document.Root.ToString());
        Assert.Equal(
            SourceResultDocument.GetDataChunkSize(0),
            document.GetDataSegment(0).Length);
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
        var first = await client.TryExecuteSingleAsync(
            "{ a b }"u8.ToArray(),
            VariableValues.Empty,
            null,
            arena1,
            null,
            ct);
        var second = await client.TryExecuteSingleAsync(
            "{ a b }"u8.ToArray(),
            VariableValues.Empty,
            null,
            arena2,
            null,
            ct);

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

            LoopbackHttpServer.WriteJsonResponse(stream, Answer);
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
            GetBodies(server));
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
                LoopbackHttpServer.WriteJsonResponse(stream, Answer);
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

            LoopbackHttpServer.WriteJsonResponse(stream, Answer);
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

    // The client rents a page once it has read the headers and starts to read the body.
    [Theory]
    [InlineData("", 0)]
    [InlineData(
        "HTTP/1.1 200 OK\r\n"
        + "Content-Type: application/json; charset=utf-8\r\n"
        + "Content-Length: 16\r\n"
        + "\r\n"
        + "{\"data\":",
        1)]
    public async Task TryExecuteSingleAsync_Should_FreeConnection_When_ConnectionIsReset(
        string receivedBytes,
        int expectedPageCount)
    {
        // arrange
        var ct = TestContext.Current.CancellationToken;
        var requestCount = 0;
        using var arena = new MemoryArena();
        await using var server = new LoopbackHttpServer((stream, _) =>
        {
            if (Interlocked.Increment(ref requestCount) == 1)
            {
                stream.Write(Encoding.ASCII.GetBytes(receivedBytes));
                SpinWait.SpinUntil(
                    () => arena.RentedPageCount == expectedPageCount,
                    TimeSpan.FromSeconds(5));
                stream.Socket.LingerState = new LingerOption(enable: true, seconds: 0);
                stream.Socket.Close();
                return false;
            }

            return LoopbackHttpServer.WriteJsonResponse(stream, Answer);
        });

        using var handler = new SocketsHttpHandler { MaxConnectionsPerServer = 1 };
        var pool = CreatePool(server.Uri, handler);
        var client = CreateClient(server.Uri, handler, pool);

        // act
        var exception = await Assert.ThrowsAsync<HttpRequestException>(
            () => ExecuteAsync(client, "{ a }", arena, ct));
        var pageCount = arena.RentedPageCount;
        var next = await ExecuteAsync(client, "{ a }", arena, ct);

        // assert
        Assert.Equal(expectedPageCount, pageCount);
        var socketException = Assert.IsType<SocketException>(exception.InnerException);
        Assert.Equal(SocketError.ConnectionReset, socketException.SocketErrorCode);
        next.MatchInlineSnapshot(Answer);
        Assert.Equal(2, server.AcceptedConnections);
        await AssertSingleConnectionAsync(pool, ct);
    }

    [Fact]
    public async Task TryExecuteSingleAsync_Should_ThrowOperationCanceled_When_TokenIsCanceled()
    {
        // arrange
        var ct = TestContext.Current.CancellationToken;
        await using var server = new LoopbackHttpServer(
            (stream, _) => LoopbackHttpServer.WriteJsonResponse(stream, Answer));
        using var handler = new SocketsHttpHandler { MaxConnectionsPerServer = 1 };
        var pool = CreatePool(server.Uri, handler);
        var client = CreateClient(server.Uri, handler, pool);
        using var arena = new MemoryArena();
        await ExecuteAsync(client, "{ a }", arena, ct);

        // act
        await Assert.ThrowsAsync<OperationCanceledException>(
            async () => await client.TryExecuteSingleAsync(
                "{ b }"u8.ToArray(),
                VariableValues.Empty,
                onError: null,
                arena,
                shape: null,
                new CancellationToken(canceled: true)));
        await ExecuteAsync(client, "{ c }", arena, ct);

        // assert
        GetBodies(server).MatchInlineSnapshots(
            ["""{"query":"{ a }"}""", """{"query":"{ c }"}"""]);
        Assert.Equal(1, server.AcceptedConnections);
        await AssertSingleConnectionAsync(pool, ct);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TryExecuteSingleAsync_Should_FreeConnection_When_BodyWriteFails(
        bool hasIdleConnection)
    {
        // arrange
        var ct = TestContext.Current.CancellationToken;
        await using var server = new LoopbackHttpServer(
            (stream, _) => LoopbackHttpServer.WriteJsonResponse(stream, Answer));
        using var handler = new SocketsHttpHandler { MaxConnectionsPerServer = 1 };
        var pool = CreatePool(server.Uri, handler);
        var client = CreateClient(server.Uri, handler, pool);
        using var arena = new MemoryArena();

        if (hasIdleConnection)
        {
            await ExecuteAsync(client, "{ a }", arena, ct);
        }

        // act
        var exception = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            async () => await client.TryExecuteSingleAsync(
                "{ b }"u8.ToArray(),
                VariableValues.Empty,
                onError: (ErrorHandlingMode)42,
                arena,
                shape: null,
                ct));
        var next = await ExecuteAsync(client, "{ c }", arena, ct);

        // assert
        Assert.Equal("onError", exception.ParamName);
        next.MatchInlineSnapshot(Answer);
        Assert.Equal(2, server.AcceptedConnections);
        await AssertSingleConnectionAsync(pool, ct);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TryExecuteBatchBodyAsync_Should_FreeConnection_When_BodyWriteFails(
        bool hasIdleConnection)
    {
        // arrange
        var ct = TestContext.Current.CancellationToken;
        await using var server = new LoopbackHttpServer(
            (stream, _) => LoopbackHttpServer.WriteJsonResponse(stream, Answer));
        using var handler = new SocketsHttpHandler { MaxConnectionsPerServer = 1 };
        var pool = CreatePool(server.Uri, handler);
        var client = CreateClient(server.Uri, handler, pool);
        using var arena = new MemoryArena();
        var body = new TestRequestBody(static writer =>
        {
            writer.WriteStartObject();
            throw new InvalidOperationException("The body failed.");
        });

        if (hasIdleConnection)
        {
            await ExecuteAsync(client, "{ a }", arena, ct);
        }

        // act
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await client.TryExecuteBatchBodyAsync(body, arena, shape: null, ct));
        var next = await ExecuteAsync(client, "{ c }", arena, ct);

        // assert
        Assert.Equal("The body failed.", exception.Message);
        next.MatchInlineSnapshot(Answer);
        Assert.Equal(2, server.AcceptedConnections);
        await AssertSingleConnectionAsync(pool, ct);
    }

    [Fact]
    public async Task TryExecuteBatchBodyAsync_Should_SendCompleteBodies_When_ConnectionIsReused()
    {
        // arrange
        var ct = TestContext.Current.CancellationToken;
        await using var server = new LoopbackHttpServer(
            (stream, _) => LoopbackHttpServer.WriteJsonResponse(stream, Answer));
        using var handler = new SocketsHttpHandler { MaxConnectionsPerServer = 1 };
        var pool = CreatePool(server.Uri, handler);
        var client = CreateClient(server.Uri, handler, pool);
        using var arena = new MemoryArena();
        var body = new TestRequestBody(static writer =>
        {
            writer.WriteStartArray();
            writer.WriteStringValue("b"u8);
            writer.WriteStringValue("c"u8);
            writer.WriteEndArray();
        });

        // act
        await ExecuteAsync(client, "{ a }", arena, ct);
        await client.TryExecuteBatchBodyAsync(body, arena, shape: null, ct);
        await client.TryExecuteBatchBodyAsync(body, arena, shape: null, ct);
        await ExecuteAsync(client, "{ d }", arena, ct);

        // assert
        GetBodies(server).MatchInlineSnapshots(
            ["""{"query":"{ a }"}""", """["b","c"]""", """["b","c"]""", """{"query":"{ d }"}"""]);
        Assert.Equal(1, server.AcceptedConnections);
    }

    [Fact]
    public async Task TryExecuteSingleAsync_Should_KeepOneConnection_When_ChunkedAnswerIsInvalid()
    {
        // arrange
        var ct = TestContext.Current.CancellationToken;
        await using var server = CreateServerWithFirstResponse(
            "HTTP/1.1 200 OK\r\n"
            + "Content-Type: application/json; charset=utf-8\r\n"
            + "Transfer-Encoding: chunked\r\n"
            + "\r\n"
            + "8\r\n{\"data\":\r\n0\r\n\r\n");
        using var handler = new SocketsHttpHandler { MaxConnectionsPerServer = 1 };
        var pool = CreatePool(server.Uri, handler);
        var client = CreateClient(server.Uri, handler, pool);
        using var arena = new MemoryArena();

        // act
        await Assert.ThrowsAnyAsync<JsonException>(
            () => ExecuteAsync(client, "{ a }", arena, ct));
        var next = await ExecuteAsync(client, "{ a }", arena, ct);

        // assert
        next.MatchInlineSnapshot(Answer);
        Assert.Equal(1, server.AcceptedConnections);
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
                LoopbackHttpServer.WriteJsonResponse(stream, Answer);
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
                LoopbackHttpServer.WriteJsonResponse(stream, Answer);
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
        var outcome = await client.TryExecuteSingleAsync(
            "{ x }"u8.ToArray(),
            VariableValues.Empty,
            null,
            arena,
            null,
            ct);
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
        var outcome = await client.TryExecuteSingleAsync(
            "{ x }"u8.ToArray(),
            VariableValues.Empty,
            null,
            arena,
            null,
            ct);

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

    [Theory]
    [InlineData(0, 1024, false, 2 * 1024)]
    [InlineData(0, 1024, true, 2 * 1024)]
    [InlineData(0, 3 * 1024, false, 8 * 1024)]
    [InlineData(0, 3 * 1024, true, 8 * 1024)]
    [InlineData(0, 7 * 1024, false, 8 * 1024)]
    [InlineData(0, 7 * 1024, true, 8 * 1024)]
    [InlineData(0, 80 * 1024, false, 2 * 1024)]
    [InlineData(0, 80 * 1024, true, 8 * 1024)]
    [InlineData(3 * 1024, 50, false, 4 * 1024)]
    [InlineData(9 * 1024, 50, false, 8 * 1024)]
    public async Task TryExecuteSingleAsync_Should_FitReceiveBufferToAnswers_When_ConnectionIsReused(
        int headerLength,
        int bodyLength,
        bool isChunked,
        int expectedBufferLength)
    {
        // arrange
        var answer = CreatePayload(bodyLength);
        var response = CreateResponse(answer, isChunked, headerLength: headerLength);

        // act
        var result = await ExecuteTwiceAsync(stream => stream.Write(response));

        // assert
        result.Answers.MatchInlineSnapshots([answer, answer]);
        Assert.Equal(expectedBufferLength, result.RecvBufferLength);
        Assert.Equal(1, result.AcceptedConnections);
    }

    [Theory]
    [InlineData("Content-Ty", 1024, 2 * 1024)]
    [InlineData("Content-Ty", 3 * 1024, 8 * 1024)]
    [InlineData("{", 1024, 2 * 1024)]
    [InlineData("{", 3 * 1024, 8 * 1024)]
    public async Task TryExecuteSingleAsync_Should_FitReceiveBufferToAnswers_When_ResponsePauses(
        string pauseAfter,
        int bodyLength,
        int expectedBufferLength)
    {
        // arrange
        var answer = CreatePayload(bodyLength);
        var response = CreateResponse(answer, isChunked: false);
        var split = response.AsSpan().IndexOf(Encoding.ASCII.GetBytes(pauseAfter))
            + pauseAfter.Length;

        // act
        var result = await ExecuteTwiceAsync(stream =>
        {
            stream.Write(response.AsSpan(0, split));
            Thread.Sleep(50);
            stream.Write(response.AsSpan(split));
        });

        // assert
        result.Answers.MatchInlineSnapshots([answer, answer]);
        Assert.Equal(expectedBufferLength, result.RecvBufferLength);
        Assert.Equal(1, result.AcceptedConnections);
    }

    [Fact]
    public async Task TryExecuteSingleAsync_Should_GrowReceiveBuffer_When_InterimResponseFillsIt()
    {
        // arrange
        const string end = "\r\n\r\n";
        var start = "HTTP/1.1 103 Early Hints\r\nX: ".PadRight((2 * 1024) - end.Length, 'x');
        byte[] response =
        [
            .. Encoding.ASCII.GetBytes(start + end),
            .. CreateResponse(Answer, isChunked: false)
        ];

        // act
        var result = await ExecuteTwiceAsync(stream => stream.Write(response));

        // assert
        result.Answers.MatchInlineSnapshots([Answer, Answer]);
        Assert.Equal(8 * 1024, result.RecvBufferLength);
        Assert.Equal(1, result.AcceptedConnections);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(10_000)]
    public async Task TryExecuteSingleAsync_Should_GrowReceiveBuffer_When_TrailersDoNotFit(
        int drainTimeoutInMilliseconds)
    {
        // arrange
        var answer = CreatePayload(1024);
        var receivedEnd = $"\r\n0\r\nX: {new string('t', 1536)}\r\n\r\n";

        // act
        var result = await ExecuteTwiceAsync(
            stream => WriteChunkedAnswer(stream, receivedEnd, answer),
            drainTimeoutInMilliseconds);

        // assert
        result.Answers.MatchInlineSnapshots([answer, answer]);
        Assert.Equal(8 * 1024, result.RecvBufferLength);
        Assert.Equal(1, result.AcceptedConnections);
    }

    [Theory]
    [InlineData("utf-8", true)]
    [InlineData("utf-8", null)]
    [InlineData("iso-8859-1", false)]
    [InlineData("iso-8859-1", true)]
    [InlineData("iso-8859-1", null)]
    public async Task TryExecuteSingleAsync_Should_ReadCompleteAnswer_When_ReceiveBufferGrows(
        string charset,
        bool? isChunked)
    {
        // arrange
        var ct = TestContext.Current.CancellationToken;
        var digits = string.Concat(Enumerable.Range(0, 1200).Select(i => i.ToString("D5")));
        var answer = $"{{\"data\":{{\"blob\":\"{digits}\"}}}}";
        await using var server = new LoopbackHttpServer((stream, _) =>
        {
            stream.Write(CreateResponse(answer, isChunked, charset));
            return isChunked is not null;
        });
        using var handler = new SocketsHttpHandler();
        var client = CreateClient(server.Uri, handler, CreatePool(server.Uri, handler));
        using var arena = new MemoryArena();

        // act
        var received = await ExecuteAsync(client, "{ a }", arena, ct);

        // assert
        received.MatchInlineSnapshot(answer);
    }

    [Theory]
    [InlineData(3 * 1024, 0)]
    [InlineData(1024, 1536)]
    [InlineData(50, 3 * 1024)]
    public async Task TryExecuteSingleAsync_Should_ReuseConnection_When_BufferGrowsBeforeEndOfAnswer(
        int bodyLength,
        int trailerLength)
    {
        // arrange
        var ct = TestContext.Current.CancellationToken;
        var answer = CreatePayload(bodyLength);
        using var allowEnd = new ManualResetEventSlim(false);
        await using var server = new LoopbackHttpServer((stream, request) =>
        {
            if (request.Contains("{ b }", StringComparison.Ordinal))
            {
                return LoopbackHttpServer.WriteJsonResponse(stream, Answer);
            }

            WriteChunkedAnswer(stream, receivedEnd: "\r\n0\r", answer);
            allowEnd.Wait(TimeSpan.FromSeconds(5));
            var delayedEnd = $"\nX: {new string('t', trailerLength)}\r\n\r\n";
            stream.Write(Encoding.ASCII.GetBytes(delayedEnd));
            return true;
        });
        using var handler = new SocketsHttpHandler
        {
            MaxConnectionsPerServer = 1,
            ResponseDrainTimeout = TimeSpan.FromSeconds(10)
        };
        var pool = CreatePool(server.Uri, handler);
        var client = CreateClient(server.Uri, handler, pool);
        using var arena1 = new MemoryArena();
        using var arena2 = new MemoryArena();

        // act
        var first = await ExecuteAsync(client, "{ a }", arena1, ct);
        allowEnd.Set();
        var second = await ExecuteAsync(client, "{ b }", arena2, ct);
        var connection = await pool.AcquireAsync(ct);

        // assert
        new[] { first, second }.MatchInlineSnapshots([answer, Answer]);
        Assert.Equal(8 * 1024, connection.RecvBuffer.Length);
        Assert.Equal(1, server.AcceptedConnections);
        pool.Discard(connection);
    }

    [Theory]
    [InlineData("")]
    [InlineData("HTTP/1.1 103 Early Hints\r\n\r\n")]
    public async Task TryExecuteSingleAsync_Should_FreeConnection_When_HeadersExceedLimit(
        string interimResponse)
    {
        // arrange
        var ct = TestContext.Current.CancellationToken;
        var response = CreateResponse(Answer, isChunked: false, headerLength: 64 * 1024);
        await using var server = CreateServerWithFirstResponse(
            interimResponse + Encoding.ASCII.GetString(response));
        using var handler = new SocketsHttpHandler { MaxConnectionsPerServer = 1 };
        var pool = CreatePool(server.Uri, handler);
        var client = CreateClient(server.Uri, handler, pool);
        using var arena = new MemoryArena();

        // act
        var exception = await Assert.ThrowsAsync<HttpRequestException>(
            () => ExecuteAsync(client, "{ a }", arena, ct));
        var next = await ExecuteAsync(client, "{ a }", arena, ct);

        // assert
        Assert.Equal(
            "The HTTP response headers exceeded the maximum allowed size.",
            exception.Message);
        next.MatchInlineSnapshot(Answer);
        Assert.Equal(2, server.AcceptedConnections);
        await AssertSingleConnectionAsync(pool, ct);
    }

    [Fact]
    public async Task TryExecuteSingleAsync_Should_UseNewConnection_When_EndIsDelayedWithoutDrainTime()
    {
        // arrange
        var ct = TestContext.Current.CancellationToken;
        using var allowEnd = new ManualResetEventSlim(false);
        await using var server = new LoopbackHttpServer((stream, request) =>
        {
            if (!request.Contains("{ a }", StringComparison.Ordinal))
            {
                return LoopbackHttpServer.WriteJsonResponse(stream, Answer);
            }

            WriteChunkedAnswer(stream, receivedEnd: "\r\n");
            allowEnd.Wait(TimeSpan.FromSeconds(5));
            stream.Write("0\r\n\r\n"u8);
            return true;
        });
        using var handler = new SocketsHttpHandler
        {
            MaxConnectionsPerServer = 1,
            ResponseDrainTimeout = TimeSpan.Zero
        };
        var pool = CreatePool(server.Uri, handler);
        var client = CreateClient(server.Uri, handler, pool);
        using var arena1 = new MemoryArena();
        using var arena2 = new MemoryArena();

        // act
        var first = await ExecuteAsync(client, "{ a }", arena1, ct);
        allowEnd.Set();
        var second = await ExecuteAsync(client, "{ b }", arena2, ct);

        // assert
        new[] { first, second }.MatchInlineSnapshots([Answer, Answer]);
        Assert.Equal(2, server.AcceptedConnections);
        await AssertSingleConnectionAsync(pool, ct);
    }

    [Fact]
    public async Task TryExecuteBatchBodyAsync_Should_SendCompleteBodies_When_FirstSendIsSuspended()
    {
        // arrange
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(10));
        var ct = cts.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Server.ReceiveBufferSize = 4 * 1024;
        listener.Start();
        var uri = new Uri($"http://{listener.LocalEndpoint}/graphql");
        using var handler = new SocketsHttpHandler { MaxConnectionsPerServer = 2 };
        var pool = CreatePool(uri, handler);
        var client = CreateClient(uri, handler, pool);
        using var arena1 = new MemoryArena();
        using var arena2 = new MemoryArena();
        var body1 = $"\"{new string('a', 1000)}\"";
        var body2 = $"\"{new string('b', 1000)}\"";
        var connection1 = await pool.AcquireAsync(ct);
        await using var stream1 = new NetworkStream(
            await listener.AcceptSocketAsync(ct),
            ownsSocket: true);
        var connection2 = await pool.AcquireAsync(ct);
        await using var stream2 = new NetworkStream(
            await listener.AcceptSocketAsync(ct),
            ownsSocket: true);
        // One byte ends the receive that each connection has started.
        await stream1.WriteAsync(new byte[1], ct);
        await connection1.TakeReceive();
        await stream2.WriteAsync(new byte[1], ct);
        await connection2.TakeReceive();
        await FillSendBufferAsync(connection1.Socket, ct);
        // The connection that is returned last is handed out first.
        pool.Return(connection2);
        pool.Return(connection1);
        var writers = new List<JsonWriter>();

        // act
        // Both connections are open, so this thread writes both requests.
        var first = client
            .TryExecuteBatchBodyAsync(CreateRequestBody(body1), arena1, shape: null, ct)
            .AsTask();
        var second = client
            .TryExecuteBatchBodyAsync(CreateRequestBody(body2), arena2, shape: null, ct)
            .AsTask();
        var received2 = await ReadRequestBodyAsync(stream2, ct);
        LoopbackHttpServer.WriteJsonResponse(stream2, Answer);
        await second;
        var received1 = await ReadRequestBodyAsync(stream1, ct);
        LoopbackHttpServer.WriteJsonResponse(stream1, Answer);
        await first;

        // assert
        // The second request would get the buffer of the first one if that was already sent.
        Assert.Equal(2, writers.Count);
        Assert.NotSame(writers[0], writers[1]);
        new[] { received1, received2 }.MatchInlineSnapshots([body1, body2]);

        TestRequestBody CreateRequestBody(string json)
            => new(writer =>
            {
                writers.Add(writer);
                writer.WriteRawValue(Encoding.ASCII.GetBytes(json));
            });
    }

    [Fact]
    public async Task TryExecuteBatchBodyAsync_Should_DropSendBuffer_When_SendIsCanceled()
    {
        // arrange
        var ct = TestContext.Current.CancellationToken;
        await using var server = new LoopbackHttpServer(
            (stream, _) => LoopbackHttpServer.WriteJsonResponse(stream, Answer));
        using var handler = new SocketsHttpHandler { MaxConnectionsPerServer = 1 };
        var pool = CreatePool(server.Uri, handler);
        var client = CreateClient(server.Uri, handler, pool);
        using var arena = new MemoryArena();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        JsonWriter? canceledWriter = null;
        var body = new TestRequestBody(writer =>
        {
            canceledWriter = writer;
            writer.WriteStringValue("b"u8);
            cts.Cancel();
        });
        await ExecuteAsync(client, "{ a }", arena, ct);

        // act
        // The connection is open, so this thread writes the request and rents the next buffer.
        var canceled = client
            .TryExecuteBatchBodyAsync(body, arena, shape: null, cts.Token)
            .AsTask();
        var nextWriter = DirectHttp11SendBuffer.Rent().ResetWriter();

        // assert
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceled);
        Assert.NotNull(canceledWriter);
        Assert.NotSame(canceledWriter, nextWriter);
    }

    [Fact]
    public void Rent_Should_WriteNullFields_When_PreviousRequestIgnoredThem()
    {
        // arrange
        var previous = DirectHttp11SendBuffer.Rent();
        previous.ResetWriter().NullIgnoreCondition = JsonNullIgnoreCondition.FieldsAndLists;
        DirectHttp11SendBuffer.Return(previous);

        // act
        var next = DirectHttp11SendBuffer.Rent();
        var writer = next.ResetWriter();
        writer.WriteStartObject();
        writer.WritePropertyName("a"u8);
        writer.WriteNullValue();
        writer.WriteEndObject();

        // assert
        Assert.Same(previous, next);
        Encoding.UTF8.GetString(next.WrittenSpan).MatchInlineSnapshot("""{"a":null}""");
    }

    [Fact]
    public void Return_Should_KeepArrayOfSmallerRequests_When_RequestWasLarge()
    {
        // arrange
        var first = WriteRequest(6 * 1024);

        // act
        var large = WriteRequest(10 * 1024);
        var next = WriteRequest(6 * 1024);

        // assert
        Assert.NotSame(first, large);
        Assert.Same(first, next);

        static byte[] WriteRequest(int bodyLength)
        {
            var buffer = DirectHttp11SendBuffer.Rent();
            var bodyStart = buffer.BeginBody(prefixLength: 0, propagatedHeadersLength: 0);
            buffer.GetSpan(bodyLength);
            buffer.Advance(bodyLength);
            buffer.FinalizeRequest([], default, bodyStart);
            MemoryMarshal.TryGetArray(buffer.Payload, out var segment);
            DirectHttp11SendBuffer.Return(buffer);
            return segment.Array!;
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("ab")]
    [InlineData("abcdef")]
    public void FinalizeRequest_Should_Throw_When_PropagatedHeadersChangedLength(string value)
    {
        // arrange
        var headers = new Dictionary<string, StringValues> { ["X-User"] = "abcd" };
        var entry = new DirectHttp11HeaderPropagator.Entry(
            capturedName: "X-User",
            outboundName: "X-User",
            outboundPrefix: "X-User: "u8.ToArray());
        var prepared = new DirectHttp11HeaderPropagator.PreparedHeaders(
            [entry],
            headers,
            byteCount: "X-User: abcd\r\n".Length);
        var previous = DirectHttp11SendBuffer.Rent();
        previous.FinalizeRequest([], in prepared, previous.BeginBody(0, prepared.ByteCount));
        DirectHttp11SendBuffer.Return(previous);
        var buffer = DirectHttp11SendBuffer.Rent();
        var bodyStart = buffer.BeginBody(prefixLength: 0, prepared.ByteCount);
        headers["X-User"] = value;

        // act
        var exception = Assert.Throws<InvalidOperationException>(
            () => buffer.FinalizeRequest([], in prepared, bodyStart));

        // assert
        Assert.Equal(
            "The propagated headers changed while the request was being prepared.",
            exception.Message);
        Assert.Same(previous, buffer);
        Assert.True(buffer.Payload.IsEmpty);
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

    private static IEnumerable<string> GetBodies(LoopbackHttpServer server)
        => server.CapturedRequests.Select(static request => request.Split("\r\n\r\n")[1]);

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

    /// <summary>
    /// Sends two requests that get the same response through a pool with one connection. Returns
    /// the answers, the length of the receive buffer that the connection keeps, and the number of
    /// connections that were opened.
    /// </summary>
    private static async Task<(
        string[] Answers,
        int RecvBufferLength,
        int AcceptedConnections)>
        ExecuteTwiceAsync(
            Action<NetworkStream> writeResponse,
            int drainTimeoutInMilliseconds = 10_000)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = new LoopbackHttpServer((stream, _) =>
        {
            writeResponse(stream);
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

        var first = await ExecuteAsync(client, "{ a }", arena1, ct);
        var second = await ExecuteAsync(client, "{ a }", arena2, ct);
        var connection = await pool.AcquireAsync(ct)
            .AsTask()
            .WaitAsync(TimeSpan.FromSeconds(5), ct);

        pool.Discard(connection);

        return ([first, second], connection.RecvBuffer.Length, server.AcceptedConnections);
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
                LoopbackHttpServer.WriteJsonResponse(stream, Answer);
            }

            return true;
        });
    }

    /// <summary>
    /// Writes the answer as one chunk. The given end starts with the line break after its data.
    /// </summary>
    private static void WriteChunkedAnswer(
        NetworkStream stream,
        string receivedEnd,
        string answer = Answer)
        => stream.Write(
            Encoding.ASCII.GetBytes(
                "HTTP/1.1 200 OK\r\n"
                + "Content-Type: application/json; charset=utf-8\r\n"
                + "Transfer-Encoding: chunked\r\n"
                + "\r\n"
                + $"{answer.Length:x}\r\n{answer}{receivedEnd}"));

    /// <summary>
    /// Creates a response with chunks of 500 bytes, with a declared length, or, when
    /// <paramref name="isChunked"/> is <see langword="null"/>, one that ends with the connection.
    /// </summary>
    private static byte[] CreateResponse(
        string json,
        bool? isChunked,
        string charset = "utf-8",
        int headerLength = 0)
    {
        var response = new StringBuilder("HTTP/1.1 200 OK\r\n")
            .Append($"Content-Type: application/json; charset={charset}\r\n")
            .Append($"X: {new string('h', headerLength)}\r\n");

        if (isChunked is true)
        {
            response.Append("Transfer-Encoding: chunked\r\n\r\n");

            foreach (var chunk in json.Chunk(500))
            {
                response.Append($"{chunk.Length:x}\r\n").Append(chunk).Append("\r\n");
            }

            response.Append("0\r\n\r\n");
        }
        else
        {
            if (isChunked is false)
            {
                response.Append($"Content-Length: {json.Length}\r\n");
            }

            response.Append("\r\n").Append(json);
        }

        return Encoding.ASCII.GetBytes(response.ToString());
    }

    /// <summary>
    /// Sends filler bytes until the socket accepts no more of them, also after a pause.
    /// </summary>
    private static async Task FillSendBufferAsync(
        Socket socket,
        CancellationToken cancellationToken)
    {
        var filler = new byte[256];
        filler.AsSpan().Fill((byte)'#');
        socket.SendBufferSize = 4 * 1024;
        socket.Blocking = false;
        var isFull = false;

        while (!isFull)
        {
            await Task.Delay(50, cancellationToken);
            isFull = true;

            while (socket.Send(filler, 0, filler.Length, SocketFlags.None, out _) > 0)
            {
                isFull = false;
            }
        }
    }

    /// <summary>
    /// Reads one request behind any filler bytes and returns its body.
    /// </summary>
    private static async Task<string> ReadRequestBodyAsync(
        NetworkStream stream,
        CancellationToken cancellationToken)
    {
        var buffer = new byte[16 * 1024];
        var request = "";

        while (true)
        {
            var count = await stream.ReadAsync(buffer, cancellationToken);
            Assert.NotEqual(0, count);
            request = (request + Encoding.ASCII.GetString(buffer, 0, count)).TrimStart('#');
            var parts = request.Split("\r\n\r\n");

            if (parts.Length == 2
                && parts[1].Length >= int.Parse(parts[0].Split("Content-Length: ")[1]))
            {
                return parts[1];
            }
        }
    }

    private static DirectHttp11Pool CreatePool(Uri uri, SocketsHttpHandler handler)
        => new(new DirectHttp11PoolKey(
            uri.IdnHost,
            uri.Port,
            handler.MaxConnectionsPerServer,
            handler.ConnectTimeout,
            handler.PooledConnectionLifetime,
            handler.PooledConnectionIdleTimeout));

    private static string CreatePayload(int length)
    {
        const string start = "{\"data\":{\"blob\":\"";
        const string end = "\"}}";
        return start + new string('x', length - start.Length - end.Length) + end;
    }

    private static void WriteChunk(NetworkStream stream, byte[] payload, string extension = "")
    {
        var header = Encoding.ASCII.GetBytes($"{payload.Length:x}{extension}\r\n");
        stream.Write(header);
        stream.Write(payload);
        stream.Write("\r\n"u8);
    }

    private sealed class TestRequestBody(Action<JsonWriter> write) : IRequestBody
    {
        public void WriteTo(JsonWriter writer) => write(writer);
    }

    private sealed class PassThroughDelegatingHandler(HttpMessageHandler inner) : DelegatingHandler(inner);
}
