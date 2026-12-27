using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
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
/// Sends GraphQL queries over HTTP/1.1 POST requests directly over pooled keep-alive sockets and
/// streams plain answers directly into an <see cref="IMemoryArena"/>. A plain answer is one that
/// every version of <see cref="HttpClient"/> reads in the same way. For any other answer the caller
/// gets <see cref="DirectHttp11Outcome.Fallback"/> and sends the query again.
/// </summary>
internal sealed class DirectHttp11Client
{
    private const string LifetimeTrackingHandlerTypeName =
        "Microsoft.Extensions.Http.LifetimeTrackingHttpMessageHandler";
    private const int DirectArenaReadThreshold = 4096;
    private const int DefaultMaxResponseHeadersLength = 64;
    private const int StatusCodeEnd = 12;
    private const int MaxChunkSizeDigits = 16;
    private const int MaxContentLengthDigits = 18;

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
    private static ReadOnlySpan<byte> Utf8ParameterBytes =>
        "charset=utf-8"u8;
    private static ReadOnlySpan<byte> QuotedUtf8ParameterBytes =>
        "charset=\"utf-8\""u8;

    private static readonly SearchValues<byte> s_tokenBytes = SearchValues.Create(
        "!#$%&'*+-.0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ^_`abcdefghijklmnopqrstuvwxyz|~"u8);

    private readonly DirectHttp11Pool _pool;
    private readonly DirectHttp11HeaderPropagator? _headerPropagator;
    private readonly SocketsHttpHandler _socketsHandler;
    private readonly byte[] _defaultHeaderPrefix;
    private readonly byte[] _batchingHeaderPrefix;
    private readonly bool _useCookies;
    private readonly Func<bool> _requiresHttpClient;
    private volatile bool _hasReceivedNonPlainAnswer;

    private DirectHttp11Client(
        DirectHttp11Pool pool,
        DirectHttp11HeaderPropagator? headerPropagator,
        SocketsHttpHandler socketsHandler,
        byte[] defaultHeaderPrefix,
        byte[] batchingHeaderPrefix)
    {
        _pool = pool;
        _headerPropagator = headerPropagator;
        _socketsHandler = socketsHandler;
        _defaultHeaderPrefix = defaultHeaderPrefix;
        _batchingHeaderPrefix = batchingHeaderPrefix;
        _useCookies = socketsHandler.UseCookies;
        _requiresHttpClient = RequiresHttpClient;
    }

    /// <summary>
    /// Gets whether an answer was not plain. All further calls are then left to
    /// <see cref="HttpClient"/>.
    /// </summary>
    public bool HasReceivedNonPlainAnswer => _hasReceivedNonPlainAnswer;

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

        ValueTask<DirectHttp11Connection?> acquire;

        try
        {
            acquire = _pool.AcquireAsync(_requiresHttpClient, cancellationToken);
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
    /// Returns whether the next call is left to <see cref="HttpClient"/>, because an answer was not
    /// plain or the handler has cookies.
    /// </summary>
    private bool RequiresHttpClient()
        => _hasReceivedNonPlainAnswer
            || (_useCookies && _socketsHandler.CookieContainer.Count > 0);

    /// <summary>
    /// Waits for the connection and writes the request once it has it.
    /// </summary>
    private async ValueTask<DirectHttp11Outcome> WaitAndExecuteSingleAsync(
        ValueTask<DirectHttp11Connection?> acquire,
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
        ValueTask<DirectHttp11Connection?> acquire,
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
    /// The connection is returned or discarded once, also when this fails. Without one the call is
    /// left to <see cref="HttpClient"/>.
    /// </summary>
    private ValueTask<DirectHttp11Outcome> WriteAndSendAsync(
        DirectHttp11Connection? conn,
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
        if (conn is null || RequiresHttpClient())
        {
            if (sendBuffer is not null)
            {
                DirectHttp11SendBuffer.Return(sendBuffer);
            }

            if (conn is not null)
            {
                _pool.Discard(conn);
            }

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
        ResponseHead head;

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

                buffered += received;
                var recvBuf = conn.RecvBuffer;
                head = ReadHead(conn, recvBuf.AsSpan(0, buffered));

                if (head.State is not ReadState.Incomplete
                    || buffered == DirectHttp11Connection.MaxRetainedRecvBufferSize)
                {
                    break;
                }

                if (buffered == recvBuf.Length)
                {
                    recvBuf = conn.ExpandRecvBuffer();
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

        if (head.State is not ReadState.Complete)
        {
            _hasReceivedNonPlainAnswer = true;
            _pool.Discard(conn);
            return DirectHttp11Outcome.Fallback;
        }

        // The connection belongs to ReadResponseAsync from here on.
        return await ReadResponseAsync(
            conn,
            head,
            buffered,
            arena,
            shape,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads the answer whose head is at the start of the receive buffer.
    /// The connection is returned or discarded once, also when this fails.
    /// </summary>
    private async ValueTask<DirectHttp11Outcome> ReadResponseAsync(
        DirectHttp11Connection? conn,
        ResponseHead head,
        int bufferedEnd,
        IMemoryArena arena,
        SourceResultShape? shape,
        CancellationToken cancellationToken)
    {
        var bodyStart = head.Length;
        var keepAlive = false;

        try
        {
            SourceResultDocument document;

            if (head.IsRejected)
            {
                cancellationToken.ThrowIfCancellationRequested();
                keepAlive = head.KeepAlive
                    && IsCompleteBody(
                        head,
                        conn!.RecvBuffer.AsSpan(bodyStart, bufferedEnd - bodyStart));
                EnsureSuccessStatusCode(
                    head.StatusCode,
                    conn!.RecvBuffer.AsSpan(0, bodyStart));
            }

            if (head.Framing is BodyFraming.Chunked)
            {
                var (chunks, usedChunks, lastLength, canReuse, dataEnd, unreadBytes) =
                    await ReadChunkedIntoArenaAsync(
                        conn!,
                        bodyStart,
                        bufferedEnd,
                        arena,
                        cancellationToken).ConfigureAwait(false);

                if (chunks is null)
                {
                    return DirectHttp11Outcome.Fallback;
                }

                if (!head.KeepAlive)
                {
                    canReuse = false;
                }

                if (canReuse is true)
                {
                    _pool.Return(conn!);
                    conn = null;
                }

                // Parse while any trailing 0\r\n\r\n packet is still in flight from the server.
                document = SourceResultDocument.ParseFilled(
                    arena,
                    chunks,
                    usedChunks,
                    lastLength,
                    shape);

                if (canReuse is null)
                {
                    // The drain now owns the connection and does not delay the caller.
                    _ = DrainChunkedEndAsync(conn!, dataEnd, unreadBytes);
                    conn = null;
                }
            }
            else
            {
                document = await ReadFixedLengthIntoArenaAsync(
                    conn!,
                    bodyStart,
                    bufferedEnd,
                    head.ContentLength,
                    arena,
                    shape,
                    cancellationToken).ConfigureAwait(false);
                keepAlive = head.KeepAlive && bufferedEnd - bodyStart <= head.ContentLength;
            }

            return new DirectHttp11Outcome(
                handled: true,
                document,
                head.RawContentType);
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
    /// Checks the bytes behind the data of a chunk. Returns <see langword="true"/> when they are
    /// exactly the end of the answer, <see langword="null"/> when they are only the start of it,
    /// and <see langword="false"/> when the connection cannot be used again.
    /// </summary>
    private bool? IsChunkedEnd(ReadOnlySpan<byte> buffered)
    {
        var state = ReadChunkSize(buffered, isFirst: false, out var size, out var length);

        if (state is ReadState.NotPlain)
        {
            _hasReceivedNonPlainAnswer = true;
            return false;
        }

        return state is ReadState.Incomplete ? null : size == 0 && length == buffered.Length;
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
    /// Reads a chunked body until its root JSON value has ended. <c>Chunks</c> is
    /// <see langword="null"/> when the answer was not plain before that. <c>CanReuse</c> has the
    /// meaning of <see cref="IsChunkedEnd"/>, and when it is <see langword="null"/>, the first
    /// <c>UnreadBytes</c> bytes of the receive buffer were received behind the data, which ended at
    /// <c>DataEnd</c>.
    /// </summary>
    private async ValueTask<(
        MemorySegment[]? Chunks,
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

        for (var isFirst = true; ; isFirst = false)
        {
            (var state, var remainingInChunk, bufPos, bufEnd) = await ReadChunkSizeAsync(
                conn,
                bufPos,
                bufEnd,
                isFirst,
                cancellationToken).ConfigureAwait(false);

            if (state is ReadState.NotPlain)
            {
                _hasReceivedNonPlainAnswer = true;
                return default;
            }

            if (remainingInChunk == 0)
            {
                canReuse = bufPos == bufEnd;
                break;
            }

            var recvBuf = conn.RecvBuffer;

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
    /// Receives until the size of the next chunk is complete or not plain. <c>BufPos</c> is then
    /// the start of the data of that chunk.
    /// </summary>
    private static async ValueTask<(ReadState State, long Size, int BufPos, int BufEnd)>
        ReadChunkSizeAsync(
            DirectHttp11Connection conn,
            int bufPos,
            int bufEnd,
            bool isFirst,
            CancellationToken cancellationToken)
    {
        while (true)
        {
            var state = ReadChunkSize(
                conn.RecvBuffer.AsSpan(bufPos, bufEnd - bufPos),
                isFirst,
                out var size,
                out var length);

            if (state is not ReadState.Incomplete)
            {
                return (state, size, bufPos + length, bufEnd);
            }

            var recvBuf = conn.ExpandRecvBuffer();
            var remaining = bufEnd - bufPos;
            recvBuf.AsSpan(bufPos, remaining).CopyTo(recvBuf);

            var received = await conn.Socket
                .ReceiveAsync(recvBuf.AsMemory(remaining), SocketFlags.None, cancellationToken)
                .ConfigureAwait(false);

            if (received == 0)
            {
                throw Execution.ThrowHelper.ChunkedResponseEndedPrematurely();
            }

            bufPos = 0;
            bufEnd = remaining + received;
        }
    }

    /// <summary>
    /// Reads the size of a chunk. The line break behind the data of the previous chunk belongs to
    /// it unless it is the first one, and the end of the answer belongs to a size of zero.
    /// <paramref name="length"/> is the number of bytes that were read.
    /// </summary>
    private static ReadState ReadChunkSize(
        ReadOnlySpan<byte> received,
        bool isFirst,
        out long size,
        out int length)
    {
        size = 0;
        length = 0;
        ReadState state;

        if (!isFirst)
        {
            state = ReadLineBreak(received);

            if (state is not ReadState.Complete)
            {
                return state;
            }

            length = 2;
        }

        var digitCount = 0;

        while (length < received.Length && char.IsAsciiHexDigit((char)received[length]))
        {
            if (++digitCount > MaxChunkSizeDigits)
            {
                return ReadState.NotPlain;
            }

            // The low bits of a letter are its value less nine.
            var digit = received[length++];
            size = (size << 4) | (uint)((digit & 0xF) + ((digit >> 6) * 9));
        }

        if (size < 0 || (digitCount == 0 && length < received.Length))
        {
            return ReadState.NotPlain;
        }

        state = ReadLineBreak(received[length..]);

        if (state is not ReadState.Complete)
        {
            return state;
        }

        length += 2;

        if (size > 0)
        {
            return ReadState.Complete;
        }

        state = ReadLineBreak(received[length..]);
        length += 2;
        return state;
    }

    /// <summary>
    /// Returns whether the received bytes are exactly the body of the answer.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool IsCompleteBody(ResponseHead head, ReadOnlySpan<byte> received)
    {
        if (head.Framing is not BodyFraming.Chunked)
        {
            return head.Framing is BodyFraming.Length && received.Length == head.ContentLength;
        }

        for (var isFirst = true; ; isFirst = false)
        {
            var state = ReadChunkSize(received, isFirst, out var size, out var length);

            if (state is not ReadState.Complete)
            {
                return false;
            }

            received = received[length..];

            if (size == 0)
            {
                return received.IsEmpty;
            }

            if (size > received.Length)
            {
                return false;
            }

            received = received[(int)size..];
        }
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

    /// <summary>
    /// Reads the head of an answer, which starts with the first received byte.
    /// </summary>
    private ResponseHead ReadHead(DirectHttp11Connection conn, ReadOnlySpan<byte> received)
    {
        var state = ReadLine(received, out var length);

        if (state is not ReadState.Complete)
        {
            return new ResponseHead { State = state };
        }

        if (!TryReadStatusCode(received[..length], out var statusCode))
        {
            return new ResponseHead { State = ReadState.NotPlain };
        }

        var position = length + 2;
        var isPlain = true;
        var keepAlive = true;
        var framing = BodyFraming.None;
        long contentLength = 0;
        var hasContentType = false;
        ReadOnlySpan<byte> contentType = default;

        while (true)
        {
            var line = received[position..];
            var nameLength = line.IndexOfAnyExcept(s_tokenBytes);

            if (nameLength <= 0)
            {
                // Only the empty line that ends the head has no name.
                state = nameLength < 0 ? ReadState.Incomplete : ReadLineBreak(line);

                if (state is not ReadState.Complete)
                {
                    return new ResponseHead { State = state };
                }

                position += 2;
                break;
            }

            if (line[nameLength] != (byte)':')
            {
                return new ResponseHead { State = ReadState.NotPlain };
            }

            var name = line[..nameLength];
            var value = line[(nameLength + 1)..];
            state = ReadLine(value, out length);

            if (state is not ReadState.Complete)
            {
                return new ResponseHead { State = state };
            }

            position += nameLength + length + 3;
            value = value[..length];

            // Most values have one space in front and none behind.
            value = value.Length > 1 && value[0] == (byte)' ' && value[1] > ' ' && value[^1] > ' '
                ? value[1..]
                : TrimAsciiWhiteSpace(value);

            switch (name.Length)
            {
                case 10 when IsHeaderName(name, "Connection"u8):
                    keepAlive &= !ContainsIgnoreCaseAscii(value, "close"u8);
                    break;

                case 10 when _useCookies && IsHeaderName(name, "Set-Cookie"u8):
                    isPlain = false;
                    break;

                case 10 when IsHeaderName(name, "Keep-Alive"u8):
                    keepAlive &= ApplyKeepAlive(conn, value);
                    break;

                case 12 when IsHeaderName(name, "Content-Type"u8):
                    isPlain &= !hasContentType;
                    hasContentType = true;
                    contentType = value;
                    break;

                case 14 when IsHeaderName(name, "Content-Length"u8):
                    framing = framing is BodyFraming.None
                        && TryParseContentLength(value, out contentLength)
                            ? BodyFraming.Length
                            : BodyFraming.NotPlain;
                    break;

                case 17 when IsHeaderName(name, "Transfer-Encoding"u8):
                    framing = framing is BodyFraming.None
                        && Ascii.EqualsIgnoreCase(value, "chunked"u8)
                            ? BodyFraming.Chunked
                            : BodyFraming.NotPlain;
                    break;
            }
        }

        var isRejected = statusCode >= 300
            && !ContainsIgnoreCaseAscii(contentType, GraphQLMediaTypeBytes);
        string? rawContentType = null;

        if (!isRejected)
        {
            rawContentType = ReadContentType(contentType);
            isPlain &= rawContentType is not null
                && framing is BodyFraming.Length or BodyFraming.Chunked;
        }

        return new ResponseHead
        {
            State = isPlain ? ReadState.Complete : ReadState.NotPlain,
            Length = position,
            StatusCode = statusCode,
            IsRejected = isRejected,
            KeepAlive = keepAlive,
            Framing = framing,
            ContentLength = contentLength,
            RawContentType = rawContentType
        };
    }

    /// <summary>
    /// Reads the status code of a status line. Returns <see langword="false"/> when the line is not
    /// plain, which includes interim answers, redirects and answers without a body.
    /// </summary>
    private static bool TryReadStatusCode(ReadOnlySpan<byte> line, out int statusCode)
    {
        var start = "HTTP/1.1 "u8;
        statusCode = 0;

        if (!line.StartsWith(start)
            || line.Length < StatusCodeEnd
            || (line.Length > StatusCodeEnd && line[StatusCodeEnd] != (byte)' '))
        {
            return false;
        }

        foreach (var b in line[start.Length..StatusCodeEnd])
        {
            var digit = b - '0';

            if (digit is < 0 or > 9)
            {
                return false;
            }

            statusCode = (statusCode * 10) + digit;
        }

        return statusCode is >= 200 and not 204 and (< 300 or >= 400);
    }

    /// <summary>
    /// Finds the end of a line. <paramref name="length"/> is the length without the line break.
    /// </summary>
    private static ReadState ReadLine(ReadOnlySpan<byte> received, out int length)
    {
        length = received.IndexOfAny((byte)'\r', (byte)'\n', (byte)'\0');
        return length < 0 ? ReadState.Incomplete : ReadLineBreak(received[length..]);
    }

    private static ReadState ReadLineBreak(ReadOnlySpan<byte> received)
    {
        if (received.Length > 1)
        {
            return received[0] == (byte)'\r' && received[1] == (byte)'\n'
                ? ReadState.Complete
                : ReadState.NotPlain;
        }

        return received.IsEmpty || received[0] == (byte)'\r'
            ? ReadState.Incomplete
            : ReadState.NotPlain;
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

            if (Ascii.EqualsIgnoreCase(name, "max"u8))
            {
                canReuse &= !argument.SequenceEqual("0"u8);
            }
            else if (Ascii.EqualsIgnoreCase(name, "timeout"u8)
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

    private static bool TryParseContentLength(ReadOnlySpan<byte> value, out long contentLength)
    {
        contentLength = 0;

        if (value.Length is 0 or > MaxContentLengthDigits)
        {
            return false;
        }

        foreach (var b in value)
        {
            var digit = b - '0';

            if (digit is < 0 or > 9)
            {
                return false;
            }

            contentLength = (contentLength * 10) + digit;
        }

        return true;
    }

    /// <summary>
    /// Gets the content type as it was received, or <see langword="null"/> when it is not plain.
    /// </summary>
    private static string? ReadContentType(ReadOnlySpan<byte> value)
    {
        if (value.SequenceEqual(GraphQLUtf8ContentTypeBytes))
        {
            return GraphQLUtf8ContentType;
        }

        if (value.SequenceEqual(JsonUtf8ContentTypeBytes))
        {
            return JsonUtf8ContentType;
        }

        if (value.SequenceEqual(GraphQLMediaTypeBytes))
        {
            return ContentType.GraphQL;
        }

        return value.SequenceEqual(JsonMediaTypeBytes)
            ? ContentType.Json
            : ReadUncommonContentType(value);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static string? ReadUncommonContentType(ReadOnlySpan<byte> value)
    {
        var mediaType = value;
        var semicolon = value.IndexOf((byte)';');

        if (semicolon >= 0)
        {
            var parameter = value[(semicolon + 1)..].TrimStart((byte)' ');
            mediaType = value[..semicolon];

            if (!Ascii.EqualsIgnoreCase(parameter, Utf8ParameterBytes)
                && !Ascii.EqualsIgnoreCase(parameter, QuotedUtf8ParameterBytes))
            {
                return null;
            }
        }

        return Ascii.EqualsIgnoreCase(mediaType, GraphQLMediaTypeBytes)
            || Ascii.EqualsIgnoreCase(mediaType, JsonMediaTypeBytes)
                ? Encoding.ASCII.GetString(value)
                : null;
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

    /// <summary>
    /// Throws the exception of <see cref="HttpResponseMessage.EnsureSuccessStatusCode"/> for the
    /// status code and the reason phrase of <paramref name="head"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void EnsureSuccessStatusCode(int statusCode, ReadOnlySpan<byte> head)
    {
        var reason = head[StatusCodeEnd..head.IndexOf((byte)'\r')];
        using var response = new HttpResponseMessage((HttpStatusCode)statusCode)
        {
            ReasonPhrase = reason.IsEmpty ? "" : Encoding.Latin1.GetString(reason[1..])
        };
        response.EnsureSuccessStatusCode();
    }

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
        => name.SequenceEqual(expected) || Ascii.EqualsIgnoreCase(name, expected);

    private static bool ContainsIgnoreCaseAscii(
        ReadOnlySpan<byte> haystack,
        ReadOnlySpan<byte> needle)
    {
        var limit = haystack.Length - needle.Length;

        for (var i = 0; i <= limit; i++)
        {
            if (Ascii.EqualsIgnoreCase(haystack.Slice(i, needle.Length), needle))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// The result of reading a part of an answer from the bytes that were received so far.
    /// </summary>
    private enum ReadState : byte
    {
        Incomplete,
        Complete,
        NotPlain
    }

    private enum BodyFraming : byte
    {
        None,
        Length,
        Chunked,
        NotPlain
    }

    /// <summary>
    /// The head of an answer. The other values are only valid when <see cref="State"/> is
    /// <see cref="ReadState.Complete"/>.
    /// </summary>
    private readonly struct ResponseHead
    {
        public ReadState State { get; init; }

        public int Length { get; init; }

        public int StatusCode { get; init; }

        /// <summary>
        /// Gets whether the call fails with the status code, whatever the body is.
        /// </summary>
        public bool IsRejected { get; init; }

        public bool KeepAlive { get; init; }

        public BodyFraming Framing { get; init; }

        public long ContentLength { get; init; }

        /// <summary>
        /// Gets the content type as it was received, or <see langword="null"/> when the answer is
        /// rejected.
        /// </summary>
        public string? RawContentType { get; init; }
    }
}
