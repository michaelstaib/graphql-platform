using System.Net;
using System.Net.Sockets;
using System.Text;
using HotChocolate.Buffers;
using HotChocolate.Fusion.Execution;
using HotChocolate.Fusion.Text.Json;

namespace HotChocolate.Fusion.Transport.Http;

public sealed class DirectHttp11ClientTests
{
    private const string DefaultAccept = "application/graphql-response+json; charset=utf-8, application/json; charset=utf-8";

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
        using var pool = CreatePool(server.Uri, handler);
        var client = DirectHttp11Client.TryCreate(handler, server.Uri, DefaultAccept, DefaultAccept, _ => pool)!;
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
        using var pool = CreatePool(server.Uri, handler);
        var client = DirectHttp11Client.TryCreate(handler, server.Uri, DefaultAccept, DefaultAccept, _ => pool)!;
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
        using var pool = CreatePool(server.Uri, handler);
        var client = DirectHttp11Client.TryCreate(
            handler, server.Uri, DefaultAccept, DefaultAccept, _ => pool)!;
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
        using var pool = CreatePool(server.Uri, handler);
        var client = DirectHttp11Client.TryCreate(
            handler, server.Uri, DefaultAccept, DefaultAccept, _ => pool)!;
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

        using var handler = new SocketsHttpHandler();
        using var pool = CreatePool(server.Uri, handler);
        var client = DirectHttp11Client.TryCreate(handler, server.Uri, DefaultAccept, DefaultAccept, _ => pool)!;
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

    [Fact]
    public async Task TryExecuteSingleAsync_Should_RetryOnFreshConnection_When_PooledConnectionClosesIdle()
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
            // pools it and hits EOF on reuse.
            return false;
        });

        using var handler = new SocketsHttpHandler();
        using var pool = CreatePool(server.Uri, handler);
        var client = DirectHttp11Client.TryCreate(handler, server.Uri, DefaultAccept, DefaultAccept, _ => pool)!;
        using var arena1 = new MemoryArena();
        using var arena2 = new MemoryArena();

        // act
        var first = await client.TryExecuteSingleAsync("{ n }"u8.ToArray(), VariableValues.Empty, null, arena1, null, ct);
        await Task.Delay(25, ct);
        var second = await client.TryExecuteSingleAsync("{ n }"u8.ToArray(), VariableValues.Empty, null, arena2, null, ct);

        // assert
        Assert.Equal("""{"data":{"n":1}}""", first.Document!.Root.ToString());
        Assert.Equal("""{"data":{"n":2}}""", second.Document!.Root.ToString());
        Assert.Equal(2, server.AcceptedConnections);
    }

    [Fact]
    public async Task TryExecuteSingleAsync_Should_ReturnFallback_When_ServerRespondsWithRedirect()
    {
        // arrange
        var ct = TestContext.Current.CancellationToken;
        await using var server = new LoopbackHttpServer((stream, _) =>
        {
            const string response =
                "HTTP/1.1 307 Temporary Redirect\r\n"
                + "Location: /graphql-v2\r\n"
                + "Content-Length: 0\r\n"
                + "\r\n";
            stream.Write(Encoding.ASCII.GetBytes(response));
            return false;
        });

        using var handler = new SocketsHttpHandler();
        using var pool = CreatePool(server.Uri, handler);
        var client = DirectHttp11Client.TryCreate(handler, server.Uri, DefaultAccept, DefaultAccept, _ => pool)!;
        using var arena = new MemoryArena();

        // act
        var outcome = await client.TryExecuteSingleAsync("{ x }"u8.ToArray(), VariableValues.Empty, null, arena, null, ct);

        // assert
        Assert.False(outcome.Handled);
        Assert.Null(outcome.Document);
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
        using var pool = CreatePool(server.Uri, handler);
        var client = DirectHttp11Client.TryCreate(handler, server.Uri, DefaultAccept, DefaultAccept, _ => pool)!;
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
        using var pool = CreatePool(server.Uri, handler);
        var client = DirectHttp11Client.TryCreate(handler, server.Uri, DefaultAccept, DefaultAccept, _ => pool)!;
        using var arena = new MemoryArena();

        // act
        var outcome = await client.TryExecuteSingleAsync("{ x }"u8.ToArray(), VariableValues.Empty, null, arena, null, ct);

        // assert
        Assert.True(outcome.Handled);
        Assert.Equal("""{"errors":[{"message":"bad query"}]}""", outcome.Document!.Root.ToString());
    }

    [Fact]
    public async Task TryExecuteSingleAsync_Should_ReturnBeforeDelayedFinalChunkAndReuseSocket_When_ServerSplitsChunkedTerminator()
    {
        // arrange
        var ct = TestContext.Current.CancellationToken;
        var body = """{"data":{"fast":true}}"""u8.ToArray();
        using var allowFinalChunk = new ManualResetEventSlim(false);
        var finalChunkSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var server = new LoopbackHttpServer((stream, _) =>
        {
            const string headers =
                "HTTP/1.1 200 OK\r\n"
                + "Content-Type: application/graphql-response+json; charset=utf-8\r\n"
                + "Transfer-Encoding: chunked\r\n"
                + "\r\n";
            stream.Write(Encoding.ASCII.GetBytes(headers));
            WriteChunk(stream, body);
            stream.Flush();

            allowFinalChunk.Wait(TimeSpan.FromSeconds(5));
            stream.Write("0\r\n\r\n"u8);
            stream.Flush();
            finalChunkSent.TrySetResult();
            return true;
        });

        using var handler = new SocketsHttpHandler();
        using var pool = CreatePool(server.Uri, handler);
        var client = DirectHttp11Client.TryCreate(handler, server.Uri, DefaultAccept, DefaultAccept, _ => pool)!;
        using var arena1 = new MemoryArena();
        using var arena2 = new MemoryArena();

        // act
        var first = await client.TryExecuteSingleAsync("{ fast }"u8.ToArray(), VariableValues.Empty, null, arena1, null, ct);
        var returnedBeforeTerminator = !finalChunkSent.Task.IsCompleted;
        allowFinalChunk.Set();
        await finalChunkSent.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        await Task.Delay(50, ct);
        var second = await client.TryExecuteSingleAsync("{ fast }"u8.ToArray(), VariableValues.Empty, null, arena2, null, ct);

        // assert
        Assert.True(returnedBeforeTerminator);
        Assert.Equal("""{"data":{"fast":true}}""", first.Document!.Root.ToString());
        Assert.Equal("""{"data":{"fast":true}}""", second.Document!.Root.ToString());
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
            static key => new DirectHttp11Pool(key));

        // assert
        Assert.Null(client);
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

    private sealed class PassThroughDelegatingHandler(HttpMessageHandler inner) : DelegatingHandler(inner);
}
