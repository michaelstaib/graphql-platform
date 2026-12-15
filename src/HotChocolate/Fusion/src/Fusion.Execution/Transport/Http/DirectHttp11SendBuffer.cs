using System.Buffers;
using System.Buffers.Text;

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

    private byte[] _buffer = new byte[InitialCapacity];
    private int _position;

    public int Length => _position;

    public ReadOnlySpan<byte> WrittenSpan => _buffer.AsSpan(0, _position);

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
    /// Writes the HTTP/1.1 request header immediately before <paramref name="bodyStart"/> and
    /// returns the contiguous request payload ready to send on a socket.
    /// </summary>
    public ReadOnlyMemory<byte> FinalizeRequest(
        ReadOnlySpan<byte> prefix,
        in DirectHttp11HeaderPropagator.PreparedHeaders propagatedHeaders,
        int bodyStart)
    {
        var bodyLength = _position - bodyStart;
        Span<byte> lengthDigits = stackalloc byte[MaxContentLengthDigits];

        if (!Utf8Formatter.TryFormat(bodyLength, lengthDigits, out var digitCount))
        {
            throw new InvalidOperationException("The GraphQL HTTP request body is too large.");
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
            offset += propagatedHeaders.WriteTo(span[offset..]);
        }

        ContentLengthPrefix.CopyTo(span[offset..]);
        offset += ContentLengthPrefix.Length;

        lengthDigits[..digitCount].CopyTo(span[offset..]);
        offset += digitCount;

        HeaderEnd.CopyTo(span[offset..]);

        return _buffer.AsMemory(startOffset, _position - startOffset);
    }

    /// <summary>
    /// Resets the write position and shrinks oversized buffers back to the default capacity.
    /// </summary>
    public void Reset()
    {
        _position = 0;

        if (_buffer.Length > MaxRetainedCapacity)
        {
            _buffer = new byte[InitialCapacity];
        }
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
    }
}
