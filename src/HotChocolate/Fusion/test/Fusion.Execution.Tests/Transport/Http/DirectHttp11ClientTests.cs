using System.Buffers;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using HotChocolate.Buffers;
using HotChocolate.Fusion.Execution;
using HotChocolate.Fusion.Text.Json;
using HotChocolate.Language;
using HotChocolate.Text.Json;
using Microsoft.AspNetCore.HeaderPropagation;
using Microsoft.Extensions.Primitives;

namespace HotChocolate.Fusion.Transport.Http;

public sealed class DirectHttp11ClientTests
{
    private const string DefaultAccept =
        "application/graphql-response+json; charset=utf-8, application/json; charset=utf-8";
    private const string BatchingAccept = "application/jsonl; charset=utf-8";
    private const string Answer = """{"data":{"a":1}}""";

    [Theory]
    [InlineData("{ a }", null, null, 17, """{"query":"{ a }"}""")]
    [InlineData("{ a }", null, """{"id":1}""", 38, """{"query":"{ a }","variables":{"id":1}}""")]
    [InlineData(
        "{ a }",
        ErrorHandlingMode.Null,
        null,
        34,
        """{"query":"{ a }","onError":"NULL"}""")]
    [InlineData(
        "{ a }",
        ErrorHandlingMode.Propagate,
        """{"id":1}""",
        60,
        """{"query":"{ a }","onError":"PROPAGATE","variables":{"id":1}}""")]
    [InlineData("", null, null, 2, "{}")]
    [InlineData("", ErrorHandlingMode.Null, null, 18, """{"onError":"NULL"}""")]
    [InlineData("", null, """{"id":1}""", 22, """{"variables":{"id":1}}""")]
    [InlineData(
        "",
        ErrorHandlingMode.Null,
        """{"id":1}""",
        39,
        """{"onError":"NULL","variables":{"id":1}}""")]
    [InlineData(
        "{ a(b: \"c\") }",
        ErrorHandlingMode.Null,
        """{"id":1}""",
        65,
        """{"query":"{ a(b: \"c\") }","onError":"NULL","variables":{"id":1}}""")]
    [InlineData("\\\r\n\t", null, null, 20, """{"query":"\\\r\n\t"}""")]
    [InlineData("{ \u00E9 }", null, null, 18, "{\"query\":\"{ \u00E9 }\"}")]
    [InlineData("{ \uD83D\uDE00 }", null, null, 28, """{"query":"{ \uD83D\uDE00 }"}""")]
    public async Task TryExecuteSingleAsync_Should_SendCompleteRequest_When_BodyPartsVary(
        string query,
        ErrorHandlingMode? onError,
        string? variables,
        int expectedLength,
        string expectedBody)
    {
        // arrange
        var values = variables is null
            ? VariableValues.Empty
            : CreateVariables(new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes(variables)));

        // act
        var request = await SendAsync(query, values, onError, propagatedHeaders: null);

        // assert
        Assert.Equal(CreateRequest(expectedLength, expectedBody), request);
    }

    [Fact]
    public async Task TryExecuteSingleAsync_Should_SendCompleteRequest_When_VariablesLieInTwoChunks()
    {
        // arrange
        var first = new MemorySequenceSegment("""{"id":"""u8.ToArray());
        var last = first.Append("1}"u8.ToArray());
        var variables = CreateVariables(
            new ReadOnlySequence<byte>(first, 0, last, last.Memory.Length));

        // act
        var request = await SendAsync(
            "{ a }",
            variables,
            onError: null,
            propagatedHeaders: null);

        // assert
        Assert.Equal(
            CreateRequest(38, """{"query":"{ a }","variables":{"id":1}}"""),
            request);
    }

    [Fact]
    public async Task TryExecuteBatchBodyAsync_Should_SendCompleteRequest_When_BodyIsBatch()
    {
        // arrange
        var ct = TestContext.Current.CancellationToken;
        await using var server = new LoopbackHttpServer(
            (stream, _) => LoopbackHttpServer.WriteJsonResponse(stream, Answer));
        using var handler = new SocketsHttpHandler();
        var client = CreateClient(server.Uri, handler, CreatePool(server.Uri, handler));
        using var arena = new MemoryArena();
        var body = new TestRequestBody(static writer =>
        {
            writer.WriteStartArray();
            writer.WriteStringValue("b"u8);
            writer.WriteStringValue("c"u8);
            writer.WriteEndArray();
        });

        // act
        await client.TryExecuteBatchBodyAsync(body, arena, shape: null, ct);

        // assert
        Assert.Equal(
            CreateRequest(9, """["b","c"]""", accept: BatchingAccept),
            GetRequest(server));
    }

    // Both captured headers are sent as X-Out, and the first one that has a value wins.
    [Theory]
    [InlineData(null, null, "")]
    [InlineData(new[] { "a" }, null, "X-Out: a\r\n")]
    [InlineData(new[] { "a" }, new[] { "b" }, "X-Out: a\r\n")]
    [InlineData(null, new[] { "b" }, "X-Out: b\r\n")]
    [InlineData(new[] { "" }, new[] { "b" }, "X-Out: b\r\n")]
    [InlineData(new[] { "a", "b" }, null, "X-Out: a, b\r\n")]
    [InlineData(new[] { "a\tb" }, null, "X-Out: a\tb\r\n")]
    public async Task TryExecuteSingleAsync_Should_SendPropagatedHeaders_When_HeadersAreCaptured(
        string[]? first,
        string[]? second,
        string expectedHeaders)
    {
        // arrange
        var headers = new Dictionary<string, StringValues>();

        if (first is not null)
        {
            headers["X-A"] = first;
        }

        if (second is not null)
        {
            headers["X-B"] = second;
        }

        // act
        var request = await SendAsync("{ a }", VariableValues.Empty, onError: null, headers);

        // assert
        Assert.Equal(CreateRequest(17, """{"query":"{ a }"}""", expectedHeaders), request);
    }

    // X-A and X-B are both sent as X-R, and X-B is also sent as X-S.
    [Theory]
    [InlineData(new[] { "a" }, null, "X-R: a")]
    [InlineData(null, new[] { "b" }, "X-R: b|X-S: b")]
    [InlineData(new[] { "a" }, new[] { "b" }, "X-R: a|X-S: b")]
    [InlineData(new[] { "a", "c" }, new[] { "b", "d" }, "X-R: a, c|X-S: b, d")]
    public async Task TryExecuteSingleAsync_Should_SendHeadersOfHttpClient_When_EntriesShareNames(
        string[]? first,
        string[]? second,
        string expectedHeaders)
    {
        // arrange
        var ct = TestContext.Current.CancellationToken;
        var headers = new Dictionary<string, StringValues>();

        if (first is not null)
        {
            headers["X-A"] = first;
        }

        if (second is not null)
        {
            headers["X-B"] = second;
        }

        await using var server = new LoopbackHttpServer(
            (stream, _) => LoopbackHttpServer.WriteJsonResponse(stream, Answer));
        using var sockets = new SocketsHttpHandler();
        var propagation = new HeaderPropagationValues { Headers = headers };
        using var handler = CreatePropagationHandler(
            sockets,
            propagation,
            ("X-A", "X-R"),
            ("X-B", "X-R"),
            ("X-B", "X-S"));
        var client = CreateClient(server.Uri, handler, CreatePool(server.Uri, sockets));
        using var httpClient = new HttpClient(handler, disposeHandler: false);
        using var arena = new MemoryArena();

        // act
        await ExecuteAsync(client, "{ a }", arena, ct);
        using var content = new StringContent("{}");
        using var response = await httpClient.PostAsync(server.Uri, content, ct);

        // assert
        var sentHeaders = server.CapturedRequests.Select(
            static request => string.Join(
                '|',
                request
                    .Split("\r\n")
                    .Where(line => line.StartsWith("X-", StringComparison.Ordinal))));
        Assert.Equal([expectedHeaders, expectedHeaders], sentHeaders);
    }

    [Theory]
    [InlineData("Cookie")]
    [InlineData("User-Agent")]
    public async Task TryExecuteSingleAsync_Should_ReturnFallbackUnsent_When_HeaderHasOwnSeparator(
        string outboundName)
    {
        // arrange
        await using var server = new LoopbackHttpServer(
            (stream, _) => LoopbackHttpServer.WriteJsonResponse(stream, Answer));
        using var sockets = new SocketsHttpHandler();
        string[] values = ["a", "b"];
        var propagation = new HeaderPropagationValues
        {
            Headers = new Dictionary<string, StringValues> { ["X-A"] = values }
        };
        using var handler = CreatePropagationHandler(sockets, propagation, ("X-A", outboundName));
        var client = CreateClient(server.Uri, handler, CreatePool(server.Uri, sockets));
        using var arena = new MemoryArena();

        // act
        var outcome = await client.TryExecuteSingleAsync(
            "{ a }"u8.ToArray(),
            VariableValues.Empty,
            onError: null,
            arena,
            shape: null,
            TestContext.Current.CancellationToken);

        // assert
        Assert.False(outcome.Handled);
        Assert.Equal(0, server.AcceptedConnections);
    }

    [Fact]
    public async Task TryExecuteSingleAsync_Should_SendPropagatedHeaders_When_HeadExceedsFirstBuffer()
    {
        // arrange
        string[] values = [new string('v', 9 * 1024), new string('w', 3 * 1024)];
        var headers = new Dictionary<string, StringValues> { ["X-A"] = values };

        // act
        var request = await SendAsync("{ a }", VariableValues.Empty, onError: null, headers);

        // assert
        Assert.Equal(
            CreateRequest(17, """{"query":"{ a }"}""", $"X-Out: {values[0]}, {values[1]}\r\n"),
            request);
    }

    [Theory]
    [InlineData(7, new[] { 9 * 1024, 9 * 1024 })]
    [InlineData(9 * 1024, new[] { 9 * 1024 })]
    public void TryWriteHeaders_Should_AllocateOneArray_When_HeadersExceedRetainedBuffer(
        int pathLength,
        int[] valueLengths)
    {
        // arrange
        var values = valueLengths.Select(static length => new string('v', length)).ToArray();
        using var sockets = new SocketsHttpHandler();
        var propagation = new HeaderPropagationValues();
        using var handler = CreatePropagationHandler(sockets, propagation);
        var uri = new Uri("http://127.0.0.1:5000/" + new string('p', pathLength));
        var client = CreateClient(uri, handler, CreatePool(uri, sockets));
        IDictionary<string, StringValues>? headers =
            new Dictionary<string, StringValues> { ["X-A"] = values };
        DirectHttp11SendBuffer.Return(client.TryWriteHeaders(batch: null, ref headers)!);

        // act
        var before = GC.GetAllocatedBytesForCurrentThread();
        DirectHttp11SendBuffer.Return(client.TryWriteHeaders(batch: null, ref headers)!);
        var allocatedBytes = GC.GetAllocatedBytesForCurrentThread() - before;

        // assert
        Assert.InRange(allocatedBytes, 16 * 1024, 33 * 1024);
    }

    [Theory]
    [InlineData(7)]
    [InlineData(9 * 1024)]
    public async Task TryExecuteSingleAsync_Should_AllocateNothing_When_HeaderIsNotAllowed(
        int pathLength)
    {
        // arrange
        var ct = TestContext.Current.CancellationToken;
        using var sockets = new SocketsHttpHandler();
        var propagation = new HeaderPropagationValues();
        using var handler = CreatePropagationHandler(sockets, propagation);
        var uri = new Uri("http://127.0.0.1:5000/" + new string('p', pathLength));
        var client = CreateClient(uri, handler, CreatePool(uri, sockets));
        using var arena = new MemoryArena();
        var query = "{ a }"u8.ToArray();
        string[] values = ["\u007F" + new string('v', 9 * 1024)];
        propagation.Headers = new Dictionary<string, StringValues> { ["X-A"] = values };
        await client.TryExecuteSingleAsync(query, VariableValues.Empty, null, arena, null, ct);

        // act
        var before = GC.GetAllocatedBytesForCurrentThread();
        var call = client.TryExecuteSingleAsync(query, VariableValues.Empty, null, arena, null, ct);
        var allocatedBytes = GC.GetAllocatedBytesForCurrentThread() - before;

        // assert
        Assert.False((await call).Handled);
        Assert.Equal(0, allocatedBytes);
    }

    // The text or the variables still fit into 16 KiB, but not what follows them.
    [Theory]
    [InlineData(false, (16 * 1024) + 1)]
    [InlineData(false, (16 * 1024) + 2)]
    [InlineData(true, (16 * 1024) + 1)]
    public void WriteBody_Should_AllocateOneArray_When_BodyEndsBehindBufferSize(
        bool hasVariables,
        int requestLength)
    {
        // arrange
        using var handler = new SocketsHttpHandler();
        var uri = new Uri("http://127.0.0.1:5000/graphql");
        var client = CreateClient(uri, handler, CreatePool(uri, handler));
        var frameLength = WriteRequest("1"u8.ToArray()) - 1;
        var content = new byte[requestLength - frameLength];
        content.AsSpan().Fill((byte)'1');

        // act
        var before = GC.GetAllocatedBytesForCurrentThread();
        var writtenLength = WriteRequest(content);
        var allocatedBytes = GC.GetAllocatedBytesForCurrentThread() - before;

        // assert
        Assert.Equal(requestLength, writtenLength);
        Assert.InRange(allocatedBytes, 0, 33 * 1024);

        int WriteRequest(byte[] value)
        {
            IDictionary<string, StringValues>? headers = null;
            var buffer = client.TryWriteHeaders(batch: null, ref headers)!;
            DirectHttp11Client.WriteBody(
                buffer,
                batch: null,
                hasVariables ? ReadOnlyMemory<byte>.Empty : value,
                hasVariables
                    ? JsonSegment.Create(new ReadOnlySequence<byte>(value))
                    : JsonSegment.Empty,
                onError: null);
            var length = buffer.Length;
            DirectHttp11SendBuffer.Return(buffer);
            return length;
        }
    }

    [Theory]
    [InlineData(false, "b")]
    [InlineData(true, null)]
    [InlineData(true, "\n")]
    [InlineData(true, "\u007F")]
    [InlineData(true, "\u00E9")]
    public async Task TryExecuteSingleAsync_Should_ReturnFallbackUnsent_When_HeadersCannotBeWritten(
        bool isCaptured,
        string? value)
    {
        // arrange
        var ct = TestContext.Current.CancellationToken;
        await using var server = new LoopbackHttpServer(
            (stream, _) => LoopbackHttpServer.WriteJsonResponse(stream, Answer));
        using var sockets = new SocketsHttpHandler();
        var propagation = new HeaderPropagationValues();
        using var handler = CreatePropagationHandler(sockets, propagation);
        var client = CreateClient(server.Uri, handler, CreatePool(server.Uri, sockets));
        using var arena = new MemoryArena();
        string?[] captured = ["a", value];
        propagation.Headers = isCaptured
            ? new Dictionary<string, StringValues> { ["X-A"] = captured }
            : null;

        // act
        var outcome = await client.TryExecuteSingleAsync(
            "{ a }"u8.ToArray(),
            VariableValues.Empty,
            onError: null,
            arena,
            shape: null,
            ct);
        var acceptedConnections = server.AcceptedConnections;
        propagation.Headers = new Dictionary<string, StringValues> { ["X-A"] = "c" };
        await ExecuteAsync(client, "{ b }", arena, ct);

        // assert
        Assert.False(outcome.Handled);
        Assert.Equal(0, acceptedConnections);
        Assert.Equal(
            CreateRequest(17, """{"query":"{ b }"}""", "X-Out: c\r\n"),
            GetRequest(server));
    }

    [Fact]
    public async Task TryExecuteSingleAsync_Should_SendCompleteRequest_When_ServerReadsLate()
    {
        // arrange
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(10));
        var ct = cts.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var uri = new Uri($"http://{listener.LocalEndpoint}/graphql");
        using var handler = new SocketsHttpHandler();
        var client = CreateClient(uri, handler, CreatePool(uri, handler));
        using var arena = new MemoryArena();
        // The request is larger than what the socket buffers hold.
        var query = string.Concat(Enumerable.Range(0, 2_000_000).Select(i => i.ToString("D8")));
        var body = $$"""{"query":"{{query}}"}""";
        var expected = CreateRequest(body.Length, body)
            .Replace("localhost", uri.Authority, StringComparison.Ordinal);
        var received = new byte[expected.Length];

        // act
        var answer = ExecuteAsync(client, query, arena, ct);
        await using var stream = new NetworkStream(
            await listener.AcceptSocketAsync(ct),
            ownsSocket: true);
        await Task.Delay(50, ct);
        await stream.ReadExactlyAsync(received, ct);
        LoopbackHttpServer.WriteJsonResponse(stream, Answer);

        // assert
        (await answer).MatchInlineSnapshot(Answer);
        Assert.Equal(expected, Encoding.ASCII.GetString(received));
    }

    [Fact]
    public async Task TryExecuteSingleAsync_Should_SendOwnRequest_When_TwoCallsWaitForConnection()
    {
        // arrange
        var ct = TestContext.Current.CancellationToken;
        await using var server = new LoopbackHttpServer(
            (stream, _) => LoopbackHttpServer.WriteJsonResponse(stream, Answer));
        using var sockets = new SocketsHttpHandler { MaxConnectionsPerServer = 1 };
        var propagation = new HeaderPropagationValues();
        using var handler = CreatePropagationHandler(sockets, propagation);
        var pool = CreatePool(server.Uri, sockets);
        var client = CreateClient(server.Uri, handler, pool);
        using var arena1 = new MemoryArena();
        using var arena2 = new MemoryArena();
        var held = await pool.AcquireAsync(ct);

        // act
        propagation.Headers = new Dictionary<string, StringValues> { ["X-A"] = "a" };
        var first = ExecuteAsync(client, "{ a }", arena1, ct);
        propagation.Headers = new Dictionary<string, StringValues> { ["X-A"] = "b" };
        var second = ExecuteAsync(client, "{ bc }", arena2, ct);
        pool.Discard(held);
        string[] answers = [await first, await second];

        // assert
        answers.MatchInlineSnapshots([Answer, Answer]);
        string[] expected =
        [
            CreateRequest(17, """{"query":"{ a }"}""", "X-Out: a\r\n"),
            CreateRequest(18, """{"query":"{ bc }"}""", "X-Out: b\r\n")
        ];
        Assert.Equal(expected, GetRequests(server));
    }

    [Fact]
    public async Task TryExecuteSingleAsync_Should_SendNoHeader_When_HeaderIsCapturedWhileWaiting()
    {
        // arrange
        var ct = TestContext.Current.CancellationToken;
        await using var server = new LoopbackHttpServer(
            (stream, _) => LoopbackHttpServer.WriteJsonResponse(stream, Answer));
        using var sockets = new SocketsHttpHandler { MaxConnectionsPerServer = 1 };
        var headers = new Dictionary<string, StringValues>();
        var propagation = new HeaderPropagationValues { Headers = headers };
        using var handler = CreatePropagationHandler(sockets, propagation);
        var pool = CreatePool(server.Uri, sockets);
        var client = CreateClient(server.Uri, handler, pool);
        using var arena1 = new MemoryArena();
        using var arena2 = new MemoryArena();
        var held = await pool.AcquireAsync(ct);

        // act
        var first = ExecuteAsync(client, "{ a }", arena1, ct);
        headers["X-A"] = "b";
        var second = ExecuteAsync(client, "{ bc }", arena2, ct);
        pool.Discard(held);
        await first;
        await second;

        // assert
        string[] expected =
        [
            CreateRequest(17, """{"query":"{ a }"}"""),
            CreateRequest(18, """{"query":"{ bc }"}""", "X-Out: b\r\n")
        ];
        Assert.Equal(expected, GetRequests(server));
    }

    [Fact]
    public async Task TryExecuteSingleAsync_Should_SendHeader_When_WaitingCallHasNoContextFlow()
    {
        // arrange
        var ct = TestContext.Current.CancellationToken;
        await using var server = new LoopbackHttpServer(
            (stream, _) => LoopbackHttpServer.WriteJsonResponse(stream, Answer));
        using var sockets = new SocketsHttpHandler { MaxConnectionsPerServer = 1 };
        var propagation = new HeaderPropagationValues
        {
            Headers = new Dictionary<string, StringValues> { ["X-A"] = "a" }
        };
        using var handler = CreatePropagationHandler(sockets, propagation);
        var pool = CreatePool(server.Uri, sockets);
        var client = CreateClient(server.Uri, handler, pool);
        using var arena = new MemoryArena();
        var held = await pool.AcquireAsync(ct);
        Task<string> call;

        // act
        using (ExecutionContext.SuppressFlow())
        {
            call = ExecuteAsync(client, "{ a }", arena, ct);
        }

        pool.Discard(held);
        await call;

        // assert
        Assert.Equal(
            CreateRequest(17, """{"query":"{ a }"}""", "X-Out: a\r\n"),
            GetRequest(server));
    }

    [Fact]
    public async Task AcquireAsync_Should_ReturnNonBlockingSocket_When_ConnectionIsNew()
    {
        // arrange
        var ct = TestContext.Current.CancellationToken;
        await using var server = new LoopbackHttpServer(
            (stream, _) => LoopbackHttpServer.WriteJsonResponse(stream, Answer));
        using var handler = new SocketsHttpHandler();
        var pool = CreatePool(server.Uri, handler);

        // act
        var connection = await pool.AcquireAsync(ct);

        // assert
        Assert.False(connection.Socket.Blocking);
        pool.Discard(connection);
    }

    [Fact]
    public async Task TryExecuteSingleAsync_Should_SendOwnRequest_When_TwoCallsOpenConnections()
    {
        // arrange
        var ct = TestContext.Current.CancellationToken;
        await using var server = new LoopbackHttpServer(
            (stream, _) => LoopbackHttpServer.WriteJsonResponse(stream, Answer));
        using var handler = new SocketsHttpHandler();
        var client = CreateClient(server.Uri, handler, CreatePool(server.Uri, handler));
        using var arena1 = new MemoryArena();
        using var arena2 = new MemoryArena();

        // act
        // The second call starts while the first one may still connect.
        var first = ExecuteAsync(client, "{ a }", arena1, ct);
        var second = ExecuteAsync(client, "{ bc }", arena2, ct);
        string[] answers = [await first, await second];

        // assert
        answers.MatchInlineSnapshots([Answer, Answer]);
        GetBodies(server).Order(StringComparer.Ordinal).MatchInlineSnapshots(
            ["""{"query":"{ a }"}""", """{"query":"{ bc }"}"""]);
    }

    [Fact]
    public async Task TryExecuteSingleAsync_Should_HoldNoRequest_When_CallWaitsForConnection()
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
        var query = new byte[1024 * 1024];
        query.AsSpan().Fill((byte)'a');
        var held = await pool.AcquireAsync(ct);
        var buffer = DirectHttp11SendBuffer.Rent();
        DirectHttp11SendBuffer.Return(buffer);

        // act
        // The call waits at once, so this thread also rents the next buffer.
        var before = GC.GetAllocatedBytesForCurrentThread();
        var waiting = client
            .TryExecuteSingleAsync(
                query,
                VariableValues.Empty,
                onError: null,
                arena,
                shape: null,
                cts.Token)
            .AsTask();
        var allocatedBytes = GC.GetAllocatedBytesForCurrentThread() - before;
        var nextBuffer = DirectHttp11SendBuffer.Rent();
        DirectHttp11SendBuffer.Return(nextBuffer);
        await cts.CancelAsync();

        // assert
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        Assert.InRange(allocatedBytes, 0, 256 * 1024);
        Assert.Same(buffer, nextBuffer);
        pool.Discard(held);
    }

    [Fact]
    public async Task TryExecuteSingleAsync_Should_HoldNoRequest_When_CallsOpenConnections()
    {
        // arrange
        var ct = TestContext.Current.CancellationToken;
        using var refusing = CreateRefusingSocket();
        var uri = new Uri($"http://{refusing.LocalEndPoint}/graphql");
        using var handler = new SocketsHttpHandler();
        var client = CreateClient(uri, handler, CreatePool(uri, handler));
        using var arena = new MemoryArena();
        var query = new byte[16 * 1024 * 1024];
        query.AsSpan().Fill((byte)'a');
        var calls = new List<Task>(3);

        // act
        var before = GC.GetAllocatedBytesForCurrentThread();

        for (var i = 0; i < 3; i++)
        {
            var call = client.TryExecuteSingleAsync(
                query,
                VariableValues.Empty,
                onError: null,
                arena,
                shape: null,
                ct);
            calls.Add(call.AsTask());
        }

        var allocatedBytes = GC.GetAllocatedBytesForCurrentThread() - before;

        // assert
        await Assert.ThrowsAsync<HttpRequestException>(
            () => Task.WhenAll(calls).WaitAsync(TimeSpan.FromSeconds(10), ct));
        Assert.InRange(allocatedBytes, 0, query.Length);
    }

    [Fact]
    public async Task TryExecuteBatchBodyAsync_Should_NotWriteBody_When_ConnectFails()
    {
        // arrange
        var ct = TestContext.Current.CancellationToken;
        using var refusing = CreateRefusingSocket();
        var uri = new Uri($"http://{refusing.LocalEndPoint}/graphql");
        using var handler = new SocketsHttpHandler();
        var client = CreateClient(uri, handler, CreatePool(uri, handler));
        using var arena = new MemoryArena();
        var isWritten = false;
        var body = new TestRequestBody(writer =>
        {
            isWritten = true;
            writer.WriteNullValue();
        });

        // act
        await Assert.ThrowsAsync<HttpRequestException>(
            () => client
                .TryExecuteBatchBodyAsync(body, arena, shape: null, ct)
                .AsTask()
                .WaitAsync(TimeSpan.FromSeconds(10), ct));

        // assert
        Assert.False(isWritten);
    }

    [Fact]
    public async Task TryExecuteBatchBodyAsync_Should_WriteBodyAfterWaiting_When_PoolIsExhausted()
    {
        // arrange
        var ct = TestContext.Current.CancellationToken;
        await using var server = new LoopbackHttpServer(
            (stream, _) => LoopbackHttpServer.WriteJsonResponse(stream, Answer));
        using var handler = new SocketsHttpHandler { MaxConnectionsPerServer = 1 };
        var pool = CreatePool(server.Uri, handler);
        var client = CreateClient(server.Uri, handler, pool);
        using var arena = new MemoryArena();
        var writeCount = 0;
        var body = new TestRequestBody(writer =>
        {
            writeCount++;
            writer.WriteStringValue("b"u8);
        });
        var held = await pool.AcquireAsync(ct);

        // act
        var waiting = client.TryExecuteBatchBodyAsync(body, arena, shape: null, ct).AsTask();
        var writeCountWhileWaiting = writeCount;
        pool.Discard(held);
        await waiting;

        // assert
        Assert.Equal(0, writeCountWhileWaiting);
        Assert.Equal(1, writeCount);
        Assert.Equal(CreateRequest(3, "\"b\"", accept: BatchingAccept), GetRequest(server));
    }

    [Fact]
    public async Task TryExecuteBatchBodyAsync_Should_FreeConnection_When_BodyWriteFailsAfterWaiting()
    {
        // arrange
        var ct = TestContext.Current.CancellationToken;
        await using var server = new LoopbackHttpServer(
            (stream, _) => LoopbackHttpServer.WriteJsonResponse(stream, Answer));
        using var handler = new SocketsHttpHandler { MaxConnectionsPerServer = 1 };
        var pool = CreatePool(server.Uri, handler);
        var client = CreateClient(server.Uri, handler, pool);
        using var arena = new MemoryArena();
        var body = new TestRequestBody(
            static _ => throw new InvalidOperationException("The body failed."));
        var held = await pool.AcquireAsync(ct);

        // act
        var waiting = client.TryExecuteBatchBodyAsync(body, arena, shape: null, ct).AsTask();
        pool.Discard(held);
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => waiting);
        var next = await ExecuteAsync(client, "{ a }", arena, ct);

        // assert
        Assert.Equal("The body failed.", exception.Message);
        next.MatchInlineSnapshot(Answer);
        await AssertSingleConnectionAsync(pool, ct);
    }

    [Fact]
    public async Task TryExecuteSingleAsync_Should_ReturnFallbackAtOnce_When_PoolIsExhausted()
    {
        // arrange
        var ct = TestContext.Current.CancellationToken;
        await using var server = new LoopbackHttpServer(
            (stream, _) => LoopbackHttpServer.WriteJsonResponse(stream, Answer));
        using var sockets = new SocketsHttpHandler { MaxConnectionsPerServer = 1 };
        var propagation = new HeaderPropagationValues();
        using var handler = CreatePropagationHandler(sockets, propagation);
        var pool = CreatePool(server.Uri, sockets);
        var client = CreateClient(server.Uri, handler, pool);
        using var arena = new MemoryArena();
        propagation.Headers = new Dictionary<string, StringValues> { ["X-A"] = "\n" };
        var held = await pool.AcquireAsync(ct);

        // act
        var call = client
            .TryExecuteSingleAsync(
                "{ a }"u8.ToArray(),
                VariableValues.Empty,
                onError: null,
                arena,
                shape: null,
                ct)
            .AsTask();
        var isCompleted = call.IsCompleted;
        pool.Discard(held);

        // assert
        Assert.True(isCompleted);
        Assert.False((await call).Handled);
    }

    [Fact]
    public async Task TryExecuteSingleAsync_Should_ReturnFallback_When_HeaderTurnsInvalidWhileWaiting()
    {
        // arrange
        var ct = TestContext.Current.CancellationToken;
        await using var server = new LoopbackHttpServer(
            (stream, _) => LoopbackHttpServer.WriteJsonResponse(stream, Answer));
        using var sockets = new SocketsHttpHandler { MaxConnectionsPerServer = 1 };
        var headers = new Dictionary<string, StringValues> { ["X-A"] = "a" };
        var propagation = new HeaderPropagationValues { Headers = headers };
        using var handler = CreatePropagationHandler(sockets, propagation);
        var pool = CreatePool(server.Uri, sockets);
        var client = CreateClient(server.Uri, handler, pool);
        using var arena = new MemoryArena();
        var held = await pool.AcquireAsync(ct);

        // act
        var waiting = client
            .TryExecuteSingleAsync(
                "{ a }"u8.ToArray(),
                VariableValues.Empty,
                onError: null,
                arena,
                shape: null,
                ct)
            .AsTask();
        headers["X-A"] = "\n";
        pool.Discard(held);
        var outcome = await waiting.WaitAsync(TimeSpan.FromSeconds(10), ct);
        headers["X-A"] = "b";
        var next = await ExecuteAsync(client, "{ b }", arena, ct);

        // assert
        Assert.False(outcome.Handled);
        next.MatchInlineSnapshot(Answer);
        Assert.Equal(
            CreateRequest(17, """{"query":"{ b }"}""", "X-Out: b\r\n"),
            GetRequest(server));
    }

    [Fact]
    public async Task TryExecuteSingleAsync_Should_ReturnFallback_When_CookieIsSetWhileWaiting()
    {
        // arrange
        var ct = TestContext.Current.CancellationToken;
        using var allowAnswer = new ManualResetEventSlim(false);
        await using var server = new LoopbackHttpServer((stream, request) =>
        {
            if (!request.Contains("{ a }", StringComparison.Ordinal))
            {
                return LoopbackHttpServer.WriteJsonResponse(stream, Answer);
            }

            allowAnswer.Wait(TimeSpan.FromSeconds(5));
            stream.Write(
                Encoding.ASCII.GetBytes(
                    "HTTP/1.1 200 OK\r\n"
                    + "Set-Cookie: a=b\r\n"
                    + "Content-Type: application/json\r\n"
                    + $"Content-Length: 16\r\n\r\n{Answer}"));
            return true;
        });
        using var handler = new SocketsHttpHandler { MaxConnectionsPerServer = 1 };
        var pool = CreatePool(server.Uri, handler);
        var client = CreateClient(server.Uri, handler, pool);
        using var arena1 = new MemoryArena();
        using var arena2 = new MemoryArena();

        // act
        var first = ExecuteAsync(client, "{ a }", arena1, ct);
        var waiting = client
            .TryExecuteSingleAsync(
                "{ b }"u8.ToArray(),
                VariableValues.Empty,
                onError: null,
                arena2,
                shape: null,
                ct)
            .AsTask();
        allowAnswer.Set();
        var answer = await first;
        var outcome = await waiting.WaitAsync(TimeSpan.FromSeconds(10), ct);

        // assert
        answer.MatchInlineSnapshot(Answer);
        Assert.False(outcome.Handled);
        Assert.Single(server.CapturedRequests);
        await AssertSingleConnectionAsync(pool, ct);
    }

    [Fact]
    public async Task TryExecuteSingleAsync_Should_ReturnFallback_When_HttpClientGetsCookieWhileWaiting()
    {
        // arrange
        var ct = TestContext.Current.CancellationToken;
        await using var server = CreateServerWithFirstResponse(
            "HTTP/1.1 200 OK\r\n"
            + "Set-Cookie: a=b\r\n"
            + "Content-Type: application/json\r\n"
            + $"Content-Length: 16\r\n\r\n{Answer}");
        using var handler = new SocketsHttpHandler { MaxConnectionsPerServer = 1 };
        var pool = CreatePool(server.Uri, handler);
        var client = CreateClient(server.Uri, handler, pool);
        using var httpClient = new HttpClient(handler, disposeHandler: false);
        using var arena = new MemoryArena();
        var held = await pool.AcquireAsync(ct);

        // act
        var waiting = client
            .TryExecuteSingleAsync(
                "{ a }"u8.ToArray(),
                VariableValues.Empty,
                onError: null,
                arena,
                shape: null,
                ct)
            .AsTask();
        using var content = new StringContent("{}");
        using var response = await httpClient.PostAsync(server.Uri, content, ct);
        pool.Discard(held);
        var outcome = await waiting.WaitAsync(TimeSpan.FromSeconds(10), ct);

        // assert
        Assert.False(outcome.Handled);
        Assert.Single(server.CapturedRequests);
        Assert.Equal("a=b", handler.CookieContainer.GetCookieHeader(server.Uri));
        await AssertSingleConnectionAsync(pool, ct);
    }

    [Fact]
    public async Task TryExecuteSingleAsync_Should_SendCurrentHeaders_When_HeadersChangeWhileWaiting()
    {
        // arrange
        var ct = TestContext.Current.CancellationToken;
        await using var server = new LoopbackHttpServer(
            (stream, _) => LoopbackHttpServer.WriteJsonResponse(stream, Answer));
        using var sockets = new SocketsHttpHandler { MaxConnectionsPerServer = 1 };
        var headers = new Dictionary<string, StringValues> { ["X-A"] = "a" };
        var propagation = new HeaderPropagationValues { Headers = headers };
        using var handler = CreatePropagationHandler(sockets, propagation);
        var pool = CreatePool(server.Uri, sockets);
        var client = CreateClient(server.Uri, handler, pool);
        using var arena = new MemoryArena();
        var held = await pool.AcquireAsync(ct);

        // act
        var waiting = ExecuteAsync(client, "{ a }", arena, ct);
        headers["X-A"] = "bc";
        pool.Discard(held);
        var answer = await waiting.WaitAsync(TimeSpan.FromSeconds(10), ct);

        // assert
        answer.MatchInlineSnapshot(Answer);
        Assert.Equal(
            CreateRequest(17, """{"query":"{ a }"}""", "X-Out: bc\r\n"),
            GetRequest(server));
    }

    [Fact]
    public async Task TryExecuteBatchBodyAsync_Should_NotWriteBody_When_TokenIsCanceled()
    {
        // arrange
        await using var server = new LoopbackHttpServer(
            (stream, _) => LoopbackHttpServer.WriteJsonResponse(stream, Answer));
        using var handler = new SocketsHttpHandler { MaxConnectionsPerServer = 1 };
        var pool = CreatePool(server.Uri, handler);
        var client = CreateClient(server.Uri, handler, pool);
        using var arena = new MemoryArena();
        var isWritten = false;
        var body = new TestRequestBody(_ =>
        {
            isWritten = true;
            throw new InvalidOperationException("The body failed.");
        });
        var buffer = DirectHttp11SendBuffer.Rent();
        DirectHttp11SendBuffer.Return(buffer);

        // act
        // The call ends at once, so this thread also rents the next buffer.
        var canceled = Assert.ThrowsAsync<OperationCanceledException>(
            async () => await client.TryExecuteBatchBodyAsync(
                body,
                arena,
                shape: null,
                new CancellationToken(canceled: true)));
        var nextBuffer = DirectHttp11SendBuffer.Rent();

        // assert
        await canceled;
        Assert.Same(buffer, nextBuffer);
        Assert.False(isWritten);
        Assert.Equal(0, server.AcceptedConnections);
        await AssertSingleConnectionAsync(pool, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task TryExecuteSingleAsync_Should_Throw_When_OperationTextIsTooLong()
    {
        // arrange
        var ct = TestContext.Current.CancellationToken;
        await using var server = new LoopbackHttpServer(
            (stream, _) => LoopbackHttpServer.WriteJsonResponse(stream, Answer));
        using var handler = new SocketsHttpHandler();
        var client = CreateClient(server.Uri, handler, CreatePool(server.Uri, handler));
        using var arena = new MemoryArena();
        var query = new byte[166_666_667];
        query.AsSpan().Fill((byte)'a');

        // act
        var exception = await Assert.ThrowsAsync<ArgumentException>(
            async () => await client.TryExecuteSingleAsync(
                query,
                VariableValues.Empty,
                onError: null,
                arena,
                shape: null,
                ct));

        // assert
        Assert.Equal(
            "The JSON value of length 166666667 is too large and not supported. "
            + "(Parameter 'value')",
            exception.Message);
    }

    [Fact]
    public async Task TryExecuteSingleAsync_Should_CloseConnection_When_IdleTimeoutHasExpired()
    {
        // arrange
        var ct = TestContext.Current.CancellationToken;
        await using var server = new LoopbackHttpServer(
            (stream, _) => LoopbackHttpServer.WriteJsonResponse(stream, Answer));
        using var handler = new SocketsHttpHandler
        {
            PooledConnectionIdleTimeout = TimeSpan.FromMilliseconds(1)
        };
        var client = CreateClient(server.Uri, handler, CreatePool(server.Uri, handler));
        using var arena = new MemoryArena();
        await ExecuteAsync(client, "{ a }", arena, ct);
        await Task.Delay(50, ct);

        // act
        var next = await ExecuteAsync(client, "{ a }", arena, ct);

        // assert
        next.MatchInlineSnapshot(Answer);
        await server.WaitForClosedConnectionAsync(TimeSpan.FromSeconds(5), ct);
        Assert.Equal(2, server.AcceptedConnections);
    }

    [Fact]
    public async Task TryExecuteSingleAsync_Should_ReadStatusCode_When_CodeIsBetween100And599()
    {
        // arrange
        const string noContentType =
            "Received a successful response with an unexpected content type.";
        var ct = TestContext.Current.CancellationToken;
        var lastCode = 99;
        await using var server = new LoopbackHttpServer((stream, _) =>
        {
            // The reason is optional, and the answer is only read after an interim response.
            var code = Interlocked.Increment(ref lastCode);
            var reason = code % 2 == 0 ? " Reason" : "";
            stream.Write(
            [
                .. Encoding.ASCII.GetBytes($"HTTP/1.1 {code}{reason}\r\n\r\n"),
                .. CreateResponse(Answer, isChunked: false)
            ]);
            return true;
        });
        using var handler = new SocketsHttpHandler { AllowAutoRedirect = false };
        var client = CreateClient(server.Uri, handler, CreatePool(server.Uri, handler));
        using var arena = new MemoryArena();
        var expected = Enumerable.Range(100, 500).Select(code => code switch
        {
            101 => "101",
            < 200 => Answer,
            < 300 => noContentType,
            _ => $"{code}"
        });
        var results = new List<string>();

        // act
        for (var i = 0; i < 500; i++)
        {
            try
            {
                results.Add(await ExecuteAsync(client, "{ a }", arena, ct));
            }
            catch (HttpRequestException exception)
            {
                results.Add($"{(int?)exception.StatusCode}");
            }
            catch (InvalidOperationException exception)
            {
                results.Add(exception.Message);
            }
        }

        // assert
        Assert.Equal(expected, results);
    }

    [Theory]
    [InlineData("+20 OK")]
    [InlineData("20 OK")]
    [InlineData("2000 OK")]
    [InlineData("2x0 OK")]
    public async Task TryExecuteSingleAsync_Should_Throw_When_StatusCodeIsMalformed(string status)
    {
        // arrange
        var ct = TestContext.Current.CancellationToken;
        await using var server = CreateServerWithFirstResponse(
            $"HTTP/1.1 {status}\r\n"
            + "Content-Type: application/json\r\n"
            + $"Content-Length: 16\r\n\r\n{Answer}");
        using var handler = new SocketsHttpHandler();
        var client = CreateClient(server.Uri, handler, CreatePool(server.Uri, handler));
        using var arena = new MemoryArena();

        // act
        var exception = await Assert.ThrowsAsync<HttpRequestException>(
            () => ExecuteAsync(client, "{ a }", arena, ct));

        // assert
        Assert.Equal("Received a malformed HTTP status code.", exception.Message);
    }

    [Theory]
    [InlineData(
        "content-type: application/json; charset=utf-8\r\ncontent-length: 16\r\n\r\n" + Answer)]
    [InlineData("CONTENT-TYPE: application/json\r\nCONTENT-LENGTH: 016\r\n\r\n" + Answer)]
    [InlineData("Content-Type:application/json\r\nContent-Length:16\r\n\r\n" + Answer)]
    [InlineData("Content-Type:   application/json\r\nContent-Length:   16 \r\n\r\n" + Answer)]
    [InlineData("Content-Type:\tapplication/json\r\nContent-Length:\t16\t\r\n\r\n" + Answer)]
    [InlineData(
        "Content-Type: application/json\r\ntransfer-encoding: chunked\r\n\r\n"
        + "10\r\n" + Answer + "\r\n0\r\n\r\n")]
    [InlineData(
        "Content-Type: application/json\r\nTRANSFER-ENCODING:CHUNKED\r\n\r\n"
        + "10\r\n" + Answer + "\r\n0\r\n\r\n")]
    public async Task TryExecuteSingleAsync_Should_ReadHeaders_When_SpellingAndSpacingVary(
        string headersAndBody)
    {
        // arrange
        var response = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\n" + headersAndBody);

        // act
        var result = await ExecuteTwiceAsync(stream => stream.Write(response));

        // assert
        result.Answers.MatchInlineSnapshots([Answer, Answer]);
        Assert.Equal(1, result.AcceptedConnections);
    }

    [Fact]
    public async Task TryExecuteSingleAsync_Should_ReadEmptyBody_When_ContentLengthIsZero()
    {
        // arrange
        var ct = TestContext.Current.CancellationToken;
        await using var server = CreateServerWithFirstResponse(
            "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: 0\r\n\r\n");
        using var handler = new SocketsHttpHandler();
        var client = CreateClient(server.Uri, handler, CreatePool(server.Uri, handler));
        using var arena = new MemoryArena();

        // act
        var exception = await Assert.ThrowsAnyAsync<JsonException>(
            () => ExecuteAsync(client, "{ a }", arena, ct));

        // assert
        Assert.Equal("The JSON input ends unexpectedly at byte position 0.", exception.Message);
    }

    [Theory]
    [InlineData("204 No Content", "")]
    [InlineData("204 No Content", "Content-Length: 5\r\n")]
    [InlineData("204 No Content", "Transfer-Encoding: chunked\r\n")]
    [InlineData("304 Not Modified", "")]
    public async Task TryExecuteSingleAsync_Should_FailAtOnce_When_StatusHasNoBody(
        string status,
        string headers)
    {
        // arrange
        var ct = TestContext.Current.CancellationToken;
        await using var server = CreateServerWithFirstResponse(
            $"HTTP/1.1 {status}\r\n"
            + "Content-Type: application/graphql-response+json\r\n"
            + $"{headers}\r\n");
        using var handler = new SocketsHttpHandler { MaxConnectionsPerServer = 1 };
        var pool = CreatePool(server.Uri, handler);
        var client = CreateClient(server.Uri, handler, pool);
        using var arena = new MemoryArena();

        // act
        var exception = await Assert.ThrowsAnyAsync<JsonException>(
            () => ExecuteAsync(client, "{ a }", arena, ct));
        var next = await ExecuteAsync(client, "{ a }", arena, ct);

        // assert
        Assert.Equal("The JSON input ends unexpectedly at byte position 0.", exception.Message);
        next.MatchInlineSnapshot(Answer);
        Assert.Equal(1, server.AcceptedConnections);
        await AssertSingleConnectionAsync(pool, ct);
    }

    [Theory]
    [InlineData(
        "204 No Content",
        "",
        "Received a successful response with an unexpected content type.")]
    [InlineData(
        "204 No Content",
        "Content-Type: application/json; charset=utf-16\r\n",
        "The JSON input ends unexpectedly at byte position 0.")]
    [InlineData(
        "304 Not Modified",
        "Content-Type: application/json\r\n",
        "Response status code does not indicate success: 304.")]
    public async Task TryExecuteSingleAsync_Should_ReuseConnection_When_AnswerWithoutBodyIsRejected(
        string status,
        string contentTypeHeader,
        string expectedMessage)
    {
        // arrange
        var ct = TestContext.Current.CancellationToken;
        await using var server = CreateServerWithFirstResponse(
            $"HTTP/1.1 {status}\r\n{contentTypeHeader}\r\n");
        using var handler = new SocketsHttpHandler { MaxConnectionsPerServer = 1 };
        var pool = CreatePool(server.Uri, handler);
        var client = CreateClient(server.Uri, handler, pool);
        using var arena = new MemoryArena();

        // act
        var exception = await Assert.ThrowsAnyAsync<Exception>(
            () => ExecuteAsync(client, "{ a }", arena, ct));
        var next = await ExecuteAsync(client, "{ a }", arena, ct);

        // assert
        Assert.Equal(expectedMessage, exception.Message);
        next.MatchInlineSnapshot(Answer);
        Assert.Equal(1, server.AcceptedConnections);
        await AssertSingleConnectionAsync(pool, ct);
    }

    // A length that was not ignored would end the answer too early or too late.
    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData(" +8")]
    [InlineData(" -0")]
    [InlineData(" 8x")]
    [InlineData(" 9223372036854775808")]
    [InlineData(" 99999999999999999999")]
    public async Task TryExecuteSingleAsync_Should_ReadToEndOfConnection_When_ContentLengthIsInvalid(
        string contentLength)
    {
        // arrange
        var ct = TestContext.Current.CancellationToken;
        await using var server = new LoopbackHttpServer((stream, _) =>
        {
            stream.Write(
                Encoding.ASCII.GetBytes(
                    "HTTP/1.1 200 OK\r\n"
                    + "Content-Type: application/json\r\n"
                    + $"Content-Length:{contentLength}\r\n\r\n{Answer}"));
            return false;
        });
        using var handler = new SocketsHttpHandler();
        var client = CreateClient(server.Uri, handler, CreatePool(server.Uri, handler));
        using var arena = new MemoryArena();

        // act
        var received = await ExecuteAsync(client, "{ a }", arena, ct);

        // assert
        received.MatchInlineSnapshot(Answer);
    }

    [Theory]
    [InlineData(Answer + "\n", "")]
    [InlineData("{\"data\"", ":{\"a\":1}}\n")]
    public async Task TryExecuteSingleAsync_Should_ReturnAnswer_When_ConnectionStaysOpenBehindIt(
        string firstPart,
        string secondPart)
    {
        // arrange
        var ct = TestContext.Current.CancellationToken;
        using var allowEnd = new ManualResetEventSlim(false);
        using var hasFirstPart = new ManualResetEventSlim(false);
        var isEnding = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new LoopbackHttpServer((stream, _) =>
        {
            stream.Write(
                Encoding.ASCII.GetBytes(
                    "HTTP/1.1 200 OK\r\n"
                    + $"Content-Type: application/json\r\n\r\n{firstPart}"));

            if (secondPart.Length > 0)
            {
                hasFirstPart.Wait(TimeSpan.FromSeconds(5));
                stream.Write(Encoding.ASCII.GetBytes(secondPart));
            }

            allowEnd.Wait(TimeSpan.FromSeconds(5));
            isEnding.TrySetResult();
            return false;
        });
        using var handler = new SocketsHttpHandler { MaxConnectionsPerServer = 1 };
        var client = CreateClient(server.Uri, handler, CreatePool(server.Uri, handler));
        using var memory = new MemoryArena();
        var arena = new SignalingArena(memory, hasFirstPart);

        // act
        var first = await ExecuteAsync(client, "{ a }", arena, ct);
        var returnedBeforeEnd = !isEnding.Task.IsCompleted;
        allowEnd.Set();
        var second = await ExecuteAsync(client, "{ a }", arena, ct);

        // assert
        Assert.True(returnedBeforeEnd);
        new[] { first, second }.MatchInlineSnapshots([Answer, Answer]);
        Assert.Equal(2, server.AcceptedConnections);
    }

    [Theory]
    [InlineData("1.1", "Connection: close")]
    [InlineData("1.1", "connection:close")]
    [InlineData("1.1", "CONNECTION: CLOSE")]
    [InlineData("1.1", "Connection: keep-alive,\r\n close")]
    [InlineData("1.1", "Keep-Alive: timeout=5,\r\n\tmax=0")]
    [InlineData("1.0", "Connection: close\r\nConnection: keep-alive")]
    public async Task TryExecuteSingleAsync_Should_UseNewConnection_When_ServerEndsConnection(
        string version,
        string header)
    {
        // arrange
        var ct = TestContext.Current.CancellationToken;
        await using var server = CreateServerWithFirstResponse(
            $"HTTP/{version} 200 OK\r\n{header}\r\n"
            + "Content-Type: application/json\r\n"
            + $"Content-Length: 16\r\n\r\n{Answer}");
        using var handler = new SocketsHttpHandler();
        var client = CreateClient(server.Uri, handler, CreatePool(server.Uri, handler));
        using var arena = new MemoryArena();

        // act
        var first = await ExecuteAsync(client, "{ a }", arena, ct);
        var second = await ExecuteAsync(client, "{ a }", arena, ct);

        // assert
        new[] { first, second }.MatchInlineSnapshots([Answer, Answer]);
        Assert.Equal(2, server.AcceptedConnections);
    }

    [Theory]
    [InlineData("Connection: keep-alive,\r\n close")]
    [InlineData("Keep-Alive: timeout=5,\r\n\tmax=0")]
    public async Task TryExecuteSingleAsync_Should_UseNewConnection_When_AnswerWithoutBodyHasFoldedHeader(
        string header)
    {
        // arrange
        var ct = TestContext.Current.CancellationToken;
        await using var server = CreateServerWithFirstResponse(
            $"HTTP/1.1 204 No Content\r\n{header}\r\n\r\n");
        using var handler = new SocketsHttpHandler { MaxConnectionsPerServer = 1 };
        var client = CreateClient(server.Uri, handler, CreatePool(server.Uri, handler));
        using var arena = new MemoryArena();

        // act
        var exception = await Assert.ThrowsAnyAsync<Exception>(
            () => ExecuteAsync(client, "{ a }", arena, ct));
        var next = await ExecuteAsync(client, "{ a }", arena, ct);

        // assert
        Assert.Equal(
            "Received a successful response with an unexpected content type.",
            exception.Message);
        next.MatchInlineSnapshot(Answer);
        Assert.Equal(2, server.AcceptedConnections);
    }

    [Theory]
    [InlineData("1.1", "timeout=0", 2)]
    [InlineData("1.1", "timeout=1", 2)]
    [InlineData("1.1", "max=0", 2)]
    [InlineData("1.1", "timeout=5, max=0", 2)]
    [InlineData("1.1", "Timeout = 1 , MAX = 9", 2)]
    [InlineData("1.0", "timeout=1", 2)]
    [InlineData("1.1", "timeout=5, max=9", 1)]
    [InlineData("1.1", "timeout=x", 1)]
    [InlineData("1.1", "timeout", 1)]
    public async Task TryExecuteSingleAsync_Should_ReuseConnectionLikeHttpClient_When_AnswerHasKeepAlive(
        string version,
        string keepAlive,
        int expectedConnections)
    {
        // arrange
        var ct = TestContext.Current.CancellationToken;
        await using var server = new LoopbackHttpServer((stream, _) =>
        {
            stream.Write(
                Encoding.ASCII.GetBytes(
                    $"HTTP/{version} 200 OK\r\n"
                    + $"Keep-Alive: {keepAlive}\r\n"
                    + "Connection: keep-alive\r\n"
                    + "Content-Type: application/json\r\n"
                    + $"Content-Length: 16\r\n\r\n{Answer}"));
            return true;
        });
        using var handler = new SocketsHttpHandler { MaxConnectionsPerServer = 1 };
        var client = CreateClient(server.Uri, handler, CreatePool(server.Uri, handler));
        using var httpClient = new HttpClient(handler, disposeHandler: false);
        using var arena = new MemoryArena();

        // act
        await ExecuteAsync(client, "{ a }", arena, ct);
        await ExecuteAsync(client, "{ a }", arena, ct);
        var directConnections = server.AcceptedConnections;

        for (var i = 0; i < 2; i++)
        {
            using var content = new StringContent("{}");
            using var response = await httpClient.PostAsync(server.Uri, content, ct);
        }

        // assert
        Assert.Equal(expectedConnections, directConnections);
        Assert.Equal(expectedConnections, server.AcceptedConnections - directConnections);
    }

    // The first answer has a timeout of 5 seconds, which the second one does not extend.
    [Theory]
    [InlineData("HTTP/1.1 200 OK\r\n")]
    [InlineData("HTTP/1.1 103 Early Hints\r\nKeep-Alive: timeout=60\r\n\r\nHTTP/1.1 200 OK\r\n")]
    [InlineData("HTTP/1.1 200 OK\r\nKeep-Alive: timeout=5, note=\"a,timeout=60,b\"\r\n")]
    [InlineData("HTTP/1.1 200 OK\r\nKeep-Alive: timeout=60, =\r\n")]
    public async Task TryExecuteSingleAsync_Should_UseNewConnection_When_KeepAliveTimeoutIsNear(
        string secondResponseStart)
    {
        // arrange
        var ct = TestContext.Current.CancellationToken;
        var requestCount = 0;
        await using var server = new LoopbackHttpServer((stream, _) =>
        {
            var responseStart = Interlocked.Increment(ref requestCount) == 1
                ? "HTTP/1.1 200 OK\r\nKeep-Alive: timeout=5\r\n"
                : secondResponseStart;
            stream.Write(
                Encoding.ASCII.GetBytes(
                    responseStart
                    + "Content-Type: application/json\r\n"
                    + $"Content-Length: 16\r\n\r\n{Answer}"));
            return true;
        });
        using var handler = new SocketsHttpHandler();
        var pool = CreatePool(server.Uri, handler);
        var client = CreateClient(server.Uri, handler, pool);
        using var arena = new MemoryArena();

        // act
        await ExecuteAsync(client, "{ a }", arena, ct);
        await ExecuteAsync(client, "{ a }", arena, ct);
        var connectionsBeforeIdle = server.AcceptedConnections;
        GetIdleConnections(pool)[0]!.LastUsedAt -= 4 * Stopwatch.Frequency;
        await ExecuteAsync(client, "{ a }", arena, ct);

        // assert
        Assert.Equal(1, connectionsBeforeIdle);
        Assert.Equal(2, server.AcceptedConnections);
    }

    [Theory]
    [InlineData("Set-Cookie")]
    [InlineData("SET-COOKIE")]
    public async Task TryExecuteSingleAsync_Should_ReturnFallback_When_ServerHasSetCookie(
        string headerName)
    {
        // arrange
        var ct = TestContext.Current.CancellationToken;
        await using var server = CreateServerWithFirstResponse(
            $"HTTP/1.1 200 OK\r\n{headerName}: a=b\r\n"
            + "Content-Type: application/json\r\n"
            + $"Content-Length: 16\r\n\r\n{Answer}");
        using var handler = new SocketsHttpHandler();
        var client = CreateClient(server.Uri, handler, CreatePool(server.Uri, handler));
        using var arena = new MemoryArena();

        // act
        var first = await ExecuteAsync(client, "{ a }", arena, ct);
        var next = await client.TryExecuteSingleAsync(
            "{ a }"u8.ToArray(),
            VariableValues.Empty,
            onError: null,
            arena,
            shape: null,
            ct);

        // assert
        first.MatchInlineSnapshot(Answer);
        Assert.False(next.Handled);
        Assert.Equal("a=b", handler.CookieContainer.GetCookieHeader(server.Uri));
    }

    [Theory]
    [InlineData("HTTP/1.1 103 Early Hints\r\nSet-Cookie: a=b\r\n\r\nHTTP/1.1 200 OK\r\n")]
    [InlineData("HTTP/1.1 200 OK\r\nSet-Cookie: a=b; domain=example.com\r\n")]
    public async Task TryExecuteSingleAsync_Should_IgnoreCookie_When_HttpClientIgnoresIt(
        string responseStart)
    {
        // arrange
        var ct = TestContext.Current.CancellationToken;
        await using var server = new LoopbackHttpServer((stream, _) =>
        {
            stream.Write(
                Encoding.ASCII.GetBytes(
                    responseStart
                    + "Content-Type: application/json\r\n"
                    + $"Content-Length: 16\r\n\r\n{Answer}"));
            return true;
        });
        using var handler = new SocketsHttpHandler();
        var client = CreateClient(server.Uri, handler, CreatePool(server.Uri, handler));
        using var httpClient = new HttpClient(handler, disposeHandler: false);
        using var arena = new MemoryArena();

        // act
        var first = await ExecuteAsync(client, "{ a }", arena, ct);
        var next = await ExecuteAsync(client, "{ a }", arena, ct);
        var directCookieCount = handler.CookieContainer.Count;
        using var content = new StringContent("{}");
        using var response = await httpClient.PostAsync(server.Uri, content, ct);

        // assert
        new[] { first, next }.MatchInlineSnapshots([Answer, Answer]);
        Assert.Equal(0, directCookieCount);
        Assert.Equal(0, handler.CookieContainer.Count);
    }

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
    public async Task TryExecuteBatchBodyAsync_Should_WriteBodyOnce_When_PooledConnectionClosesIdle()
    {
        // arrange
        var ct = TestContext.Current.CancellationToken;
        await using var server = new LoopbackHttpServer((stream, _) =>
        {
            LoopbackHttpServer.WriteJsonResponse(stream, Answer);
            return false;
        });
        using var handler = new SocketsHttpHandler();
        var client = CreateClient(server.Uri, handler, CreatePool(server.Uri, handler));
        using var arena = new MemoryArena();
        var writeCount = 0;
        var body = new TestRequestBody(writer =>
        {
            writeCount++;
            writer.WriteNullValue();
        });
        await ExecuteAsync(client, "{ a }", arena, ct);
        await server.WaitForClosedConnectionAsync(TimeSpan.FromSeconds(5), ct);

        // act
        var outcome = await client.TryExecuteBatchBodyAsync(body, arena, shape: null, ct);

        // assert
        Assert.True(outcome.Handled);
        Assert.Equal(1, writeCount);
        Assert.Equal(2, server.AcceptedConnections);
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
    public async Task AcquireAsync_Should_ReplaceConnection_When_WaiterGetsExpiredConnection()
    {
        // arrange
        // The idle time is over before the waiting call continues on another thread.
        var ct = TestContext.Current.CancellationToken;
        await using var server = new LoopbackHttpServer((_, _) => false);
        using var handler = new SocketsHttpHandler
        {
            MaxConnectionsPerServer = 1,
            PooledConnectionIdleTimeout = TimeSpan.FromTicks(1)
        };
        var pool = CreatePool(server.Uri, handler);
        var expired = await pool.AcquireAsync(ct);
        var waiter = pool.AcquireAsync(ct).AsTask();

        // act
        pool.Return(expired);
        var connection = await waiter.WaitAsync(TimeSpan.FromSeconds(5), ct);

        // assert
        Assert.NotSame(expired, connection);
        pool.Discard(connection);
    }

    [Fact]
    public async Task HandOver_Should_KeepIdleTime_When_WaitingCallIsCanceled()
    {
        // arrange
        var ct = TestContext.Current.CancellationToken;
        await using var server = new LoopbackHttpServer((_, _) => false);
        using var handler = new SocketsHttpHandler { MaxConnectionsPerServer = 1 };
        var pool = CreatePool(server.Uri, handler);
        var expired = await pool.AcquireAsync(ct);
        expired.KeepAliveTicks = Stopwatch.Frequency;
        expired.LastUsedAt -= 2 * Stopwatch.Frequency;
        var canceled = new TaskCompletionSource<DirectHttp11Connection?>();
        canceled.SetCanceled(ct);

        // act
        HandOver(pool, expired, canceled);
        var connection = await pool.AcquireAsync(ct);

        // assert
        Assert.NotSame(expired, connection);
        pool.Discard(connection);
    }

    [Fact]
    public async Task AcquireAsync_Should_RemoveCanceledCalls_When_AnotherCallWaits()
    {
        // arrange
        var ct = TestContext.Current.CancellationToken;
        await using var server = new LoopbackHttpServer((_, _) => false);
        using var handler = new SocketsHttpHandler { MaxConnectionsPerServer = 1 };
        var pool = CreatePool(server.Uri, handler);
        var held = await pool.AcquireAsync(ct);

        // act
        for (var i = 0; i < 3; i++)
        {
            using var cts = new CancellationTokenSource();
            var waiter = pool.AcquireAsync(cts.Token).AsTask();
            await cts.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiter);
        }

        // assert
        Assert.Single(GetWaiters(pool)!);
        pool.Discard(held);
    }

    [Theory]
    [InlineData("300 Multiple Choices", "Location: /graphql-v2\r\n")]
    [InlineData("307 Temporary Redirect", "Location: /graphql-v2\r\n")]
    [InlineData("307 Temporary Redirect", "")]
    public async Task TryExecuteSingleAsync_Should_ReturnFallback_When_ServerRespondsWithRedirect(
        string status,
        string locationHeader)
    {
        // arrange
        var ct = TestContext.Current.CancellationToken;
        await using var server = CreateServerWithFirstResponse(
            $"HTTP/1.1 {status}\r\n{locationHeader}"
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
        var next = await client.TryExecuteSingleAsync(
            "{ x }"u8.ToArray(),
            VariableValues.Empty,
            null,
            arena,
            null,
            ct);

        // assert
        Assert.False(outcome.Handled);
        Assert.Null(outcome.Document);
        Assert.False(next.Handled);
        Assert.Single(server.CapturedRequests);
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

    [Theory]
    [InlineData(0, 1024 * 1024)]
    [InlineData(10_000, 0)]
    public async Task TryExecuteSingleAsync_Should_UseNewConnection_When_DelayedEndIsNotDrained(
        int drainTimeoutInMilliseconds,
        int maxDrainSize)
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
            ResponseDrainTimeout = TimeSpan.FromMilliseconds(drainTimeoutInMilliseconds),
            MaxResponseDrainSize = maxDrainSize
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
    public async Task TryExecuteBatchBodyAsync_Should_SendNothing_When_BodyCancelsToken()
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
        var body = new TestRequestBody(writer =>
        {
            writer.WriteStringValue("b"u8);
            cts.Cancel();
        });
        await ExecuteAsync(client, "{ a }", arena, ct);

        // act
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            async () => await client.TryExecuteBatchBodyAsync(body, arena, shape: null, cts.Token));
        await ExecuteAsync(client, "{ c }", arena, ct);

        // assert
        GetBodies(server).MatchInlineSnapshots(
            ["""{"query":"{ a }"}""", """{"query":"{ c }"}"""]);
        Assert.Equal(2, server.AcceptedConnections);
        await AssertSingleConnectionAsync(pool, ct);
    }

    [Fact]
    public void ReserveHeaders_Should_Throw_When_LengthWithFramingExceedsInt()
    {
        // arrange
        var buffer = DirectHttp11SendBuffer.Rent();

        // act
        void Reserve() => buffer.ReserveHeaders(int.MaxValue - 10);

        // assert
        Assert.Throws<OverflowException>(Reserve);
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
            buffer.BeginBody();
            buffer.GetSpan(bodyLength);
            buffer.Advance(bodyLength);
            buffer.FinalizeRequest();
            MemoryMarshal.TryGetArray(buffer.Payload, out var segment);
            DirectHttp11SendBuffer.Return(buffer);
            return segment.Array!;
        }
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

    [Theory]
    [InlineData("PooledConnectionLifetime")]
    [InlineData("PooledConnectionIdleTimeout")]
    [InlineData("MaxResponseHeadersLength")]
#if NET11_0_OR_GREATER
    [InlineData("ShouldEvictConnection")]
#endif
    public void TryCreate_Should_ReturnNull_When_HandlerHasUnsupportedSetting(string setting)
    {
        // arrange
        using var handler = new SocketsHttpHandler();

        switch (setting)
        {
            case "PooledConnectionLifetime":
                handler.PooledConnectionLifetime = TimeSpan.Zero;
                break;

            case "PooledConnectionIdleTimeout":
                handler.PooledConnectionIdleTimeout = TimeSpan.Zero;
                break;

            case "MaxResponseHeadersLength":
                handler.MaxResponseHeadersLength = 32;
                break;

#if NET11_0_OR_GREATER
            case "ShouldEvictConnection":
#pragma warning disable SYSLIB5008 // The callback is experimental.
                handler.ShouldEvictConnection = static (_, _) => Task.FromResult(false);
#pragma warning restore SYSLIB5008
                break;
#endif
        }

        // act
        var client = DirectHttp11Client.TryCreate(
            handler,
            new Uri("http://127.0.0.1:5000/graphql"),
            DefaultAccept,
            BatchingAccept,
            static (_, key) => new DirectHttp11Pool(key));

        // assert
        Assert.Null(client);
    }

    [Fact]
    public void TryCreate_Should_NotCallProxy_When_HandlerHasCustomProxy()
    {
        // arrange
        var proxy = new BypassedProxy();
        using var handler = new SocketsHttpHandler { Proxy = proxy };

        // act
        var client = DirectHttp11Client.TryCreate(
            handler,
            new Uri("http://127.0.0.1:5000/graphql"),
            DefaultAccept,
            BatchingAccept,
            static (_, key) => new DirectHttp11Pool(key));

        // assert
        Assert.Null(client);
        Assert.Equal(0, proxy.CallCount);
    }

    [Theory]
    [InlineData("Host")]
    [InlineData("Connection")]
    [InlineData("Expect")]
    [InlineData("Transfer-Encoding")]
    [InlineData("Content-Length")]
    public void TryCreate_Should_ReturnNull_When_ReservedHeaderIsPropagated(string outboundName)
    {
        // arrange
        using var sockets = new SocketsHttpHandler();
        using var handler = CreatePropagationHandler(
            sockets,
            new HeaderPropagationValues(),
            ("X-A", outboundName));

        // act
        var client = DirectHttp11Client.TryCreate(
            handler,
            new Uri("http://127.0.0.1:5000/graphql"),
            DefaultAccept,
            BatchingAccept,
            static (_, key) => new DirectHttp11Pool(key));

        // assert
        Assert.Null(client);
    }

    [Theory]
    [InlineData(32, true)]
    [InlineData(33, false)]
    public void TryCreate_Should_AcceptHeaderPropagation_When_ItHasAtMost32Entries(
        int entryCount,
        bool isAccepted)
    {
        // arrange
        var entries = Enumerable.Range(0, entryCount)
            .Select(static i => ($"X-{i}", $"X-Out-{i}"))
            .ToArray();
        using var sockets = new SocketsHttpHandler();
        using var handler = CreatePropagationHandler(
            sockets,
            new HeaderPropagationValues(),
            entries);

        // act
        var client = DirectHttp11Client.TryCreate(
            handler,
            new Uri("http://127.0.0.1:5000/graphql"),
            DefaultAccept,
            BatchingAccept,
            static (_, key) => new DirectHttp11Pool(key));

        // assert
        Assert.Equal(isAccepted, client is not null);
    }

    [Fact]
    public void TryCreate_Should_NotCallCustomHandler_When_ItIsBehindHeaderPropagation()
    {
        // arrange
        using var sockets = new SocketsHttpHandler();
        using var custom = new PassThroughDelegatingHandler(sockets);
        using var handler = CreatePropagationHandler(
            custom,
            new HeaderPropagationValues(),
            ("X-A", "X-Out"));

        // act
        var client = DirectHttp11Client.TryCreate(
            handler,
            new Uri("http://127.0.0.1:5000/graphql"),
            DefaultAccept,
            BatchingAccept,
            static (_, key) => new DirectHttp11Pool(key));

        // assert
        Assert.Null(client);
        Assert.Equal(0, custom.CallCount);
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_idle")]
    private static extern ref DirectHttp11Connection?[] GetIdleConnections(DirectHttp11Pool pool);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "HandOver")]
    private static extern void HandOver(
        DirectHttp11Pool pool,
        DirectHttp11Connection connection,
        TaskCompletionSource<DirectHttp11Connection?> waiter);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_waiters")]
    private static extern ref Queue<TaskCompletionSource<DirectHttp11Connection?>>? GetWaiters(
        DirectHttp11Pool pool);

    private static DirectHttp11Client CreateClient(
        Uri uri,
        HttpMessageHandler handler,
        DirectHttp11Pool pool)
        => DirectHttp11Client.TryCreate(
            handler,
            uri,
            DefaultAccept,
            BatchingAccept,
            (_, _) => pool)!;

    /// <summary>
    /// Creates a handler that sends the captured headers <c>X-A</c> and <c>X-B</c> as <c>X-Out</c>.
    /// </summary>
    private static HeaderPropagationMessageHandler CreatePropagationHandler(
        SocketsHttpHandler innerHandler,
        HeaderPropagationValues values)
        => CreatePropagationHandler(innerHandler, values, ("X-A", "X-Out"), ("X-B", "X-Out"));

    private static HeaderPropagationMessageHandler CreatePropagationHandler(
        HttpMessageHandler innerHandler,
        HeaderPropagationValues values,
        params (string CapturedName, string OutboundName)[] entries)
    {
        var options = new HeaderPropagationMessageHandlerOptions();

        foreach (var (capturedName, outboundName) in entries)
        {
            options.Headers.Add(capturedName, outboundName);
        }

        return new HeaderPropagationMessageHandler(options, values) { InnerHandler = innerHandler };
    }

    private static VariableValues CreateVariables(ReadOnlySequence<byte> json)
        => new(CompactPath.Root, JsonSegment.Create(json));

    /// <summary>
    /// Sends one operation and returns the request that the server got. The headers are only
    /// propagated when <paramref name="propagatedHeaders"/> is not <see langword="null"/>.
    /// </summary>
    private static async Task<string> SendAsync(
        string query,
        VariableValues variables,
        ErrorHandlingMode? onError,
        Dictionary<string, StringValues>? propagatedHeaders)
    {
        await using var server = new LoopbackHttpServer(
            (stream, _) => LoopbackHttpServer.WriteJsonResponse(stream, Answer));
        using var sockets = new SocketsHttpHandler();
        var propagation = new HeaderPropagationValues { Headers = propagatedHeaders };
        using var handler = CreatePropagationHandler(sockets, propagation);
        var client = CreateClient(
            server.Uri,
            propagatedHeaders is null ? sockets : handler,
            CreatePool(server.Uri, sockets));
        using var arena = new MemoryArena();

        await client.TryExecuteSingleAsync(
            Encoding.UTF8.GetBytes(query),
            variables,
            onError,
            arena,
            shape: null,
            TestContext.Current.CancellationToken);
        return GetRequest(server);
    }

    /// <summary>
    /// Gets the only request that the server got, with <c>localhost</c> as its host.
    /// </summary>
    private static string GetRequest(LoopbackHttpServer server)
        => Assert.Single(GetRequests(server));

    private static IEnumerable<string> GetRequests(LoopbackHttpServer server)
        => server.CapturedRequests.Select(
            request => request.Replace(
                server.Uri.Authority,
                "localhost",
                StringComparison.Ordinal));

    private static string CreateRequest(
        int contentLength,
        string body,
        string propagatedHeaders = "",
        string accept = DefaultAccept)
        => "POST /graphql HTTP/1.1\r\n"
            + "Host: localhost\r\n"
            + "Content-Type: application/json; charset=utf-8\r\n"
            + $"Accept: {accept}\r\n"
            + propagatedHeaders
            + $"Content-Length: {contentLength}\r\n"
            + "\r\n"
            + body;

    private static async Task<string> ExecuteAsync(
        DirectHttp11Client client,
        string query,
        IMemoryArena arena,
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

    /// <summary>
    /// Creates a socket whose local port refuses connections until it is disposed.
    /// </summary>
    private static Socket CreateRefusingSocket()
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        return socket;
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

    /// <summary>
    /// An arena that sets an event when memory is rented. The client rents the memory for a body
    /// after it has received the headers.
    /// </summary>
    private sealed class SignalingArena(MemoryArena inner, ManualResetEventSlim isRented)
        : IMemoryArena
    {
        public MemorySegment Rent(int size)
        {
            isRented.Set();
            return inner.Rent(size);
        }

        public MemorySegment[] RentSegmentTable(int minLength)
            => inner.RentSegmentTable(minLength);

        public void GrowSegmentTable(ref MemorySegment[] table)
            => inner.GrowSegmentTable(ref table);
    }

    private sealed class PassThroughDelegatingHandler(HttpMessageHandler inner)
        : DelegatingHandler(inner)
    {
        public int CallCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            CallCount++;
            return base.SendAsync(request, cancellationToken);
        }
    }

    /// <summary>
    /// A proxy that counts its calls and allows the direct transport when it is asked.
    /// </summary>
    private sealed class BypassedProxy : IWebProxy
    {
        public int CallCount { get; private set; }

        public ICredentials? Credentials { get; set; }

        public Uri? GetProxy(Uri destination)
        {
            CallCount++;
            return null;
        }

        public bool IsBypassed(Uri host)
        {
            CallCount++;
            return true;
        }
    }
}
