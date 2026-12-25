using System.Buffers;
using System.Buffers.Text;
using HotChocolate.Fusion.Execution;
using HotChocolate.Fusion.Transport.Serialization;
using HotChocolate.Text.Json;

namespace HotChocolate.Fusion.Transport.Http;

/// <summary>
/// A reusable contiguous buffer writer that frames an HTTP/1.1 POST request header and JSON body
/// without clearing the buffer between requests.
/// </summary>
internal sealed class DirectHttp11SendBuffer : IBufferWriter<byte>
{
    private const int InitialCapacity = 2048;
    private const int MaxRetainedCapacity = 8 * 1024;
    private const int MaxContentLengthDigits = 10;

    private static ReadOnlySpan<byte> ContentLengthPrefix => "Content-Length: "u8;
    private static ReadOnlySpan<byte> HeaderEnd => "\r\n\r\n"u8;

    [ThreadStatic]
    private static DirectHttp11SendBuffer? s_cached;

    private readonly JsonWriter _writer;
    private byte[] _retained = new byte[InitialCapacity];
    private byte[] _buffer;
    private int _position;

    private DirectHttp11SendBuffer()
    {
        _buffer = _retained;
        _writer = new JsonWriter(this, JsonOptionDefaults.WriterOptions);
    }

    public int Length => _position;

    public ReadOnlySpan<byte> WrittenSpan => _buffer.AsSpan(0, _position);

    /// <summary>
    /// Gets the request that <see cref="FinalizeRequest"/> has framed.
    /// It is valid until the buffer is returned.
    /// </summary>
    public ReadOnlyMemory<byte> Payload { get; private set; }

    /// <summary>
    /// Gets an empty buffer that belongs to the caller until it is passed to <see cref="Return"/>.
    /// </summary>
    public static DirectHttp11SendBuffer Rent()
    {
        var buffer = s_cached;

        if (buffer is null)
        {
            return new DirectHttp11SendBuffer();
        }

        s_cached = null;
        return buffer;
    }

    /// <summary>
    /// Takes back a buffer that nobody uses anymore, on any thread.
    /// A buffer whose send has failed or was canceled must not be returned.
    /// </summary>
    public static void Return(DirectHttp11SendBuffer buffer)
    {
        if (s_cached is null)
        {
            buffer.Reset();
            s_cached = buffer;
        }
    }

    /// <summary>
    /// Reserves space at the start of the buffer for the HTTP/1.1 request header so the JSON body
    /// can be written directly after it without copying.
    /// </summary>
    public int BeginBody(int prefixLength, int propagatedHeadersLength)
    {
        var reserved = prefixLength
            + propagatedHeadersLength
            + ContentLengthPrefix.Length
            + MaxContentLengthDigits
            + HeaderEnd.Length;

        EnsureCapacity(reserved);
        _position = reserved;
        return reserved;
    }

    /// <summary>
    /// Gets the JSON writer of this buffer in its initial state.
    /// It is valid until the next call.
    /// </summary>
    public JsonWriter ResetWriter()
    {
        _writer.Reset(this);
        _writer.NullIgnoreCondition = JsonNullIgnoreCondition.None;
        return _writer;
    }

    /// <summary>
    /// Writes the HTTP/1.1 request header immediately before <paramref name="bodyStart"/> and
    /// sets <see cref="Payload"/> to the contiguous request ready to send on a socket.
    /// Throws when the propagated headers no longer have the length they were measured with.
    /// </summary>
    public void FinalizeRequest(
        ReadOnlySpan<byte> prefix,
        in DirectHttp11HeaderPropagator.PreparedHeaders propagatedHeaders,
        int bodyStart)
    {
        var bodyLength = _position - bodyStart;
        Span<byte> lengthDigits = stackalloc byte[MaxContentLengthDigits];

        if (!Utf8Formatter.TryFormat(bodyLength, lengthDigits, out var digitCount))
        {
            throw ThrowHelper.RequestBodyTooLarge();
        }

        var exactHeaderLength = prefix.Length
            + propagatedHeaders.ByteCount
            + ContentLengthPrefix.Length
            + digitCount
            + HeaderEnd.Length;

        var startOffset = bodyStart - exactHeaderLength;
        var span = _buffer.AsSpan(startOffset, exactHeaderLength);
        var offset = 0;

        prefix.CopyTo(span);
        offset += prefix.Length;

        if (propagatedHeaders.ByteCount > 0)
        {
            var written = propagatedHeaders.WriteTo(span[offset..]);

            if (written != propagatedHeaders.ByteCount)
            {
                throw ThrowHelper.PropagatedHeadersChanged();
            }

            offset += written;
        }

        ContentLengthPrefix.CopyTo(span[offset..]);
        offset += ContentLengthPrefix.Length;

        lengthDigits[..digitCount].CopyTo(span[offset..]);
        offset += digitCount;

        HeaderEnd.CopyTo(span[offset..]);

        Payload = _buffer.AsMemory(startOffset, _position - startOffset);
    }

    /// <summary>
    /// Resets the write position and replaces an oversized array with the retained one.
    /// </summary>
    public void Reset()
    {
        _position = 0;
        Payload = default;
        _buffer = _retained;
    }

    public void Advance(int count)
    {
        _position += count;
    }

    public Memory<byte> GetMemory(int sizeHint = 0)
    {
        var needed = _position + Math.Max(sizeHint, 256);
        EnsureCapacity(needed);
        return _buffer.AsMemory(_position);
    }

    public Span<byte> GetSpan(int sizeHint = 0)
    {
        var needed = _position + Math.Max(sizeHint, 256);
        EnsureCapacity(needed);
        return _buffer.AsSpan(_position);
    }

    private void EnsureCapacity(int requiredCapacity)
    {
        if (requiredCapacity <= _buffer.Length)
        {
            return;
        }

        var newLength = _buffer.Length;

        while (newLength < requiredCapacity)
        {
            newLength = checked(newLength * 2);
        }

        var next = new byte[newLength];

        if (_position > 0)
        {
            Buffer.BlockCopy(_buffer, 0, next, 0, _position);
        }

        _buffer = next;

        if (newLength <= MaxRetainedCapacity)
        {
            _retained = next;
        }
    }
}
