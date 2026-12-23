using System.Buffers.Text;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using HotChocolate.Buffers;
using HotChocolate.Fusion.Execution;
using HotChocolate.Fusion.Text.Json;
using HotChocolate.Fusion.Transport.Serialization;
using HotChocolate.Language;
using HotChocolate.Text.Json;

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
    private const int MaxSingleSpanResponseLength = 16 * 1024;
    private const int DirectArenaReadThreshold = 4096;
    private const int MaxHeaderBytes = 64 * 1024;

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
    private readonly bool _allowAutoRedirect;
    private bool _cookiesDirty;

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
        _allowAutoRedirect = socketsHandler.AllowAutoRedirect;
    }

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

        DirectHttp11HeaderPropagator? headerPropagator = null;
        var current = handler;

        while (current is DelegatingHandler delegating)
        {
            var typeName = delegating.GetType().FullName;

            if (typeName == LifetimeTrackingHandlerTypeName)
            {
                current = delegating.InnerHandler;
                continue;
            }

            if (typeName == DirectHttp11HeaderPropagator.HandlerTypeName
                && headerPropagator is null
                && DirectHttp11HeaderPropagator.TryCreate(delegating, out headerPropagator))
            {
                current = delegating.InnerHandler;
                continue;
            }

            return null;
        }

        if (current is not SocketsHttpHandler socketsHandler)
        {
            return null;
        }

        if (!IsSupportedSocketsHandler(socketsHandler, baseAddress))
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
    {
        if (!TryPrepareDirectCall(out var propagatedHeaders))
        {
            return new ValueTask<DirectHttp11Outcome>(DirectHttp11Outcome.Fallback);
        }

        return ExecuteSingleCoreAsync(
            query,
            variables,
            onError,
            propagatedHeaders,
            arena,
            shape,
            cancellationToken);
    }

    public ValueTask<DirectHttp11Outcome> TryExecuteBatchBodyAsync(
        IRequestBody body,
        IMemoryArena arena,
        SourceResultShape? shape,
        CancellationToken cancellationToken)
    {
        if (!TryPrepareDirectCall(out var propagatedHeaders))
        {
            return new ValueTask<DirectHttp11Outcome>(DirectHttp11Outcome.Fallback);
        }

        return ExecuteBodyCoreAsync(
            body,
            _batchingHeaderPrefix,
            propagatedHeaders,
            arena,
            shape,
            cancellationToken);
    }

    private bool TryPrepareDirectCall(out DirectHttp11HeaderPropagator.PreparedHeaders propagatedHeaders)
    {
        propagatedHeaders = default;

        if (Volatile.Read(ref _cookiesDirty) || Activity.Current is not null)
        {
            return false;
        }

        if (_useCookies && _socketsHandler.CookieContainer.Count > 0)
        {
            Volatile.Write(ref _cookiesDirty, true);
            return false;
        }

        if (_headerPropagator is not null && !_headerPropagator.TryPrepare(out propagatedHeaders))
        {
            return false;
        }

        return true;
    }

    private async ValueTask<DirectHttp11Outcome> ExecuteSingleCoreAsync(
        ReadOnlyMemory<byte> query,
        VariableValues variables,
        ErrorHandlingMode? onError,
        DirectHttp11HeaderPropagator.PreparedHeaders propagatedHeaders,
        IMemoryArena arena,
        SourceResultShape? shape,
        CancellationToken cancellationToken)
    {
        var conn = await _pool.AcquireAsync(cancellationToken).ConfigureAwait(false);
        ReadOnlyMemory<byte> payload;

        try
        {
            var sendBuffer = conn.SendBuffer;
            var bodyStart = sendBuffer.BeginBody(_defaultHeaderPrefix.Length, propagatedHeaders.ByteCount);
            WriteSingleOperationJson(sendBuffer, query.Span, in variables, onError);
            payload = sendBuffer.FinalizeRequest(_defaultHeaderPrefix, in propagatedHeaders, bodyStart);
        }
        catch
        {
            _pool.Discard(conn);
            throw;
        }

        return await SendAndReadAsync(conn, payload, arena, shape, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<DirectHttp11Outcome> ExecuteBodyCoreAsync(
        IRequestBody body,
        byte[] headerPrefix,
        DirectHttp11HeaderPropagator.PreparedHeaders propagatedHeaders,
        IMemoryArena arena,
        SourceResultShape? shape,
        CancellationToken cancellationToken)
    {
        var conn = await _pool.AcquireAsync(cancellationToken).ConfigureAwait(false);
        ReadOnlyMemory<byte> payload;

        try
        {
            var sendBuffer = conn.SendBuffer;
            var bodyStart = sendBuffer.BeginBody(headerPrefix.Length, propagatedHeaders.ByteCount);
            var jsonWriter = new JsonWriter(sendBuffer, JsonOptionDefaults.WriterOptions);
            body.WriteTo(jsonWriter);
            payload = sendBuffer.FinalizeRequest(headerPrefix, in propagatedHeaders, bodyStart);
        }
        catch
        {
            _pool.Discard(conn);
            throw;
        }

        return await SendAndReadAsync(conn, payload, arena, shape, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<DirectHttp11Outcome> SendAndReadAsync(
        DirectHttp11Connection? conn,
        ReadOnlyMemory<byte> payload,
        IMemoryArena arena,
        SourceResultShape? shape,
        CancellationToken cancellationToken)
    {
        var keepAlive = false;

        try
        {
            var (recvBuf, headerBlockEnd, bufferedEnd) = await SendAndReceiveHeadersAsync(
                conn!,
                payload,
                cancellationToken).ConfigureAwait(false);

            // Skip any 1xx interim responses (such as 100 Continue).
            ResponseHeaders parsedHeaders;
            var headerStart = 0;

            while (true)
            {
                parsedHeaders = ParseResponseHeaders(
                    recvBuf.AsSpan(headerStart, headerBlockEnd - headerStart),
                    _useCookies ? _socketsHandler.CookieContainer : null,
                    _baseAddress,
                    ref _cookiesDirty);

                if (parsedHeaders.StatusCode is >= 100 and < 200 and not 101)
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

            // Redirect responses have not executed at the target GraphQL endpoint yet, so fall back
            // to HttpClient to follow redirects when AutoRedirect is enabled.
            if (_allowAutoRedirect && IsRedirectStatusCode(parsedHeaders.StatusCode))
            {
                return DirectHttp11Outcome.Fallback;
            }

            if (parsedHeaders.MediaKind == MediaKind.None)
            {
                cancellationToken.ThrowIfCancellationRequested();
                EnsureSuccessStatusCode(parsedHeaders.StatusCode);
                throw new InvalidOperationException(
                    "Received a successful response with an unexpected content type.");
            }

            if (parsedHeaders.MediaKind == MediaKind.Json)
            {
                EnsureSuccessStatusCode(parsedHeaders.StatusCode);
            }
            else if (parsedHeaders.MediaKind != MediaKind.GraphQL)
            {
                cancellationToken.ThrowIfCancellationRequested();
                EnsureSuccessStatusCode(parsedHeaders.StatusCode);
                throw new InvalidOperationException(
                    "Received a successful response with an unexpected content type.");
            }

            var bodyStart = headerBlockEnd;
            SourceResultDocument document;

            if (!parsedHeaders.IsUtf8)
            {
                (document, var hasExtraBytes) = await ReadTranscodedBodyAsync(
                    conn!.Socket,
                    recvBuf,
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
                var (chunks, usedChunks, lastLength, canReuse, unreadBytes) =
                    await ReadChunkedIntoArenaAsync(
                        conn!.Socket,
                        recvBuf,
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
                    _pool.Return(conn);
                    conn = null;
                }

                // Parse while any trailing 0\r\n\r\n packet is still in flight from the server.
                document = SourceResultDocument.ParseFilled(arena, chunks, usedChunks, lastLength, shape);

                if (canReuse is null)
                {
                    // The drain now owns the connection and does not delay the caller.
                    _ = DrainChunkedEndAsync(conn!, unreadBytes);
                    conn = null;
                }
            }
            else if (parsedHeaders.HasContentLength)
            {
                document = await ReadFixedLengthIntoArenaAsync(
                    conn!.Socket,
                    recvBuf,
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
                    conn!.Socket,
                    recvBuf,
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
            throw new HttpRequestException(ex.Message, ex);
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
    /// <paramref name="buffered"/> bytes of that end are at the start of the receive buffer.
    /// </summary>
    private async Task DrainChunkedEndAsync(DirectHttp11Connection conn, int buffered)
    {
        var timeout = _socketsHandler.ResponseDrainTimeout;

        if (timeout == TimeSpan.Zero)
        {
            _pool.Discard(conn);
            return;
        }

        var recvBuf = conn.RecvBuffer;
        bool? canReuse = null;
        var isLimited = false;

        try
        {
            while (canReuse is null && buffered < recvBuf.Length)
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

    private static async ValueTask<(byte[] RecvBuf, int HeaderEnd, int BufferedEnd)>
        SendAndReceiveHeadersAsync(
            DirectHttp11Connection conn,
            ReadOnlyMemory<byte> payload,
            CancellationToken cancellationToken)
    {
        var socket = conn.Socket;
        var sent = 0;

        while (sent < payload.Length)
        {
            sent += await socket
                .SendAsync(payload[sent..], SocketFlags.None, cancellationToken)
                .ConfigureAwait(false);
        }

        var recvBuf = conn.RecvBuffer;
        var buffered = 0;
        var receive = conn.TakeReceive();

        while (true)
        {
            var received = await receive.ConfigureAwait(false);

            if (received == 0)
            {
                throw Execution.ThrowHelper.ResponseHeadersEndedPrematurely();
            }

            var searchStart = Math.Max(0, buffered - 3);
            buffered += received;

            var idx = FindHeaderTerminator(recvBuf.AsSpan(searchStart, buffered - searchStart));

            if (idx >= 0)
            {
                return (recvBuf, searchStart + idx + HeaderTerminator.Length, buffered);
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

            receive = socket.ReceiveAsync(
                recvBuf.AsMemory(buffered),
                SocketFlags.None,
                cancellationToken);
        }
    }

    private static async ValueTask<(int HeaderStart, int BufferedEnd, int Received)> FillHeaderBufferAsync(
        DirectHttp11Connection conn,
        int headerStart,
        int bufferedEnd,
        CancellationToken cancellationToken)
    {
        var recvBuf = conn.RecvBuffer;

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
        Socket socket,
        byte[] recvBuf,
        int bodyStart,
        int bufferedEnd,
        long contentLength,
        IMemoryArena arena,
        SourceResultShape? shape,
        CancellationToken cancellationToken)
    {
        if (contentLength is > 0 and <= MaxSingleSpanResponseLength)
        {
            var length = (int)contentLength;
            var chunk = arena.Rent(length);
            var alreadyBuffered = Math.Min(bufferedEnd - bodyStart, length);

            if (alreadyBuffered > 0)
            {
                recvBuf.AsSpan(bodyStart, alreadyBuffered).CopyTo(chunk.Span);
            }

            var filled = alreadyBuffered;

            while (filled < length)
            {
                var n = await socket
                    .ReceiveAsync(chunk.Memory[filled..length], SocketFlags.None, cancellationToken)
                    .ConfigureAwait(false);

                if (n == 0)
                {
                    throw new HttpRequestException("The response ended prematurely.");
                }

                filled += n;
            }

            var segments = arena.RentSegmentTable(1);
            segments[0] = chunk;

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
                var n = await socket
                    .ReceiveAsync(current.Memory.Slice(position, toRead), SocketFlags.None, cancellationToken)
                    .ConfigureAwait(false);

                if (n == 0)
                {
                    throw new HttpRequestException("The response ended prematurely.");
                }

                position += n;
                remaining -= n;
            }
            else
            {
                var toRead = (int)Math.Min(recvBuf.Length, remaining);
                var n = await socket
                    .ReceiveAsync(recvBuf.AsMemory(0, toRead), SocketFlags.None, cancellationToken)
                    .ConfigureAwait(false);

                if (n == 0)
                {
                    throw new HttpRequestException("The response ended prematurely.");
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
    /// <c>UnreadBytes</c> bytes of <paramref name="recvBuf"/> were received behind the data.
    /// </summary>
    private static async ValueTask<(
        MemorySegment[] Chunks,
        int UsedChunks,
        int LastLength,
        bool? CanReuse,
        int UnreadBytes)>
        ReadChunkedIntoArenaAsync(
            Socket socket,
            byte[] recvBuf,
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
                socket,
                recvBuf,
                bufPos,
                bufEnd,
                cancellationToken).ConfigureAwait(false);
            bufPos = chunkLength.BufPos;
            bufEnd = chunkLength.BufEnd;

            var remainingInChunk = chunkLength.Size;

            if (remainingInChunk == 0)
            {
                canReuse = !await ConsumeTrailersAsync(
                    socket,
                    recvBuf,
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
                    var n = await socket
                        .ReceiveAsync(current.Memory.Slice(position, toRead), SocketFlags.None, cancellationToken)
                        .ConfigureAwait(false);

                    if (n == 0)
                    {
                        throw new HttpRequestException("The chunked response ended prematurely.");
                    }

                    ScanRootEnd(ref scanner, ref rootEnded, current.Span.Slice(position, n));
                    position += n;
                    remainingInChunk -= n;
                }
                else
                {
                    bufEnd = await socket
                        .ReceiveAsync(recvBuf.AsMemory(), SocketFlags.None, cancellationToken)
                        .ConfigureAwait(false);

                    if (bufEnd == 0)
                    {
                        throw new HttpRequestException("The chunked response ended prematurely.");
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
                socket,
                recvBuf,
                bufPos,
                bufEnd,
                cancellationToken).ConfigureAwait(false);
        }

        return (chunks, chunkIndex + 1, position, canReuse, unreadBytes);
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

    private static async ValueTask<SourceResultDocument> ReadUntilEofIntoArenaAsync(
        Socket socket,
        byte[] recvBuf,
        int bodyStart,
        int bufferedEnd,
        IMemoryArena arena,
        SourceResultShape? shape,
        CancellationToken cancellationToken)
    {
        var chunks = arena.RentSegmentTable(64);
        var chunkIndex = 0;
        var chunkSize = SourceResultDocument.GetDataChunkSize(0);
        var current = chunks[0] = arena.Rent(chunkSize);
        var position = 0;

        var initialBuffered = bufferedEnd - bodyStart;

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
        }

        while (true)
        {
            var n = await socket
                .ReceiveAsync(recvBuf.AsMemory(), SocketFlags.None, cancellationToken)
                .ConfigureAwait(false);

            if (n == 0)
            {
                break;
            }

            AppendSpanToArena(
                recvBuf.AsSpan(0, n),
                arena,
                ref chunks,
                ref chunkIndex,
                ref chunkSize,
                ref current,
                ref position);
        }

        return SourceResultDocument.ParseFilled(arena, chunks, chunkIndex + 1, position, shape);
    }

    private static async ValueTask<(SourceResultDocument Document, bool HasExtraBytes)>
        ReadTranscodedBodyAsync(
            Socket socket,
            byte[] recvBuf,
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

        if (headers.IsChunked)
        {
            var bufPos = bodyStart;
            var bufEnd = bufferedEnd;

            while (true)
            {
                var line = await ReadChunkSizeLineAsync(socket, recvBuf, bufPos, bufEnd, cancellationToken)
                    .ConfigureAwait(false);
                bufPos = line.BufPos;
                bufEnd = line.BufEnd;
                var rem = line.Size;

                if (rem == 0)
                {
                    hasExtraBytes = await ConsumeTrailersAsync(
                        socket,
                        recvBuf,
                        bufPos,
                        bufEnd,
                        cancellationToken).ConfigureAwait(false);
                    break;
                }

                while (rem > 0)
                {
                    if (bufPos == bufEnd)
                    {
                        bufPos = 0;
                        bufEnd = await socket
                            .ReceiveAsync(recvBuf.AsMemory(), SocketFlags.None, cancellationToken)
                            .ConfigureAwait(false);

                        if (bufEnd == 0)
                        {
                            throw new HttpRequestException("The chunked response ended prematurely.");
                        }
                    }

                    var take = (int)Math.Min(bufEnd - bufPos, rem);
                    recvBuf.AsSpan(bufPos, take).CopyTo(rawWriter.GetSpan(take));
                    rawWriter.Advance(take);
                    bufPos += take;
                    rem -= take;
                }

                (bufPos, bufEnd) = await ConsumeCrLfAsync(socket, recvBuf, bufPos, bufEnd, cancellationToken)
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
                var toRead = (int)Math.Min(recvBuf.Length, rem);
                var n = await socket
                    .ReceiveAsync(recvBuf.AsMemory(0, toRead), SocketFlags.None, cancellationToken)
                    .ConfigureAwait(false);

                if (n == 0)
                {
                    throw new HttpRequestException("The response ended prematurely.");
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

            while (true)
            {
                var n = await socket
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
        Socket socket,
        byte[] recvBuf,
        int bufPos,
        int bufEnd,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            var available = recvBuf.AsSpan(bufPos, bufEnd - bufPos);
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
                    throw new HttpRequestException("Received an invalid HTTP chunk size.");
                }

                return (size, bufPos + crlfIndex + 2, bufEnd);
            }

            (bufPos, bufEnd) = await CompactAndFillAsync(socket, recvBuf, bufPos, bufEnd, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private static async ValueTask<(int BufPos, int BufEnd)> ConsumeCrLfAsync(
        Socket socket,
        byte[] recvBuf,
        int bufPos,
        int bufEnd,
        CancellationToken cancellationToken)
    {
        while (bufEnd - bufPos < 2)
        {
            (bufPos, bufEnd) = await CompactAndFillAsync(socket, recvBuf, bufPos, bufEnd, cancellationToken)
                .ConfigureAwait(false);
        }

        if (recvBuf[bufPos] != (byte)'\r' || recvBuf[bufPos + 1] != (byte)'\n')
        {
            throw new HttpRequestException("Received an invalid HTTP chunk terminator.");
        }

        return (bufPos + 2, bufEnd);
    }

    /// <summary>
    /// Reads to the end of a chunked answer. Returns <see langword="true"/> when bytes after the
    /// end were already received.
    /// </summary>
    private static async ValueTask<bool> ConsumeTrailersAsync(
        Socket socket,
        byte[] recvBuf,
        int bufPos,
        int bufEnd,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            var available = recvBuf.AsSpan(bufPos, bufEnd - bufPos);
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

            (bufPos, bufEnd) = await CompactAndFillAsync(socket, recvBuf, bufPos, bufEnd, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private static async ValueTask<(int BufPos, int BufEnd)> CompactAndFillAsync(
        Socket socket,
        byte[] recvBuf,
        int bufPos,
        int bufEnd,
        CancellationToken cancellationToken)
    {
        var remaining = bufEnd - bufPos;

        if (remaining > 0 && bufPos > 0)
        {
            Buffer.BlockCopy(recvBuf, bufPos, recvBuf, 0, remaining);
        }

        bufEnd = remaining;

        if (bufEnd == recvBuf.Length)
        {
            throw new HttpRequestException("An HTTP chunk header or trailer line exceeded the buffer size.");
        }

        var n = await socket
            .ReceiveAsync(recvBuf.AsMemory(bufEnd), SocketFlags.None, cancellationToken)
            .ConfigureAwait(false);

        if (n == 0)
        {
            throw new HttpRequestException("The chunked response ended prematurely.");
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
        DirectHttp11SendBuffer buffer,
        ReadOnlySpan<byte> query,
        in VariableValues variables,
        ErrorHandlingMode? onError)
    {
        var writer = new JsonWriter(buffer, JsonOptionDefaults.WriterOptions);
        writer.WriteStartObject();

        if (!query.IsEmpty)
        {
            writer.WritePropertyName(Utf8GraphQLRequestProperties.QueryProp);
            writer.WriteStringValue(query);
        }

        if (onError is { } errorHandlingMode)
        {
            writer.WritePropertyName(Utf8GraphQLRequestProperties.OnErrorProp);
            writer.WriteStringValue(
                errorHandlingMode switch
                {
                    ErrorHandlingMode.Propagate => "PROPAGATE",
                    ErrorHandlingMode.Null => "NULL",
                    _ => throw new ArgumentOutOfRangeException(nameof(onError))
                });
        }

        if (!variables.IsEmpty)
        {
            writer.WritePropertyName(Utf8GraphQLRequestProperties.VariablesProp);
            variables.Values.WriteTo(writer);
        }

        writer.WriteEndObject();
    }

    private static ResponseHeaders ParseResponseHeaders(
        ReadOnlySpan<byte> headerBlock,
        CookieContainer? cookieContainer,
        Uri baseAddress,
        ref bool cookiesDirty)
    {
        var firstCrLf = headerBlock.IndexOf(CrLf);

        if (firstCrLf < 12)
        {
            throw new HttpRequestException("Received a malformed HTTP status line.");
        }

        var statusLine = headerBlock[..firstCrLf];

        if (!statusLine.StartsWith("HTTP/1."u8)
            || statusLine[8] != (byte)' ')
        {
            throw new HttpRequestException("Received an unsupported HTTP response version.");
        }

        var isHttp11 = statusLine[7] == (byte)'1';

        if (!isHttp11 && statusLine[7] != (byte)'0')
        {
            throw new HttpRequestException("Received an unsupported HTTP response version.");
        }

        var statusSlice = statusLine[9..];
        var spaceAfterCode = statusSlice.IndexOf((byte)' ');
        var codeSpan = spaceAfterCode >= 0 ? statusSlice[..spaceAfterCode] : statusSlice;

        if (codeSpan.Length != 3
            || !Utf8Parser.TryParse(codeSpan, out int statusCode, out var consumed)
            || consumed != 3)
        {
            throw new HttpRequestException("Received a malformed HTTP status code.");
        }

        var keepAlive = isHttp11;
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

            var colon = line.IndexOf((byte)':');

            if (colon <= 0)
            {
                continue;
            }

            var name = line[..colon];
            var value = TrimAsciiWhiteSpace(line[(colon + 1)..]);

            if (EqualsIgnoreCaseAscii(name, "Content-Type"u8))
            {
                ParseContentType(value, out mediaKind, out isUtf8, out charset, out rawContentType);
            }
            else if (EqualsIgnoreCaseAscii(name, "Content-Length"u8))
            {
                if (Utf8Parser.TryParse(value, out long parsedLength, out var lenConsumed)
                    && lenConsumed == value.Length
                    && parsedLength >= 0)
                {
                    hasContentLength = true;
                    contentLength = parsedLength;
                }
            }
            else if (EqualsIgnoreCaseAscii(name, "Transfer-Encoding"u8))
            {
                if (ContainsIgnoreCaseAscii(value, "chunked"u8))
                {
                    isChunked = true;
                }
            }
            else if (EqualsIgnoreCaseAscii(name, "Connection"u8))
            {
                if (ContainsIgnoreCaseAscii(value, "close"u8))
                {
                    keepAlive = false;
                }
                else if (!isHttp11 && ContainsIgnoreCaseAscii(value, "keep-alive"u8))
                {
                    keepAlive = true;
                }
            }
            else if (cookieContainer is not null && EqualsIgnoreCaseAscii(name, "Set-Cookie"u8))
            {
                cookieContainer.SetCookies(baseAddress, Encoding.Latin1.GetString(value));
                Volatile.Write(ref cookiesDirty, true);
            }
        }

        // RFC 9112 §6.3: Transfer-Encoding overrides Content-Length.
        if (isChunked)
        {
            hasContentLength = false;
            contentLength = 0;
        }

        return new ResponseHeaders(
            statusCode,
            keepAlive,
            hasContentLength,
            contentLength,
            isChunked,
            mediaKind,
            isUtf8,
            charset,
            rawContentType);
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
            || handler.ResponseHeaderEncodingSelector is not null)
        {
            return false;
        }

        if (handler.UseCookies && handler.CookieContainer.Count > 0)
        {
            return false;
        }

        if (handler.UseProxy)
        {
            var proxy = handler.Proxy ?? HttpClient.DefaultProxy;

            if (proxy?.IsBypassed(baseAddress) is false)
            {
                var proxyUri = proxy.GetProxy(baseAddress);

                if (proxyUri is not null && proxyUri != baseAddress)
                {
                    return false;
                }
            }
        }

        return true;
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

    private static bool IsRedirectStatusCode(int statusCode)
        => statusCode is 301 or 302 or 303 or 307 or 308;

    private static void EnsureSuccessStatusCode(int statusCode)
    {
        if (statusCode is < 200 or >= 300)
        {
            throw new HttpRequestException(
                $"Response status code does not indicate success: {statusCode}.",
                inner: null,
                (HttpStatusCode)statusCode);
        }
    }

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
