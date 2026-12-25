using System.Buffers.Text;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using HotChocolate.Buffers;
using HotChocolate.Fusion.Execution;
using HotChocolate.Fusion.Text.Json;
using HotChocolate.Fusion.Transport.Serialization;
using HotChocolate.Language;
using HotChocolate.Text.Json;
using Microsoft.Extensions.Primitives;

namespace HotChocolate.Fusion.Transport.Http;

internal readonly struct DirectHttp11Outcome(
    bool handled,
    SourceResultDocument? document,
    string? rawContentType)
{
    public static DirectHttp11Outcome Fallback => default;

    public bool Handled { get; } = handled;

    public SourceResultDocument? Document { get; } = document;

    public string? RawContentType { get; } = rawContentType;
}

/// <summary>
/// Sends GraphQL over HTTP/1.1 POST requests directly over pooled keep-alive sockets and streams
/// UTF-8 JSON responses directly into an <see cref="IMemoryArena"/>.
/// </summary>
internal sealed class DirectHttp11Client
{
    private const string LifetimeTrackingHandlerTypeName =
        "Microsoft.Extensions.Http.LifetimeTrackingHttpMessageHandler";
    private const int DirectArenaReadThreshold = 4096;
    private const int MaxHeaderBytes = 64 * 1024;
    private const int DefaultMaxResponseHeadersLength = 64;

    private const string JsonUtf8ContentType = $"{ContentType.Json}; charset=utf-8";
    private const string GraphQLUtf8ContentType = $"{ContentType.GraphQL}; charset=utf-8";

    private static ReadOnlySpan<byte> GraphQLUtf8ContentTypeBytes =>
        "application/graphql-response+json; charset=utf-8"u8;
    private static ReadOnlySpan<byte> JsonUtf8ContentTypeBytes =>
        "application/json; charset=utf-8"u8;
    private static ReadOnlySpan<byte> GraphQLMediaTypeBytes =>
        "application/graphql-response+json"u8;
    private static ReadOnlySpan<byte> JsonMediaTypeBytes =>
        "application/json"u8;
    private static ReadOnlySpan<byte> HeaderTerminator => "\r\n\r\n"u8;
    private static ReadOnlySpan<byte> CrLf => "\r\n"u8;
    private static ReadOnlySpan<byte> FinalChunkLine => "\r\n0\r\n"u8;

    private readonly DirectHttp11Pool _pool;
    private readonly DirectHttp11HeaderPropagator? _headerPropagator;
    private readonly SocketsHttpHandler _socketsHandler;
    private readonly Uri _baseAddress;
    private readonly byte[] _defaultHeaderPrefix;
    private readonly byte[] _batchingHeaderPrefix;
    private readonly bool _useCookies;
    private bool _requiresHttpClient;

    private DirectHttp11Client(
        DirectHttp11Pool pool,
        DirectHttp11HeaderPropagator? headerPropagator,
        SocketsHttpHandler socketsHandler,
        Uri baseAddress,
        byte[] defaultHeaderPrefix,
        byte[] batchingHeaderPrefix)
    {
        _pool = pool;
        _headerPropagator = headerPropagator;
        _socketsHandler = socketsHandler;
        _baseAddress = baseAddress;
        _defaultHeaderPrefix = defaultHeaderPrefix;
        _batchingHeaderPrefix = batchingHeaderPrefix;
        _useCookies = socketsHandler.UseCookies;
        FollowsRedirects = socketsHandler.AllowAutoRedirect;
    }

    /// <summary>
    /// Gets whether redirects are followed. The caller then sends an operation that was redirected
    /// a second time through <see cref="HttpClient"/>, so only queries may be executed.
    /// </summary>
    public bool FollowsRedirects { get; }

    public static DirectHttp11Client? TryCreate(
        HttpMessageHandler handler,
        Uri baseAddress,
        string defaultAcceptHeader,
        string batchingAcceptHeader,
        Func<SocketsHttpHandler, DirectHttp11PoolKey, DirectHttp11Pool> getOrCreatePool)
    {
        if (!baseAddress.IsAbsoluteUri
            || !baseAddress.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
            || !string.IsNullOrEmpty(baseAddress.UserInfo))
        {
            return null;
        }

        DelegatingHandler? propagationHandler = null;
        var current = handler;

        while (current is DelegatingHandler delegating)
        {
            var typeName = delegating.GetType().FullName;

            if (typeName == DirectHttp11HeaderPropagator.HandlerTypeName
                && propagationHandler is null)
            {
                propagationHandler = delegating;
            }
            else if (typeName != LifetimeTrackingHandlerTypeName)
            {
                return null;
            }

            current = delegating.InnerHandler;
        }

        if (current is not SocketsHttpHandler socketsHandler)
        {
            return null;
        }

        if (!IsSupportedSocketsHandler(socketsHandler, baseAddress))
        {
            return null;
        }

        DirectHttp11HeaderPropagator? headerPropagator = null;

        if (propagationHandler is not null
            && !DirectHttp11HeaderPropagator.TryCreate(propagationHandler, out headerPropagator))
        {
            return null;
        }

        if (!IsAsciiHeaderValue(defaultAcceptHeader) || !IsAsciiHeaderValue(batchingAcceptHeader))
        {
            return null;
        }

        var pathAndQuery = baseAddress.PathAndQuery;
        var authority = baseAddress.Authority;

        if (!IsAsciiHeaderValue(pathAndQuery) || !IsAsciiHeaderValue(authority))
        {
            return null;
        }

        var defaultPrefix = BuildRequestHeaderPrefix(pathAndQuery, authority, defaultAcceptHeader);
        var batchingPrefix = BuildRequestHeaderPrefix(pathAndQuery, authority, batchingAcceptHeader);

        var poolKey = new DirectHttp11PoolKey(
            baseAddress.IdnHost,
            baseAddress.Port,
            socketsHandler.MaxConnectionsPerServer,
            socketsHandler.ConnectTimeout,
            socketsHandler.PooledConnectionLifetime,
            socketsHandler.PooledConnectionIdleTimeout);

        var pool = getOrCreatePool(socketsHandler, poolKey);
        return new DirectHttp11Client(
            pool,
            headerPropagator,
            socketsHandler,
            baseAddress,
            defaultPrefix,
            batchingPrefix);
    }

    public ValueTask<DirectHttp11Outcome> TryExecuteSingleAsync(
        ReadOnlyMemory<byte> query,
        VariableValues variables,
        ErrorHandlingMode? onError,
        IMemoryArena arena,
        SourceResultShape? shape,
        CancellationToken cancellationToken)
        => ExecuteAsync(
            batch: null,
            query,
            variables.Values,
            onError,
            arena,
            shape,
            cancellationToken);

    public ValueTask<DirectHttp11Outcome> TryExecuteBatchBodyAsync(
        IRequestBody body,
        IMemoryArena arena,
        SourceResultShape? shape,
        CancellationToken cancellationToken)
        => ExecuteAsync(
            body,
            query: default,
            variables: default,
            onError: null,
            arena,
            shape,
            cancellationToken);

    /// <summary>
    /// Executes <paramref name="batch"/>, or a single operation when it is
    /// <see langword="null"/>.
    /// </summary>
    private ValueTask<DirectHttp11Outcome> ExecuteAsync(
        IRequestBody? batch,
        ReadOnlyMemory<byte> query,
        in JsonSegment variables,
        ErrorHandlingMode? onError,
        IMemoryArena arena,
        SourceResultShape? shape,
        CancellationToken cancellationToken)
    {
        if (RequiresHttpClient() || Activity.Current is not null)
        {
            return new ValueTask<DirectHttp11Outcome>(DirectHttp11Outcome.Fallback);
        }

        IDictionary<string, StringValues>? headers = null;

        if (_headerPropagator?.TryGetHeaders(out headers) is false)
        {
            return new ValueTask<DirectHttp11Outcome>(DirectHttp11Outcome.Fallback);
        }

        var sendBuffer = TryWriteHeaders(batch, ref headers);

        if (sendBuffer is null)
        {
            return new ValueTask<DirectHttp11Outcome>(DirectHttp11Outcome.Fallback);
        }

        ValueTask<DirectHttp11Connection> acquire;

        try
        {
            acquire = _pool.AcquireAsync(cancellationToken);
        }
        catch
        {
            DirectHttp11SendBuffer.Return(sendBuffer);
            throw;
        }

        if (acquire.IsCompletedSuccessfully)
        {
            return WriteAndSendAsync(
                acquire.Result,
                sendBuffer,
                headers,
                batch,
                query,
                in variables,
                onError,
                arena,
                shape,
                cancellationToken);
        }

        // A waiting call holds no send buffer.
        DirectHttp11SendBuffer.Return(sendBuffer);

        return batch is null
            ? WaitAndExecuteSingleAsync(
                acquire,
                headers,
                query,
                variables,
                onError,
                arena,
                shape,
                cancellationToken)
            : WaitAndExecuteBatchAsync(
                acquire,
                headers,
                batch,
                arena,
                shape,
                cancellationToken);
    }

    /// <summary>
    /// Returns whether a call was redirected or the handler has cookies. Both leave all further
    /// calls to <see cref="HttpClient"/>.
    /// </summary>
    private bool RequiresHttpClient()
    {
        if (Volatile.Read(ref _requiresHttpClient))
        {
            return true;
        }

        if (!_useCookies || _socketsHandler.CookieContainer.Count == 0)
        {
            return false;
        }

        Volatile.Write(ref _requiresHttpClient, true);
        return true;
    }

    /// <summary>
    /// Waits for the connection and writes the request once it has it.
    /// </summary>
    private async ValueTask<DirectHttp11Outcome> WaitAndExecuteSingleAsync(
        ValueTask<DirectHttp11Connection> acquire,
        IDictionary<string, StringValues>? headers,
        ReadOnlyMemory<byte> query,
        JsonSegment variables,
        ErrorHandlingMode? onError,
        IMemoryArena arena,
        SourceResultShape? shape,
        CancellationToken cancellationToken)
    {
        var conn = await acquire.ConfigureAwait(false);
        return await WriteAndSendAsync(
            conn,
            sendBuffer: null,
            headers,
            batch: null,
            query,
            in variables,
            onError,
            arena,
            shape,
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc cref="WaitAndExecuteSingleAsync"/>
    private async ValueTask<DirectHttp11Outcome> WaitAndExecuteBatchAsync(
        ValueTask<DirectHttp11Connection> acquire,
        IDictionary<string, StringValues>? headers,
        IRequestBody batch,
        IMemoryArena arena,
        SourceResultShape? shape,
        CancellationToken cancellationToken)
    {
        var conn = await acquire.ConfigureAwait(false);
        return await WriteAndSendAsync(
            conn,
            sendBuffer: null,
            headers,
            batch,
            query: default,
            variables: default,
            onError: null,
            arena,
            shape,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Writes the body, and the headers when <paramref name="sendBuffer"/> is
    /// <see langword="null"/>, sends the request over the connection and reads the answer.
    /// The connection is returned or discarded once, also when this fails.
    /// </summary>
    private ValueTask<DirectHttp11Outcome> WriteAndSendAsync(
        DirectHttp11Connection conn,
        DirectHttp11SendBuffer? sendBuffer,
        IDictionary<string, StringValues>? headers,
        IRequestBody? batch,
        ReadOnlyMemory<byte> query,
        in JsonSegment variables,
        ErrorHandlingMode? onError,
        IMemoryArena arena,
        SourceResultShape? shape,
        CancellationToken cancellationToken)
    {
        // Another call can have changed the result since this one asked for the connection.
        if (RequiresHttpClient())
        {
            if (sendBuffer is not null)
            {
                DirectHttp11SendBuffer.Return(sendBuffer);
            }

            _pool.Discard(conn);
            return new ValueTask<DirectHttp11Outcome>(DirectHttp11Outcome.Fallback);
        }

        try
        {
            sendBuffer ??= TryWriteHeaders(batch, ref headers);

            if (sendBuffer is not null)
            {
                WriteBody(sendBuffer, batch, query, in variables, onError);
            }
        }
        catch
        {
            _pool.Discard(conn);
            throw;
        }

        if (sendBuffer is null)
        {
            _pool.Discard(conn);
            return new ValueTask<DirectHttp11Outcome>(DirectHttp11Outcome.Fallback);
        }

        return SendAndReadAsync(conn, sendBuffer, arena, shape, cancellationToken);
    }

    /// <summary>
    /// Writes the headers into a rented send buffer, which then belongs to the caller, and sets
    /// <paramref name="headers"/> to <see langword="null"/> when none of them is propagated.
    /// Returns <see langword="null"/> when they require falling back to <see cref="HttpClient"/>.
    /// </summary>
    internal DirectHttp11SendBuffer? TryWriteHeaders(
        IRequestBody? batch,
        ref IDictionary<string, StringValues>? headers)
    {
        var headerPrefix = batch is null ? _defaultHeaderPrefix : _batchingHeaderPrefix;
        var sendBuffer = DirectHttp11SendBuffer.Rent();

        if (headers is null)
        {
            sendBuffer.ReserveHeaders(headerPrefix.Length);
            sendBuffer.Write(headerPrefix);
        }
        else if (!_headerPropagator!.TryWriteTo(sendBuffer, headerPrefix, headers))
        {
            DirectHttp11SendBuffer.Return(sendBuffer);
            return null;
        }
        else if (sendBuffer.Length == headerPrefix.Length)
        {
            headers = null;
        }

        return sendBuffer;
    }

    /// <summary>
    /// Writes the body behind the headers and completes the request.
    /// </summary>
    internal static void WriteBody(
        DirectHttp11SendBuffer sendBuffer,
        IRequestBody? batch,
        ReadOnlyMemory<byte> query,
        in JsonSegment variables,
        ErrorHandlingMode? onError)
    {
        sendBuffer.BeginBody();

        if (batch is null)
        {
            WriteSingleOperationJson(sendBuffer, query.Span, in variables, onError);
        }
        else
        {
            batch.WriteTo(sendBuffer.ResetWriter());
        }

        sendBuffer.FinalizeRequest();
    }

    /// <summary>
    /// Sends the payload of the buffer, returns the buffer and reads the answer.
    /// The connection is returned or discarded once, also when this fails.
    /// </summary>
    private async ValueTask<DirectHttp11Outcome> SendAndReadAsync(
        DirectHttp11Connection conn,
        DirectHttp11SendBuffer sendBuffer,
        IMemoryArena arena,
        SourceResultShape? shape,
        CancellationToken cancellationToken)
    {
        var buffered = 0;
        int headerBlockEnd;

        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            var sent = conn.Socket.Send(
                sendBuffer.Payload.Span,
                SocketFlags.None,
                out var sendError);

            if (sendError is not SocketError.Success and not SocketError.WouldBlock)
            {
                throw Execution.ThrowHelper.SocketFailed(sendError);
            }

            // Sends what the socket did not take at once.
            while (sent < sendBuffer.Payload.Length)
            {
                sent += await conn.Socket
                    .SendAsync(sendBuffer.Payload[sent..], SocketFlags.None, cancellationToken)
                    .ConfigureAwait(false);
            }

            DirectHttp11SendBuffer.Return(sendBuffer);
            var receive = conn.TakeReceive();

            while (true)
            {
                var received = await receive.ConfigureAwait(false);

                if (received == 0)
                {
                    throw Execution.ThrowHelper.ResponseHeadersEndedPrematurely();
                }

                var recvBuf = conn.RecvBuffer;
                var searchStart = Math.Max(0, buffered - 3);
                buffered += received;

                var idx = FindHeaderTerminator(
                    recvBuf.AsSpan(searchStart, buffered - searchStart));

                if (idx >= 0)
                {
                    headerBlockEnd = searchStart + idx + HeaderTerminator.Length;
                    break;
                }

                if (buffered == recvBuf.Length)
                {
                    if (recvBuf.Length >= MaxHeaderBytes)
                    {
                        throw Execution.ThrowHelper.ResponseHeadersTooLarge();
                    }

                    var grown = new byte[Math.Min(recvBuf.Length * 2, MaxHeaderBytes)];
                    Buffer.BlockCopy(recvBuf, 0, grown, 0, buffered);
                    recvBuf = conn.RecvBuffer = grown;
                }

                receive = conn.Socket.ReceiveAsync(
                    recvBuf.AsMemory(buffered),
                    SocketFlags.None,
                    cancellationToken);
            }
        }
        catch (SocketException ex)
        {
            _pool.Discard(conn);
            throw Execution.ThrowHelper.SocketFailed(ex);
        }
        catch
        {
            _pool.Discard(conn);
            throw;
        }

        // The connection belongs to ReadResponseAsync from here on.
        return await ReadResponseAsync(
            conn,
            conn.RecvBuffer,
            headerBlockEnd,
            buffered,
            arena,
            shape,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads the answer whose first header block ends at <paramref name="headerBlockEnd"/>.
    /// The connection is returned or discarded once, also when this fails.
    /// </summary>
    private async ValueTask<DirectHttp11Outcome> ReadResponseAsync(
        DirectHttp11Connection? conn,
        byte[] recvBuf,
        int headerBlockEnd,
        int bufferedEnd,
        IMemoryArena arena,
        SourceResultShape? shape,
        CancellationToken cancellationToken)
    {
        var keepAlive = false;

        try
        {
            // Skip any 1xx interim responses (such as 100 Continue).
            ResponseHeaders parsedHeaders;
            var headerStart = 0;

            while (true)
            {
                parsedHeaders = ParseResponseHeaders(
                    conn!,
                    recvBuf.AsSpan(headerStart, headerBlockEnd - headerStart));

                if (IsInterimStatusCode(parsedHeaders.StatusCode))
                {
                    headerStart = headerBlockEnd;

                    while (true)
                    {
                        var nextEnd = FindHeaderTerminator(recvBuf.AsSpan(headerStart, bufferedEnd - headerStart));

                        if (nextEnd >= 0)
                        {
                            headerBlockEnd = headerStart + nextEnd + HeaderTerminator.Length;
                            break;
                        }

                        var (newHeaderStart, newBufferedEnd, received) = await FillHeaderBufferAsync(
                            conn!,
                            headerStart,
                            bufferedEnd,
                            cancellationToken).ConfigureAwait(false);
                        recvBuf = conn!.RecvBuffer;
                        headerStart = newHeaderStart;
                        bufferedEnd = newBufferedEnd;

                        if (received == 0)
                        {
                            throw Execution.ThrowHelper.ResponseHeadersEndedPrematurely();
                        }
                    }

                    continue;
                }

                break;
            }

            // HttpClient sends the redirected query again and gets all further calls.
            if (FollowsRedirects
                && parsedHeaders.StatusCode is 300 or 301 or 302 or 303 or 307 or 308)
            {
                Volatile.Write(ref _requiresHttpClient, true);
                return DirectHttp11Outcome.Fallback;
            }

            // An answer without a body has already ended, also when it is rejected below.
            keepAlive = parsedHeaders.KeepAlive
                && parsedHeaders.StatusCode is 204 or 304
                && bufferedEnd == headerBlockEnd;

            if (parsedHeaders.MediaKind == MediaKind.None)
            {
                cancellationToken.ThrowIfCancellationRequested();
                EnsureSuccessStatusCode(parsedHeaders.StatusCode);
                throw Execution.ThrowHelper.UnexpectedResponseContentType();
            }

            if (parsedHeaders.MediaKind == MediaKind.Json)
            {
                EnsureSuccessStatusCode(parsedHeaders.StatusCode);
            }
            else if (parsedHeaders.MediaKind != MediaKind.GraphQL)
            {
                cancellationToken.ThrowIfCancellationRequested();
                EnsureSuccessStatusCode(parsedHeaders.StatusCode);
                throw Execution.ThrowHelper.UnexpectedResponseContentType();
            }

            var bodyStart = headerBlockEnd;
            SourceResultDocument document;

            if (!parsedHeaders.IsUtf8)
            {
                (document, var hasExtraBytes) = await ReadTranscodedBodyAsync(
                    conn!,
                    bodyStart,
                    bufferedEnd,
                    parsedHeaders,
                    arena,
                    shape,
                    cancellationToken).ConfigureAwait(false);
                keepAlive = parsedHeaders.KeepAlive
                    && !hasExtraBytes
                    && (parsedHeaders.IsChunked || parsedHeaders.HasContentLength);
            }
            else if (parsedHeaders.IsChunked)
            {
                var (chunks, usedChunks, lastLength, canReuse, dataEnd, unreadBytes) =
                    await ReadChunkedIntoArenaAsync(
                        conn!,
                        bodyStart,
                        bufferedEnd,
                        arena,
                        cancellationToken).ConfigureAwait(false);

                if (!parsedHeaders.KeepAlive)
                {
                    canReuse = false;
                }

                if (canReuse is true)
                {
                    _pool.Return(conn!);
                    conn = null;
                }

                // Parse while any trailing 0\r\n\r\n packet is still in flight from the server.
                document = SourceResultDocument.ParseFilled(arena, chunks, usedChunks, lastLength, shape);

                if (canReuse is null)
                {
                    // The drain now owns the connection and does not delay the caller.
                    _ = DrainChunkedEndAsync(conn!, dataEnd, unreadBytes);
                    conn = null;
                }
            }
            else if (parsedHeaders.HasContentLength)
            {
                document = await ReadFixedLengthIntoArenaAsync(
                    conn!,
                    bodyStart,
                    bufferedEnd,
                    parsedHeaders.ContentLength,
                    arena,
                    shape,
                    cancellationToken).ConfigureAwait(false);
                keepAlive = parsedHeaders.KeepAlive
                    && bufferedEnd - bodyStart <= parsedHeaders.ContentLength;
            }
            else
            {
                document = await ReadUntilEofIntoArenaAsync(
                    conn!,
                    bodyStart,
                    bufferedEnd,
                    arena,
                    shape,
                    cancellationToken).ConfigureAwait(false);
                keepAlive = false;
            }

            return new DirectHttp11Outcome(
                handled: true,
                document,
                parsedHeaders.RawContentType);
        }
        catch (SocketException ex)
        {
            throw Execution.ThrowHelper.SocketFailed(ex);
        }
        finally
        {
            if (conn is not null)
            {
                if (keepAlive)
                {
                    _pool.Return(conn);
                }
                else
                {
                    _pool.Discard(conn);
                }
            }
        }
    }

    /// <summary>
    /// Reads the end of a chunked answer, then returns the connection or discards it. The first
    /// <paramref name="buffered"/> bytes of that end are at the start of the receive buffer. They
    /// were received at <paramref name="dataEnd"/>.
    /// </summary>
    private async Task DrainChunkedEndAsync(
        DirectHttp11Connection conn,
        int dataEnd,
        int buffered)
    {
        var timeout = _socketsHandler.ResponseDrainTimeout;
        var maxLength = _socketsHandler.MaxResponseDrainSize;
        var recvBuf = conn.RecvBuffer;
        bool? canReuse = null;
        var isLimited = false;

        try
        {
            while (canReuse is null && buffered < recvBuf.Length && buffered < maxLength)
            {
                var receive = conn.Socket.ReceiveAsync(
                    recvBuf.AsMemory(buffered),
                    SocketFlags.None,
                    conn.DrainCancellation.Token);

                if (!isLimited && !receive.IsCompleted)
                {
                    conn.CancelDrainAfter(timeout);
                    isLimited = true;
                }

                var received = await receive.ConfigureAwait(false);
                buffered += received;
                canReuse = received == 0 ? false : IsChunkedEnd(recvBuf.AsSpan(0, buffered));

                // The next answer of this size then needs only one receive.
                if (dataEnd + buffered > recvBuf.Length)
                {
                    recvBuf = conn.ExpandRecvBuffer();
                }
            }
        }
        catch
        {
            // The connection is discarded below.
        }

        // The timeout must no longer be able to end a receive of the next request.
        if (canReuse is true && (!isLimited || conn.DrainCancellation.TryReset()))
        {
            _pool.Return(conn);
        }
        else
        {
            _pool.Discard(conn);
        }
    }

    /// <summary>
    /// Checks the bytes behind the data of the last chunk. Returns <see langword="true"/> when they
    /// are exactly the end of the answer, <see langword="null"/> when more bytes are needed, and
    /// <see langword="false"/> when the connection cannot be used again.
    /// </summary>
    private static bool? IsChunkedEnd(ReadOnlySpan<byte> buffered)
    {
        var lineLength = Math.Min(buffered.Length, FinalChunkLine.Length);

        if (!FinalChunkLine.StartsWith(buffered[..lineLength])
            && !buffered.StartsWith("\r\n0;"u8))
        {
            return false;
        }

        var emptyLine = buffered.IndexOf(HeaderTerminator);

        if (emptyLine < 0)
        {
            return null;
        }

        return emptyLine + HeaderTerminator.Length == buffered.Length;
    }

    private static async ValueTask<(int HeaderStart, int BufferedEnd, int Received)> FillHeaderBufferAsync(
        DirectHttp11Connection conn,
        int headerStart,
        int bufferedEnd,
        CancellationToken cancellationToken)
    {
        var recvBuf = bufferedEnd == conn.RecvBuffer.Length
            ? conn.ExpandRecvBuffer()
            : conn.RecvBuffer;

        if (bufferedEnd == recvBuf.Length)
        {
            if (headerStart > 0)
            {
                var remaining = bufferedEnd - headerStart;
                Buffer.BlockCopy(recvBuf, headerStart, recvBuf, 0, remaining);
                headerStart = 0;
                bufferedEnd = remaining;
            }
            else if (recvBuf.Length >= MaxHeaderBytes)
            {
                throw Execution.ThrowHelper.ResponseHeadersTooLarge();
            }
            else
            {
                var grown = new byte[Math.Min(recvBuf.Length * 2, MaxHeaderBytes)];
                Buffer.BlockCopy(recvBuf, 0, grown, 0, bufferedEnd);
                recvBuf = conn.RecvBuffer = grown;
            }
        }

        var received = await conn.Socket
            .ReceiveAsync(recvBuf.AsMemory(bufferedEnd), SocketFlags.None, cancellationToken)
            .ConfigureAwait(false);

        return (headerStart, bufferedEnd + received, received);
    }

    private static async ValueTask<SourceResultDocument> ReadFixedLengthIntoArenaAsync(
        DirectHttp11Connection conn,
        int bodyStart,
        int bufferedEnd,
        long contentLength,
        IMemoryArena arena,
        SourceResultShape? shape,
        CancellationToken cancellationToken)
    {
        var recvBuf = conn.RecvBuffer;

        if (GraphQLHttpResponse.TryRentWholeChunk(arena, contentLength, out var chunk))
        {
            var length = (int)contentLength;
            var alreadyBuffered = Math.Min(bufferedEnd - bodyStart, length);

            if (alreadyBuffered > 0)
            {
                recvBuf.AsSpan(bodyStart, alreadyBuffered).CopyTo(chunk.Span);
            }

            // The next answer of this size then needs only one receive.
            if (bodyStart + length > recvBuf.Length
                && bodyStart + length <= DirectHttp11Connection.MaxRetainedRecvBufferSize)
            {
                conn.ExpandRecvBuffer();
            }

            var filled = alreadyBuffered;

            while (filled < length)
            {
                var n = await conn.Socket
                    .ReceiveAsync(chunk.Memory[filled..length], SocketFlags.None, cancellationToken)
                    .ConfigureAwait(false);

                if (n == 0)
                {
                    throw Execution.ThrowHelper.ResponseEndedPrematurely();
                }

                filled += n;
            }

            var segments = arena.RentSegmentTable(1);
            segments[0] = new MemorySegment(chunk.Buffer, chunk.Offset, length);

            return SourceResultDocument.ParseFilled(
                arena,
                segments,
                usedChunks: 1,
                lastLength: length,
                shape);
        }

        var chunks = arena.RentSegmentTable(64);
        var chunkIndex = 0;
        var chunkSize = SourceResultDocument.GetDataChunkSize(0);
        var current = chunks[0] = arena.Rent(chunkSize);
        var position = 0;
        var remaining = contentLength;

        var initialBuffered = (int)Math.Min(bufferedEnd - bodyStart, remaining);

        if (initialBuffered > 0)
        {
            AppendSpanToArena(
                recvBuf.AsSpan(bodyStart, initialBuffered),
                arena,
                ref chunks,
                ref chunkIndex,
                ref chunkSize,
                ref current,
                ref position);
            remaining -= initialBuffered;
        }

        if (remaining > 0)
        {
            recvBuf = conn.ExpandRecvBuffer();
        }

        while (remaining > 0)
        {
            if (position == chunkSize)
            {
                AdvanceArenaChunk(
                    arena,
                    ref chunks,
                    ref chunkIndex,
                    ref chunkSize,
                    ref current,
                    ref position);
            }

            var spaceInArenaChunk = chunkSize - position;

            if (spaceInArenaChunk >= DirectArenaReadThreshold && remaining >= DirectArenaReadThreshold)
            {
                var toRead = (int)Math.Min(spaceInArenaChunk, remaining);
                var n = await conn.Socket
                    .ReceiveAsync(current.Memory.Slice(position, toRead), SocketFlags.None, cancellationToken)
                    .ConfigureAwait(false);

                if (n == 0)
                {
                    throw Execution.ThrowHelper.ResponseEndedPrematurely();
                }

                position += n;
                remaining -= n;
            }
            else
            {
                var toRead = (int)Math.Min(recvBuf.Length, remaining);
                var n = await conn.Socket
                    .ReceiveAsync(recvBuf.AsMemory(0, toRead), SocketFlags.None, cancellationToken)
                    .ConfigureAwait(false);

                if (n == 0)
                {
                    throw Execution.ThrowHelper.ResponseEndedPrematurely();
                }

                AppendSpanToArena(
                    recvBuf.AsSpan(0, n),
                    arena,
                    ref chunks,
                    ref chunkIndex,
                    ref chunkSize,
                    ref current,
                    ref position);
                remaining -= n;
            }
        }

        return SourceResultDocument.ParseFilled(arena, chunks, chunkIndex + 1, position, shape);
    }

    /// <summary>
    /// Reads a chunked body until its root JSON value has ended. <c>CanReuse</c> has the meaning of
    /// <see cref="IsChunkedEnd"/>, and when it is <see langword="null"/>, the first
    /// <c>UnreadBytes</c> bytes of the receive buffer were received behind the data, which ended at
    /// <c>DataEnd</c>.
    /// </summary>
    private static async ValueTask<(
        MemorySegment[] Chunks,
        int UsedChunks,
        int LastLength,
        bool? CanReuse,
        int DataEnd,
        int UnreadBytes)>
        ReadChunkedIntoArenaAsync(
            DirectHttp11Connection conn,
            int bufPos,
            int bufEnd,
            IMemoryArena arena,
            CancellationToken cancellationToken)
    {
        var chunks = arena.RentSegmentTable(64);
        var chunkIndex = 0;
        var chunkSize = SourceResultDocument.GetDataChunkSize(0);
        var current = chunks[0] = arena.Rent(chunkSize);
        var position = 0;
        var scanner = default(JsonRootEndScanner);
        var rootEnded = false;
        bool? canReuse;
        var unreadBytes = 0;

        while (true)
        {
            var chunkLength = await ReadChunkSizeLineAsync(
                conn,
                bufPos,
                bufEnd,
                cancellationToken).ConfigureAwait(false);
            bufPos = chunkLength.BufPos;
            bufEnd = chunkLength.BufEnd;

            var recvBuf = conn.RecvBuffer;
            var remainingInChunk = chunkLength.Size;

            if (remainingInChunk == 0)
            {
                canReuse = !await ConsumeTrailersAsync(
                    conn,
                    bufPos,
                    bufEnd,
                    cancellationToken).ConfigureAwait(false);
                break;
            }

            // Copy any bytes of this chunk that are already sitting in recvBuf.
            var bufferedAvail = bufEnd - bufPos;

            if (bufferedAvail > 0)
            {
                var toCopy = (int)Math.Min(bufferedAvail, remainingInChunk);
                var slice = recvBuf.AsSpan(bufPos, toCopy);
                ScanRootEnd(ref scanner, ref rootEnded, slice);
                AppendSpanToArena(
                    slice,
                    arena,
                    ref chunks,
                    ref chunkIndex,
                    ref chunkSize,
                    ref current,
                    ref position);
                bufPos += toCopy;
                remainingInChunk -= toCopy;
            }

            if (remainingInChunk > 0)
            {
                recvBuf = conn.ExpandRecvBuffer();
            }

            while (remainingInChunk > 0)
            {
                if (position == chunkSize)
                {
                    AdvanceArenaChunk(
                        arena,
                        ref chunks,
                        ref chunkIndex,
                        ref chunkSize,
                        ref current,
                        ref position);
                }

                var spaceInArenaChunk = chunkSize - position;

                // Read directly into the arena chunk only when both the remaining chunk and arena
                // chunk are large (>= 16 KB), avoiding small multi-syscall reads on early geometric chunks.
                if (remainingInChunk >= DirectArenaReadThreshold
                    && spaceInArenaChunk >= DirectArenaReadThreshold)
                {
                    var toRead = (int)Math.Min(remainingInChunk, spaceInArenaChunk);
                    var n = await conn.Socket
                        .ReceiveAsync(current.Memory.Slice(position, toRead), SocketFlags.None, cancellationToken)
                        .ConfigureAwait(false);

                    if (n == 0)
                    {
                        throw Execution.ThrowHelper.ChunkedResponseEndedPrematurely();
                    }

                    ScanRootEnd(ref scanner, ref rootEnded, current.Span.Slice(position, n));
                    position += n;
                    remainingInChunk -= n;
                }
                else
                {
                    bufEnd = await conn.Socket
                        .ReceiveAsync(recvBuf.AsMemory(), SocketFlags.None, cancellationToken)
                        .ConfigureAwait(false);

                    if (bufEnd == 0)
                    {
                        throw Execution.ThrowHelper.ChunkedResponseEndedPrematurely();
                    }

                    var toCopy = (int)Math.Min(bufEnd, remainingInChunk);
                    var slice = recvBuf.AsSpan(0, toCopy);
                    ScanRootEnd(ref scanner, ref rootEnded, slice);
                    AppendSpanToArena(
                        slice,
                        arena,
                        ref chunks,
                        ref chunkIndex,
                        ref chunkSize,
                        ref current,
                        ref position);
                    bufPos = toCopy;
                    remainingInChunk -= toCopy;
                }
            }

            if (rootEnded)
            {
                // Stop reading so parsing overlaps with the server's final chunk write.
                var unread = recvBuf.AsSpan(bufPos, bufEnd - bufPos);
                canReuse = IsChunkedEnd(unread);

                if (canReuse is null)
                {
                    unread.CopyTo(recvBuf);
                    unreadBytes = unread.Length;
                }

                break;
            }

            // Consume the CRLF terminating this chunk's payload.
            (bufPos, bufEnd) = await ConsumeCrLfAsync(
                conn,
                bufPos,
                bufEnd,
                cancellationToken).ConfigureAwait(false);
        }

        return (chunks, chunkIndex + 1, position, canReuse, bufPos, unreadBytes);
    }

    private static void ScanRootEnd(
        ref JsonRootEndScanner scanner,
        ref bool rootEnded,
        ReadOnlySpan<byte> slice)
    {
        if (!rootEnded)
        {
            var rootEnd = scanner.Scan(slice);

            if (rootEnd >= 0)
            {
                rootEnded = JsonRootEndScanner.IsWhitespace(slice[rootEnd..]);
            }
        }
        else if (!JsonRootEndScanner.IsWhitespace(slice))
        {
            rootEnded = false;
        }
    }

    /// <summary>
    /// Reads a UTF-8 body that has neither a declared length nor chunks until its root JSON value or
    /// the connection ends.
    /// </summary>
    private static async ValueTask<SourceResultDocument> ReadUntilEofIntoArenaAsync(
        DirectHttp11Connection conn,
        int bodyStart,
        int bufferedEnd,
        IMemoryArena arena,
        SourceResultShape? shape,
        CancellationToken cancellationToken)
    {
        var recvBuf = conn.ExpandRecvBuffer();
        var chunks = arena.RentSegmentTable(64);
        var chunkIndex = 0;
        var chunkSize = SourceResultDocument.GetDataChunkSize(0);
        var current = chunks[0] = arena.Rent(chunkSize);
        var position = 0;
        var scanner = default(JsonRootEndScanner);
        var rootEnded = false;
        var received = recvBuf.AsMemory(bodyStart, bufferedEnd - bodyStart);

        while (true)
        {
            ScanRootEnd(ref scanner, ref rootEnded, received.Span);
            AppendSpanToArena(
                received.Span,
                arena,
                ref chunks,
                ref chunkIndex,
                ref chunkSize,
                ref current,
                ref position);

            if (rootEnded)
            {
                break;
            }

            var n = await conn.Socket
                .ReceiveAsync(recvBuf.AsMemory(), SocketFlags.None, cancellationToken)
                .ConfigureAwait(false);

            if (n == 0)
            {
                break;
            }

            received = recvBuf.AsMemory(0, n);
        }

        return SourceResultDocument.ParseFilled(arena, chunks, chunkIndex + 1, position, shape);
    }

    private static async ValueTask<(SourceResultDocument Document, bool HasExtraBytes)>
        ReadTranscodedBodyAsync(
            DirectHttp11Connection conn,
            int bodyStart,
            int bufferedEnd,
            ResponseHeaders headers,
            IMemoryArena arena,
            SourceResultShape? shape,
            CancellationToken cancellationToken)
    {
        var sourceEncoding = HttpTransportUtilities.GetEncoding(headers.Charset);
        using var rawWriter = new PooledArrayWriter();
        var hasExtraBytes = false;
        var recvBuf = conn.RecvBuffer;

        if (headers.IsChunked)
        {
            var bufPos = bodyStart;
            var bufEnd = bufferedEnd;

            while (true)
            {
                var line = await ReadChunkSizeLineAsync(conn, bufPos, bufEnd, cancellationToken)
                    .ConfigureAwait(false);
                bufPos = line.BufPos;
                bufEnd = line.BufEnd;
                recvBuf = conn.RecvBuffer;
                var rem = line.Size;

                if (rem == 0)
                {
                    hasExtraBytes = await ConsumeTrailersAsync(
                        conn,
                        bufPos,
                        bufEnd,
                        cancellationToken).ConfigureAwait(false);
                    break;
                }

                while (rem > 0)
                {
                    if (bufPos == bufEnd)
                    {
                        recvBuf = conn.ExpandRecvBuffer();
                        bufPos = 0;
                        bufEnd = await conn.Socket
                            .ReceiveAsync(recvBuf.AsMemory(), SocketFlags.None, cancellationToken)
                            .ConfigureAwait(false);

                        if (bufEnd == 0)
                        {
                            throw Execution.ThrowHelper.ChunkedResponseEndedPrematurely();
                        }
                    }

                    var take = (int)Math.Min(bufEnd - bufPos, rem);
                    recvBuf.AsSpan(bufPos, take).CopyTo(rawWriter.GetSpan(take));
                    rawWriter.Advance(take);
                    bufPos += take;
                    rem -= take;
                }

                (bufPos, bufEnd) = await ConsumeCrLfAsync(conn, bufPos, bufEnd, cancellationToken)
                    .ConfigureAwait(false);
            }
        }
        else if (headers.HasContentLength)
        {
            var rem = headers.ContentLength;
            hasExtraBytes = bufferedEnd - bodyStart > rem;
            var take = (int)Math.Min(bufferedEnd - bodyStart, rem);

            if (take > 0)
            {
                recvBuf.AsSpan(bodyStart, take).CopyTo(rawWriter.GetSpan(take));
                rawWriter.Advance(take);
                rem -= take;
            }

            while (rem > 0)
            {
                recvBuf = conn.ExpandRecvBuffer();
                var toRead = (int)Math.Min(recvBuf.Length, rem);
                var n = await conn.Socket
                    .ReceiveAsync(recvBuf.AsMemory(0, toRead), SocketFlags.None, cancellationToken)
                    .ConfigureAwait(false);

                if (n == 0)
                {
                    throw Execution.ThrowHelper.ResponseEndedPrematurely();
                }

                recvBuf.AsSpan(0, n).CopyTo(rawWriter.GetSpan(n));
                rawWriter.Advance(n);
                rem -= n;
            }
        }
        else
        {
            var initial = bufferedEnd - bodyStart;

            if (initial > 0)
            {
                recvBuf.AsSpan(bodyStart, initial).CopyTo(rawWriter.GetSpan(initial));
                rawWriter.Advance(initial);
            }

            recvBuf = conn.ExpandRecvBuffer();

            while (true)
            {
                var n = await conn.Socket
                    .ReceiveAsync(recvBuf.AsMemory(), SocketFlags.None, cancellationToken)
                    .ConfigureAwait(false);

                if (n == 0)
                {
                    break;
                }

                recvBuf.AsSpan(0, n).CopyTo(rawWriter.GetSpan(n));
                rawWriter.Advance(n);
            }
        }

        var utf8Bytes = sourceEncoding is not null && HttpTransportUtilities.NeedsTranscoding(sourceEncoding)
            ? Encoding.Convert(sourceEncoding, Encoding.UTF8, rawWriter.WrittenSpan.ToArray())
            : rawWriter.WrittenSpan.ToArray();

        var chunks = arena.RentSegmentTable(64);
        var chunkIndex = 0;
        var chunkSize = SourceResultDocument.GetDataChunkSize(0);
        var current = chunks[0] = arena.Rent(chunkSize);
        var position = 0;

        AppendSpanToArena(
            utf8Bytes,
            arena,
            ref chunks,
            ref chunkIndex,
            ref chunkSize,
            ref current,
            ref position);

        var document = SourceResultDocument.ParseFilled(
            arena,
            chunks,
            chunkIndex + 1,
            position,
            shape);
        return (document, hasExtraBytes);
    }

    private static async ValueTask<(long Size, int BufPos, int BufEnd)> ReadChunkSizeLineAsync(
        DirectHttp11Connection conn,
        int bufPos,
        int bufEnd,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            var available = conn.RecvBuffer.AsSpan(bufPos, bufEnd - bufPos);
            var crlfIndex = available.IndexOf(CrLf);

            if (crlfIndex >= 0)
            {
                ReadOnlySpan<byte> line = available[..crlfIndex];
                var semicolon = line.IndexOf((byte)';');

                if (semicolon >= 0)
                {
                    line = line[..semicolon];
                }

                line = TrimAsciiWhiteSpace(line);

                if (!Utf8Parser.TryParse(line, out long size, out var consumed, 'X')
                    || consumed != line.Length
                    || size < 0)
                {
                    throw Execution.ThrowHelper.InvalidChunkSize();
                }

                return (size, bufPos + crlfIndex + 2, bufEnd);
            }

            (bufPos, bufEnd) = await CompactAndFillAsync(conn, bufPos, bufEnd, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private static async ValueTask<(int BufPos, int BufEnd)> ConsumeCrLfAsync(
        DirectHttp11Connection conn,
        int bufPos,
        int bufEnd,
        CancellationToken cancellationToken)
    {
        while (bufEnd - bufPos < 2)
        {
            (bufPos, bufEnd) = await CompactAndFillAsync(conn, bufPos, bufEnd, cancellationToken)
                .ConfigureAwait(false);
        }

        var recvBuf = conn.RecvBuffer;

        if (recvBuf[bufPos] != (byte)'\r' || recvBuf[bufPos + 1] != (byte)'\n')
        {
            throw Execution.ThrowHelper.InvalidChunkTerminator();
        }

        return (bufPos + 2, bufEnd);
    }

    /// <summary>
    /// Reads to the end of a chunked answer. Returns <see langword="true"/> when bytes after the
    /// end were already received.
    /// </summary>
    private static async ValueTask<bool> ConsumeTrailersAsync(
        DirectHttp11Connection conn,
        int bufPos,
        int bufEnd,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            var available = conn.RecvBuffer.AsSpan(bufPos, bufEnd - bufPos);
            var crlfIndex = available.IndexOf(CrLf);

            if (crlfIndex >= 0)
            {
                bufPos += crlfIndex + 2;

                if (crlfIndex == 0)
                {
                    return bufPos < bufEnd;
                }

                continue;
            }

            (bufPos, bufEnd) = await CompactAndFillAsync(conn, bufPos, bufEnd, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private static async ValueTask<(int BufPos, int BufEnd)> CompactAndFillAsync(
        DirectHttp11Connection conn,
        int bufPos,
        int bufEnd,
        CancellationToken cancellationToken)
    {
        var recvBuf = conn.ExpandRecvBuffer();
        var remaining = bufEnd - bufPos;

        if (remaining > 0 && bufPos > 0)
        {
            Buffer.BlockCopy(recvBuf, bufPos, recvBuf, 0, remaining);
        }

        bufEnd = remaining;

        if (bufEnd == recvBuf.Length)
        {
            throw Execution.ThrowHelper.ChunkLineTooLong();
        }

        var n = await conn.Socket
            .ReceiveAsync(recvBuf.AsMemory(bufEnd), SocketFlags.None, cancellationToken)
            .ConfigureAwait(false);

        if (n == 0)
        {
            throw Execution.ThrowHelper.ChunkedResponseEndedPrematurely();
        }

        return (0, bufEnd + n);
    }

    private static void AppendSpanToArena(
        ReadOnlySpan<byte> source,
        IMemoryArena arena,
        ref MemorySegment[] chunks,
        ref int chunkIndex,
        ref int chunkSize,
        ref MemorySegment current,
        ref int position)
    {
        var offset = 0;

        while (offset < source.Length)
        {
            if (position == chunkSize)
            {
                AdvanceArenaChunk(
                    arena,
                    ref chunks,
                    ref chunkIndex,
                    ref chunkSize,
                    ref current,
                    ref position);
            }

            var toCopy = Math.Min(chunkSize - position, source.Length - offset);
            source.Slice(offset, toCopy).CopyTo(current.Span[position..]);
            position += toCopy;
            offset += toCopy;
        }
    }

    private static void AdvanceArenaChunk(
        IMemoryArena arena,
        ref MemorySegment[] chunks,
        ref int chunkIndex,
        ref int chunkSize,
        ref MemorySegment current,
        ref int position)
    {
        if (chunkIndex + 1 >= SourceResultDocument.DataMaxChunks)
        {
            throw Text.Json.ThrowHelper.SourceResultDocumentTooLarge();
        }

        if (chunkIndex + 1 >= chunks.Length)
        {
            arena.GrowSegmentTable(ref chunks);
        }

        chunkIndex++;
        chunkSize = SourceResultDocument.GetDataChunkSize(chunkIndex);
        current = chunks[chunkIndex] = arena.Rent(chunkSize);
        position = 0;
    }

    private static void WriteSingleOperationJson(
        DirectHttp11SendBuffer destination,
        ReadOnlySpan<byte> query,
        in JsonSegment variables,
        ErrorHandlingMode? onError)
    {
        var isEmpty = query.IsEmpty;

        if (!isEmpty)
        {
            destination.Write("""{"query":"""u8);
            WriteJsonString(destination, query);
        }

        if (onError is { } errorHandlingMode)
        {
            destination.Write(isEmpty ? """{"onError":"""u8 : ""","onError":"""u8);
            destination.Write(
                errorHandlingMode switch
                {
                    ErrorHandlingMode.Propagate => "\"PROPAGATE\""u8,
                    ErrorHandlingMode.Null => "\"NULL\""u8,
                    _ => throw Execution.ThrowHelper.ErrorHandlingModeOutOfRange(nameof(onError))
                });
            isEmpty = false;
        }

        if (!variables.IsEmpty)
        {
            destination.Write(isEmpty ? """{"variables":"""u8 : ""","variables":"""u8);
            // The final brace has to fit as well.
            destination.Reserve(variables.Length + 1);
            var values = variables.AsSequence();

            if (values.IsSingleSegment)
            {
                destination.Write(values.FirstSpan);
            }
            else
            {
                foreach (var segment in values)
                {
                    destination.Write(segment.Span);
                }
            }

            isEmpty = false;
        }

        destination.Write(isEmpty ? "{}"u8 : "}"u8);
    }

    private static void WriteJsonString(
        DirectHttp11SendBuffer destination,
        ReadOnlySpan<byte> value)
    {
        JsonWriter.ValidateValue(value);
        var encoder = JsonOptionDefaults.WriterOptions.Encoder!;

        if (encoder.FindFirstCharacterToEncodeUtf8(value) >= 0)
        {
            destination.ResetWriter().WriteStringValue(value);
            return;
        }

        // The two quotes and the comma or brace behind them have to fit as well.
        destination.Reserve(value.Length + 3);
        destination.Write("\""u8);
        destination.Write(value);
        destination.Write("\""u8);
    }

    private ResponseHeaders ParseResponseHeaders(
        DirectHttp11Connection conn,
        ReadOnlySpan<byte> headerBlock)
    {
        var firstCrLf = headerBlock.IndexOf(CrLf);

        if (firstCrLf < 12)
        {
            throw Execution.ThrowHelper.MalformedStatusLine();
        }

        var statusLine = headerBlock[..firstCrLf];

        if (!statusLine.StartsWith("HTTP/1."u8)
            || statusLine[8] != (byte)' ')
        {
            throw Execution.ThrowHelper.UnsupportedResponseVersion();
        }

        var isHttp11 = statusLine[7] == (byte)'1';

        if (!isHttp11 && statusLine[7] != (byte)'0')
        {
            throw Execution.ThrowHelper.UnsupportedResponseVersion();
        }

        // The status line has at least the twelve bytes up to the end of the status code.
        var hundreds = statusLine[9] - '0';
        var tens = statusLine[10] - '0';
        var ones = statusLine[11] - '0';

        if (hundreds is < 0 or > 9
            || tens is < 0 or > 9
            || ones is < 0 or > 9
            || (statusLine.Length > 12 && statusLine[12] != (byte)' '))
        {
            throw Execution.ThrowHelper.MalformedStatusCode();
        }

        var statusCode = (hundreds * 100) + (tens * 10) + ones;
        var keepAlive = isHttp11;
        var canReuse = true;
        var hasContentLength = false;
        long contentLength = 0;
        var isChunked = false;
        var mediaKind = MediaKind.None;
        var isUtf8 = true;
        string? charset = null;
        string? rawContentType = null;

        var remaining = headerBlock[(firstCrLf + 2)..];

        while (!remaining.IsEmpty)
        {
            var lineEnd = remaining.IndexOf(CrLf);
            ReadOnlySpan<byte> line;

            if (lineEnd < 0)
            {
                line = remaining;
                remaining = default;
            }
            else
            {
                line = remaining[..lineEnd];
                remaining = remaining[(lineEnd + 2)..];
            }

            if (line.IsEmpty)
            {
                break;
            }

            if (line[0] is (byte)' ' or (byte)'\t')
            {
                // A folded line can belong to a field that ends the use of the connection.
                canReuse = false;
                continue;
            }

            var colon = line.IndexOf((byte)':');

            if (colon <= 0)
            {
                continue;
            }

            var name = line[..colon];
            var value = line[(colon + 1)..];

            // Most values have one space in front and none behind.
            value = value.Length > 1 && value[0] == (byte)' ' && value[1] > ' ' && value[^1] > ' '
                ? value[1..]
                : TrimAsciiWhiteSpace(value);

            switch (name.Length)
            {
                case 10 when IsHeaderName(name, "Connection"u8):
                    if (ContainsIgnoreCaseAscii(value, "close"u8))
                    {
                        canReuse = false;
                    }
                    else if (!isHttp11 && ContainsIgnoreCaseAscii(value, "keep-alive"u8))
                    {
                        keepAlive = true;
                    }

                    break;

                case 10 when _useCookies
                    && !IsInterimStatusCode(statusCode)
                    && IsHeaderName(name, "Set-Cookie"u8):
                    SetCookies(value);
                    break;

                case 10 when IsHeaderName(name, "Keep-Alive"u8):
                    canReuse &= ApplyKeepAlive(conn, value);
                    break;

                case 12 when IsHeaderName(name, "Content-Type"u8):
                    ParseContentType(
                        value,
                        out mediaKind,
                        out isUtf8,
                        out charset,
                        out rawContentType);
                    break;

                case 14 when IsHeaderName(name, "Content-Length"u8):
                    if (TryParseContentLength(value, out var parsedLength))
                    {
                        hasContentLength = true;
                        contentLength = parsedLength;
                    }

                    break;

                case 17 when IsHeaderName(name, "Transfer-Encoding"u8):
                    if (ContainsIgnoreCaseAscii(value, "chunked"u8))
                    {
                        isChunked = true;
                    }

                    break;
            }
        }

        // RFC 9112 §6.3: 204 and 304 have no body. Transfer-Encoding overrides Content-Length.
        if (statusCode is 204 or 304)
        {
            isChunked = false;
            hasContentLength = true;
            contentLength = 0;
        }
        else if (isChunked)
        {
            hasContentLength = false;
            contentLength = 0;
        }

        return new ResponseHeaders(
            statusCode,
            keepAlive && canReuse,
            hasContentLength,
            contentLength,
            isChunked,
            mediaKind,
            isUtf8,
            charset,
            rawContentType);
    }

    /// <summary>
    /// Limits how long the connection can be idle to one second less than the timeout of a
    /// Keep-Alive header, but never extends an earlier limit. Returns <see langword="false"/> when
    /// the header does not allow another request.
    /// </summary>
    private static bool ApplyKeepAlive(DirectHttp11Connection conn, ReadOnlySpan<byte> value)
    {
        var canReuse = true;

        foreach (var range in value.Split((byte)','))
        {
            var parameter = value[range];
            var separator = parameter.IndexOf((byte)'=');

            if (separator < 0)
            {
                continue;
            }

            var name = TrimAsciiWhiteSpace(parameter[..separator]);
            var argument = TrimAsciiWhiteSpace(parameter[(separator + 1)..]);

            if (EqualsIgnoreCaseAscii(name, "max"u8))
            {
                canReuse &= !argument.SequenceEqual("0"u8);
            }
            else if (EqualsIgnoreCaseAscii(name, "timeout"u8)
                && int.TryParse(
                    argument,
                    NumberStyles.None,
                    CultureInfo.InvariantCulture,
                    out var seconds))
            {
                if (seconds > 1)
                {
                    conn.KeepAliveTicks = Math.Min(
                        conn.KeepAliveTicks,
                        (seconds - 1) * Stopwatch.Frequency);
                }
                else
                {
                    canReuse = false;
                }
            }
        }

        return canReuse;
    }

    private void SetCookies(ReadOnlySpan<byte> value)
    {
        try
        {
            _socketsHandler.CookieContainer.SetCookies(
                _baseAddress,
                Encoding.Latin1.GetString(value));
            Volatile.Write(ref _requiresHttpClient, true);
        }
        catch (CookieException)
        {
            // An invalid header is ignored.
        }
    }

    private static bool TryParseContentLength(ReadOnlySpan<byte> value, out long contentLength)
    {
        contentLength = 0;

        foreach (var b in value)
        {
            var digit = b - '0';

            if (digit is < 0 or > 9 || contentLength > (long.MaxValue - digit) / 10)
            {
                return false;
            }

            contentLength = (contentLength * 10) + digit;
        }

        return !value.IsEmpty;
    }

    private static void ParseContentType(
        ReadOnlySpan<byte> value,
        out MediaKind mediaKind,
        out bool isUtf8,
        out string? charset,
        out string? rawContentType)
    {
        if (value.SequenceEqual(GraphQLUtf8ContentTypeBytes))
        {
            mediaKind = MediaKind.GraphQL;
            isUtf8 = true;
            charset = null;
            rawContentType = GraphQLUtf8ContentType;
            return;
        }

        if (value.SequenceEqual(JsonUtf8ContentTypeBytes))
        {
            mediaKind = MediaKind.Json;
            isUtf8 = true;
            charset = null;
            rawContentType = JsonUtf8ContentType;
            return;
        }

        if (value.SequenceEqual(GraphQLMediaTypeBytes))
        {
            mediaKind = MediaKind.GraphQL;
            isUtf8 = true;
            charset = null;
            rawContentType = ContentType.GraphQL;
            return;
        }

        if (value.SequenceEqual(JsonMediaTypeBytes))
        {
            mediaKind = MediaKind.Json;
            isUtf8 = true;
            charset = null;
            rawContentType = ContentType.Json;
            return;
        }

        var semicolon = value.IndexOf((byte)';');
        var mediaSpan = semicolon < 0 ? value : TrimAsciiWhiteSpace(value[..semicolon]);

        if (EqualsIgnoreCaseAscii(mediaSpan, GraphQLMediaTypeBytes))
        {
            mediaKind = MediaKind.GraphQL;
        }
        else if (EqualsIgnoreCaseAscii(mediaSpan, JsonMediaTypeBytes))
        {
            mediaKind = MediaKind.Json;
        }
        else
        {
            mediaKind = MediaKind.Other;
        }

        isUtf8 = true;
        charset = null;

        if (semicolon >= 0)
        {
            var parameters = value[(semicolon + 1)..];
            var charsetIndex = IndexOfIgnoreCaseAscii(parameters, "charset="u8);

            if (charsetIndex >= 0)
            {
                var rest = parameters[(charsetIndex + 8)..];
                var nextSemi = rest.IndexOf((byte)';');
                var charsetSpan = TrimAsciiWhiteSpace(nextSemi >= 0 ? rest[..nextSemi] : rest);

                if (charsetSpan.Length > 1 && charsetSpan[0] == (byte)'"' && charsetSpan[^1] == (byte)'"')
                {
                    charsetSpan = TrimAsciiWhiteSpace(charsetSpan[1..^1]);
                }

                if (!EqualsIgnoreCaseAscii(charsetSpan, "utf-8"u8))
                {
                    isUtf8 = false;
                    charset = Encoding.ASCII.GetString(charsetSpan);
                }
            }
        }

        if (isUtf8 && semicolon >= 0 && mediaKind == MediaKind.GraphQL
            && EqualsIgnoreCaseAscii(value, GraphQLUtf8ContentTypeBytes))
        {
            rawContentType = GraphQLUtf8ContentType;
        }
        else if (isUtf8 && semicolon >= 0 && mediaKind == MediaKind.Json
            && EqualsIgnoreCaseAscii(value, JsonUtf8ContentTypeBytes))
        {
            rawContentType = JsonUtf8ContentType;
        }
        else
        {
            rawContentType = Encoding.Latin1.GetString(value);
        }
    }

    private static bool IsSupportedSocketsHandler(SocketsHttpHandler handler, Uri baseAddress)
    {
        if (handler.ConnectCallback is not null
            || handler.PlaintextStreamFilter is not null
            || handler.AutomaticDecompression != DecompressionMethods.None
            || handler.Credentials is not null
            || handler.PreAuthenticate
            || handler.RequestHeaderEncodingSelector is not null
            || handler.ResponseHeaderEncodingSelector is not null
            || handler.PooledConnectionLifetime == TimeSpan.Zero
            || handler.PooledConnectionIdleTimeout == TimeSpan.Zero
            || handler.MaxResponseHeadersLength != DefaultMaxResponseHeadersLength)
        {
            return false;
        }

#if NET11_0_OR_GREATER
#pragma warning disable SYSLIB5008 // The callback is experimental.
        if (handler.ShouldEvictConnection is not null)
#pragma warning restore SYSLIB5008
        {
            return false;
        }
#endif

        if (handler.UseCookies && handler.CookieContainer.Count > 0)
        {
            return false;
        }

        return !handler.UseProxy
            || IsBypassed(handler.Proxy ?? HttpClient.DefaultProxy, baseAddress);
    }

    /// <summary>
    /// Returns whether requests to <paramref name="baseAddress"/> do not use the proxy. A proxy
    /// that is not part of .NET's HTTP client is not asked and returns <see langword="false"/>.
    /// </summary>
    private static bool IsBypassed(IWebProxy proxy, Uri baseAddress)
    {
        if (proxy.GetType().Assembly != typeof(HttpClient).Assembly)
        {
            return false;
        }

        try
        {
            return proxy.IsBypassed(baseAddress)
                || proxy.GetProxy(baseAddress) is not { } proxyUri
                || proxyUri == baseAddress;
        }
        catch
        {
            return false;
        }
    }

    private static byte[] BuildRequestHeaderPrefix(
        string pathAndQuery,
        string authority,
        string acceptHeader)
    {
        var prefix =
            $"POST {pathAndQuery} HTTP/1.1\r\n"
            + $"Host: {authority}\r\n"
            + $"Content-Type: {JsonUtf8ContentType}\r\n"
            + $"Accept: {acceptHeader}\r\n";

        return Encoding.ASCII.GetBytes(prefix);
    }

    private static bool IsAsciiHeaderValue(string value)
    {
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];

            if ((c < 0x20 && c != '\t') || c >= 0x7F)
            {
                return false;
            }
        }

        return true;
    }

    private static void EnsureSuccessStatusCode(int statusCode)
    {
        if (statusCode is < 200 or >= 300)
        {
            throw Execution.ThrowHelper.ResponseStatusCodeNotSuccessful(statusCode);
        }
    }

    private static bool IsInterimStatusCode(int statusCode)
        => statusCode is >= 100 and < 200 and not 101;

    private static int FindHeaderTerminator(ReadOnlySpan<byte> span)
        => span.IndexOf(HeaderTerminator);

    private static ReadOnlySpan<byte> TrimAsciiWhiteSpace(ReadOnlySpan<byte> span)
    {
        var start = 0;
        var end = span.Length - 1;

        while (start <= end && (span[start] == (byte)' ' || span[start] == (byte)'\t'))
        {
            start++;
        }

        while (end >= start && (span[end] == (byte)' ' || span[end] == (byte)'\t'))
        {
            end--;
        }

        return span[start..(end + 1)];
    }

    private static bool IsHeaderName(ReadOnlySpan<byte> name, ReadOnlySpan<byte> expected)
        => name.SequenceEqual(expected) || EqualsIgnoreCaseAscii(name, expected);

    private static bool EqualsIgnoreCaseAscii(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right)
    {
        if (left.Length != right.Length)
        {
            return false;
        }

        for (var i = 0; i < left.Length; i++)
        {
            if ((left[i] | 0x20) != (right[i] | 0x20))
            {
                return false;
            }

            if (left[i] != right[i] && !IsAsciiLetter(left[i]))
            {
                return false;
            }
        }

        return true;
    }

    private static bool ContainsIgnoreCaseAscii(ReadOnlySpan<byte> haystack, ReadOnlySpan<byte> needle)
        => IndexOfIgnoreCaseAscii(haystack, needle) >= 0;

    private static int IndexOfIgnoreCaseAscii(ReadOnlySpan<byte> haystack, ReadOnlySpan<byte> needle)
    {
        if (needle.Length == 0)
        {
            return 0;
        }

        var limit = haystack.Length - needle.Length;

        for (var i = 0; i <= limit; i++)
        {
            if (EqualsIgnoreCaseAscii(haystack.Slice(i, needle.Length), needle))
            {
                return i;
            }
        }

        return -1;
    }

    private static bool IsAsciiLetter(byte b)
        => (uint)((b | 0x20) - 'a') <= ('z' - 'a');

    private enum MediaKind
    {
        None,
        GraphQL,
        Json,
        Other
    }

    private readonly struct ResponseHeaders(
        int statusCode,
        bool keepAlive,
        bool hasContentLength,
        long contentLength,
        bool isChunked,
        MediaKind mediaKind,
        bool isUtf8,
        string? charset,
        string? rawContentType)
    {
        public int StatusCode { get; } = statusCode;

        public bool KeepAlive { get; } = keepAlive;

        public bool HasContentLength { get; } = hasContentLength;

        public long ContentLength { get; } = contentLength;

        public bool IsChunked { get; } = isChunked;

        public MediaKind MediaKind { get; } = mediaKind;

        public bool IsUtf8 { get; } = isUtf8;

        public string? Charset { get; } = charset;

        public string? RawContentType { get; } = rawContentType;
    }
}
