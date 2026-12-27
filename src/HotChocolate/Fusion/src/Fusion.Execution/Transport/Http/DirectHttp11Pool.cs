using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using HotChocolate.Fusion.Execution;

namespace HotChocolate.Fusion.Transport.Http;

internal readonly record struct DirectHttp11PoolKey(
    string Host,
    int Port,
    int MaxConnectionsPerServer,
    TimeSpan ConnectTimeout,
    TimeSpan PooledConnectionLifetime,
    TimeSpan PooledConnectionIdleTimeout);

internal sealed class DirectHttp11Connection : IDisposable
{
    public const int InitialRecvBufferSize = 2 * 1024;
    public const int MaxRetainedRecvBufferSize = 8 * 1024;

    private ValueTask<int> _receive;
    private CancellationTokenSource? _drainCancellation;

    public DirectHttp11Connection(Socket socket, long createdAt)
    {
        Socket = socket;
        CreatedAt = createdAt;
        LastUsedAt = createdAt;
    }

    public Socket Socket { get; }

    public byte[] RecvBuffer { get; private set; } = new byte[InitialRecvBufferSize];

    /// <summary>
    /// Gets the source that ends the drain of an answer when it is canceled.
    /// It is created with the first drain.
    /// </summary>
    public CancellationTokenSource DrainCancellation => _drainCancellation ??= new();

    public long CreatedAt { get; }

    public long LastUsedAt { get; set; }

    /// <summary>
    /// Gets or sets how long the connection can be idle according to the server.
    /// <see cref="long.MaxValue"/> means that the server has set no limit.
    /// </summary>
    public long KeepAliveTicks { get; set; } = long.MaxValue;

    public bool IsLifetimeExpired(long now, long maxLifetimeTicks)
        => maxLifetimeTicks > 0 && (now - CreatedAt) >= maxLifetimeTicks;

    public bool IsIdleExpired(long now, long maxIdleTicks)
        => (maxIdleTicks > 0 && (now - LastUsedAt) >= maxIdleTicks)
            || (now - LastUsedAt) >= KeepAliveTicks;

    /// <summary>
    /// Starts to receive the answer of the next request into <see cref="RecvBuffer"/>.
    /// Returns <see langword="false"/> when the receive has already completed.
    /// </summary>
    public bool TryStartReceive(CancellationToken cancellationToken)
    {
        try
        {
            _receive = Socket.ReceiveAsync(
                RecvBuffer.AsMemory(),
                SocketFlags.None,
                cancellationToken);
        }
        catch (Exception exception)
        {
            _receive = ValueTask.FromException<int>(exception);
        }

        return !_receive.IsCompleted;
    }

    /// <summary>
    /// Hands the started receive to the caller, who must await it once.
    /// </summary>
    public ValueTask<int> TakeReceive()
    {
        var receive = _receive;
        _receive = default;
        return receive;
    }

    /// <summary>
    /// Cancels <see cref="DrainCancellation"/> after the given timeout.
    /// <see cref="TimeSpan.Zero"/> cancels it before this returns, and
    /// <see cref="Timeout.InfiniteTimeSpan"/> never cancels it.
    /// </summary>
    public void CancelDrainAfter(TimeSpan timeout)
    {
        if (timeout == TimeSpan.Zero)
        {
            DrainCancellation.Cancel();
        }
        else if (timeout != Timeout.InfiniteTimeSpan)
        {
            DrainCancellation.CancelAfter(timeout);
        }
    }

    /// <summary>
    /// Makes sure that <see cref="RecvBuffer"/> has at least
    /// <see cref="MaxRetainedRecvBufferSize"/> bytes and returns it.
    /// The received bytes keep their positions.
    /// </summary>
    public byte[] ExpandRecvBuffer()
    {
        if (RecvBuffer.Length < MaxRetainedRecvBufferSize)
        {
            var expanded = new byte[MaxRetainedRecvBufferSize];
            RecvBuffer.CopyTo(expanded, 0);
            RecvBuffer = expanded;
        }

        return RecvBuffer;
    }

    public void Dispose()
    {
        if (_receive.IsFaulted)
        {
            // Observes the exception of a receive that nobody awaits.
            _ = _receive.AsTask().Exception;
        }

        try
        {
            Socket.Dispose();
        }
        catch
        {
            // Ignore disposal errors on already-closed sockets.
        }

        _drainCancellation?.Dispose();
    }
}

/// <summary>
/// A bounded LIFO pool of keep-alive TCP sockets for a single HTTP/1.1 endpoint.
/// </summary>
internal sealed class DirectHttp11Pool
{
    private static readonly long s_dnsCacheTicks = 60 * Stopwatch.Frequency;
    private static readonly long s_scavengeIntervalTicks = 30 * Stopwatch.Frequency;

#if NET9_0_OR_GREATER
    private readonly Lock _sync = new();
#else
    private readonly object _sync = new();
#endif
    private readonly string _host;
    private readonly int _port;
    private readonly int _maxConnections;
    private readonly TimeSpan _connectTimeout;
    private readonly long _maxLifetimeTicks;
    private readonly long _maxIdleTicks;
    private readonly IPAddress[]? _staticAddresses;

    private DirectHttp11Connection?[] _idle;
    private int _idleCount;
    private int _totalConnections;
    private Queue<TaskCompletionSource<DirectHttp11Connection?>>? _waiters;
    private IPAddress[]? _cachedAddresses;
    private long _dnsResolvedAt;
    private long _lastScavengeAt;

    public DirectHttp11Pool(DirectHttp11PoolKey key)
    {
        _host = key.Host;
        _port = key.Port;
        _maxConnections = key.MaxConnectionsPerServer > 0
            ? key.MaxConnectionsPerServer
            : int.MaxValue;
        _connectTimeout = key.ConnectTimeout;
        _maxLifetimeTicks = ToTicks(key.PooledConnectionLifetime);
        _maxIdleTicks = ToTicks(key.PooledConnectionIdleTimeout);

        var initialArraySize = Math.Min(_maxConnections, 32);
        _idle = new DirectHttp11Connection?[Math.Max(initialArraySize, 4)];
        _lastScavengeAt = Stopwatch.GetTimestamp();

        if (IPAddress.TryParse(_host, out var ip))
        {
            _staticAddresses = [ip];
        }
    }

    /// <summary>
    /// Gets a connection that has started to receive the answer of the next request.
    /// The caller must pass it to either <see cref="Return"/> or <see cref="Discard"/> once.
    /// Returns <see langword="null"/> when the call needs a new connection and
    /// <paramref name="requiresHttpClient"/> returns <see langword="true"/>.
    /// </summary>
    public ValueTask<DirectHttp11Connection?> AcquireAsync(
        Func<bool> requiresHttpClient,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            DirectHttp11Connection? idle = null;
            DirectHttp11Connection? expiredFirst = null;
            List<DirectHttp11Connection>? expiredExtra = null;
            TaskCompletionSource<DirectHttp11Connection?>? waiter = null;
            var now = Stopwatch.GetTimestamp();

            lock (_sync)
            {
                while (idle is null && _idleCount > 0)
                {
                    var conn = _idle[--_idleCount]!;
                    _idle[_idleCount] = null;

                    if (!conn.IsLifetimeExpired(now, _maxLifetimeTicks)
                        && !conn.IsIdleExpired(now, _maxIdleTicks))
                    {
                        idle = conn;
                    }
                    else
                    {
                        _totalConnections--;
                        TrackExpired(conn, ref expiredFirst, ref expiredExtra);
                    }
                }

                if (idle is null)
                {
                    if (_totalConnections < _maxConnections)
                    {
                        _totalConnections++;
                    }
                    else
                    {
                        _waiters ??= new Queue<TaskCompletionSource<DirectHttp11Connection?>>();

                        // Canceled calls leave the queue.
                        while (_waiters.TryPeek(out var first) && first.Task.IsCompleted)
                        {
                            _waiters.Dequeue();
                        }

                        waiter = new TaskCompletionSource<DirectHttp11Connection?>(
                            TaskCreationOptions.RunContinuationsAsynchronously);
                        _waiters.Enqueue(waiter);
                    }
                }
            }

            DisposeExpired(expiredFirst, expiredExtra);

            if (idle is null)
            {
                return waiter is null
                    ? ConnectAndTrackAsync(requiresHttpClient, cancellationToken)
                    : WaitForConnectionAsync(waiter, requiresHttpClient, cancellationToken);
            }

            if (idle.TryStartReceive(cancellationToken))
            {
                return new ValueTask<DirectHttp11Connection?>(idle);
            }

            Discard(idle);
        }
    }

    public void Return(DirectHttp11Connection connection)
    {
        var now = Stopwatch.GetTimestamp();
        connection.LastUsedAt = now;
        HandOverOrStore(connection, now);
    }

    /// <summary>
    /// Hands the connection to a waiting call or keeps it for a later one. The time at which it was
    /// last used stays the same.
    /// </summary>
    private void HandOverOrStore(DirectHttp11Connection connection, long now)
    {
        var disposeReturned = false;
        TaskCompletionSource<DirectHttp11Connection?>? waiterToHandConnection = null;
        TaskCompletionSource<DirectHttp11Connection?>? waiterToConnect = null;
        DirectHttp11Connection? expiredFirst = null;
        List<DirectHttp11Connection>? expiredExtra = null;

        lock (_sync)
        {
            if (connection.IsLifetimeExpired(now, _maxLifetimeTicks))
            {
                _totalConnections--;
                disposeReturned = true;

                if (TryDequeueLiveWaiter(out waiterToConnect))
                {
                    _totalConnections++;
                }
            }
            else if (TryDequeueLiveWaiter(out waiterToHandConnection))
            {
                // Hand directly to the queued waiter outside the lock.
            }
            else
            {
                if (_idleCount == _idle.Length)
                {
                    var newCapacity = Math.Min(
                        _maxConnections,
                        Math.Max(_idle.Length * 2, _idleCount + 1));
                    Array.Resize(ref _idle, newCapacity);
                }

                _idle[_idleCount++] = connection;

                if (_maxIdleTicks > 0 && (now - _lastScavengeAt) >= s_scavengeIntervalTicks)
                {
                    _lastScavengeAt = now;
                    ScavengeIdleLocked(now, ref expiredFirst, ref expiredExtra);
                }
            }
        }

        if (disposeReturned)
        {
            connection.Dispose();
        }

        DisposeExpired(expiredFirst, expiredExtra);

        if (waiterToHandConnection is not null)
        {
            HandOver(connection, waiterToHandConnection);
        }
        else if (waiterToConnect is not null)
        {
            if (!waiterToConnect.TrySetResult(null))
            {
                ReleaseConnectionSlot();
            }
        }
    }

    /// <summary>
    /// Hands the connection to <paramref name="waiter"/>, or to the next call when that one was
    /// canceled.
    /// </summary>
    private void HandOver(
        DirectHttp11Connection connection,
        TaskCompletionSource<DirectHttp11Connection?> waiter)
    {
        if (!waiter.TrySetResult(connection))
        {
            HandOverOrStore(connection, Stopwatch.GetTimestamp());
        }
    }

    public void Discard(DirectHttp11Connection connection)
    {
        connection.Dispose();
        ReleaseConnectionSlot();
    }

    private void ReleaseConnectionSlot()
    {
        TaskCompletionSource<DirectHttp11Connection?>? waiterToConnect;

        lock (_sync)
        {
            _totalConnections--;

            if (TryDequeueLiveWaiter(out waiterToConnect))
            {
                _totalConnections++;
            }
        }

        if (waiterToConnect?.TrySetResult(null) is false)
        {
            ReleaseConnectionSlot();
        }
    }

    private bool TryDequeueLiveWaiter(out TaskCompletionSource<DirectHttp11Connection?>? waiter)
    {
        if (_waiters is not null)
        {
            while (_waiters.TryDequeue(out var candidate))
            {
                if (!candidate.Task.IsCompleted)
                {
                    waiter = candidate;
                    return true;
                }
            }
        }

        waiter = null;
        return false;
    }

    private void ScavengeIdleLocked(
        long now,
        ref DirectHttp11Connection? expiredFirst,
        ref List<DirectHttp11Connection>? expiredExtra)
    {
        var write = 0;

        for (var read = 0; read < _idleCount; read++)
        {
            var candidate = _idle[read]!;

            if (candidate.IsLifetimeExpired(now, _maxLifetimeTicks)
                || candidate.IsIdleExpired(now, _maxIdleTicks))
            {
                _totalConnections--;
                TrackExpired(candidate, ref expiredFirst, ref expiredExtra);
            }
            else
            {
                _idle[write++] = candidate;
            }
        }

        if (write < _idleCount)
        {
            _idle.AsSpan(write, _idleCount - write).Clear();
            _idleCount = write;
        }
    }

    private async ValueTask<DirectHttp11Connection?> WaitForConnectionAsync(
        TaskCompletionSource<DirectHttp11Connection?> waiter,
        Func<bool> requiresHttpClient,
        CancellationToken cancellationToken)
    {
        var registration = cancellationToken.Register(
            static state => ((TaskCompletionSource<DirectHttp11Connection?>)state!).TrySetCanceled(),
            waiter);
        DirectHttp11Connection? conn;

        try
        {
            conn = await waiter.Task.ConfigureAwait(false);
        }
        finally
        {
            await registration.DisposeAsync().ConfigureAwait(false);
        }

        if (conn is not null)
        {
            if (!conn.IsIdleExpired(Stopwatch.GetTimestamp(), _maxIdleTicks)
                && conn.TryStartReceive(cancellationToken))
            {
                return conn;
            }

            // The new connection takes over the slot of the closed or expired one.
            conn.Dispose();
        }

        return await ConnectAndTrackAsync(requiresHttpClient, cancellationToken)
            .ConfigureAwait(false);
    }

    private async ValueTask<DirectHttp11Connection?> ConnectAndTrackAsync(
        Func<bool> requiresHttpClient,
        CancellationToken cancellationToken)
    {
        if (requiresHttpClient())
        {
            ReleaseConnectionSlot();
            return null;
        }

        try
        {
            var socket = await ConnectSocketAsync(cancellationToken).ConfigureAwait(false);
            var connection = new DirectHttp11Connection(socket, Stopwatch.GetTimestamp());

            if (connection.TryStartReceive(cancellationToken))
            {
                return connection;
            }

            connection.Dispose();
            cancellationToken.ThrowIfCancellationRequested();
            throw ThrowHelper.UnexpectedReceiveOnNewConnection(_host, _port);
        }
        catch
        {
            ReleaseConnectionSlot();
            throw;
        }
    }

    private async ValueTask<Socket> ConnectSocketAsync(CancellationToken cancellationToken)
    {
        var addresses = await GetAddressesAsync(forceRefresh: false, cancellationToken).ConfigureAwait(false);
        Exception? lastException = null;

        for (var attempt = 0; attempt < 2; attempt++)
        {
            for (var i = 0; i < addresses.Length; i++)
            {
                var address = addresses[i];
                var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
                {
                    NoDelay = true,
                    Blocking = false
                };

                try
                {
                    if (_connectTimeout != Timeout.InfiniteTimeSpan)
                    {
                        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                        timeoutCts.CancelAfter(_connectTimeout);
                        await socket.ConnectAsync(address, _port, timeoutCts.Token).ConfigureAwait(false);
                    }
                    else
                    {
                        await socket.ConnectAsync(address, _port, cancellationToken).ConfigureAwait(false);
                    }

                    return socket;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    socket.Dispose();
                    throw;
                }
                catch (Exception ex)
                {
                    socket.Dispose();
                    lastException = ex;
                }
            }

            if (_staticAddresses is not null || attempt > 0)
            {
                break;
            }

            addresses = await GetAddressesAsync(forceRefresh: true, cancellationToken).ConfigureAwait(false);
        }

        throw ThrowHelper.ConnectFailed(_host, _port, lastException);
    }

    private async ValueTask<IPAddress[]> GetAddressesAsync(bool forceRefresh, CancellationToken cancellationToken)
    {
        if (_staticAddresses is not null)
        {
            return _staticAddresses;
        }

        var now = Stopwatch.GetTimestamp();

        if (!forceRefresh)
        {
            var cached = Volatile.Read(ref _cachedAddresses);

            if (cached is not null && (now - Volatile.Read(ref _dnsResolvedAt)) < s_dnsCacheTicks)
            {
                return cached;
            }
        }

        IPAddress[] resolved;

        try
        {
            resolved = await Dns.GetHostAddressesAsync(_host, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (SocketException ex)
        {
            throw ThrowHelper.ConnectFailed(_host, _port, ex);
        }

        if (resolved.Length == 0)
        {
            throw ThrowHelper.NoAddressResolved(_host);
        }

        Volatile.Write(ref _cachedAddresses, resolved);
        Volatile.Write(ref _dnsResolvedAt, Stopwatch.GetTimestamp());
        return resolved;
    }

    private static long ToTicks(TimeSpan duration)
    {
        if (duration == Timeout.InfiniteTimeSpan || duration <= TimeSpan.Zero)
        {
            return 0;
        }

        return (long)(duration.TotalSeconds * Stopwatch.Frequency);
    }

    private static void TrackExpired(
        DirectHttp11Connection conn,
        ref DirectHttp11Connection? first,
        ref List<DirectHttp11Connection>? extra)
    {
        if (first is null)
        {
            first = conn;
        }
        else
        {
            extra ??= [];
            extra.Add(conn);
        }
    }

    private static void DisposeExpired(
        DirectHttp11Connection? first,
        List<DirectHttp11Connection>? extra)
    {
        first?.Dispose();

        if (extra is not null)
        {
            for (var i = 0; i < extra.Count; i++)
            {
                extra[i].Dispose();
            }
        }
    }
}
