using System.Buffers;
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
    private int _bodyStart;

    private DirectHttp11SendBuffer()
    {
        _buffer = _retained;
        _writer = new JsonWriter(this, JsonOptionDefaults.WriterOptions);
    }

    public int Length => _position;

    public ReadOnlySpan<byte> WrittenSpan => _buffer.AsSpan(0, _position);

    /// <summary>
    /// Gets the room behind the written bytes, which may be empty.
    /// </summary>
    public Span<byte> FreeSpan => _buffer.AsSpan(_position);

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
    /// Makes room for the given number of bytes behind the written ones.
    /// </summary>
    public void Reserve(int length)
        => EnsureCapacity(checked(_position + length));

    /// <summary>
    /// Makes room for headers of the given length and for what <see cref="BeginBody"/> writes.
    /// </summary>
    public void ReserveHeaders(int length)
        => Reserve(
            checked(
                length
                + ContentLengthPrefix.Length
                + MaxContentLengthDigits
                + HeaderEnd.Length));

    /// <summary>
    /// Ends the headers written so far with the <c>Content-Length</c> header, whose value
    /// <see cref="FinalizeRequest"/> fills in. The body is written next.
    /// </summary>
    public void BeginBody()
    {
        Write(ContentLengthPrefix);
        EnsureCapacity(_position + MaxContentLengthDigits);
        _position += MaxContentLengthDigits;
        Write(HeaderEnd);
        _bodyStart = _position;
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
    /// Fills in the length of the body written since <see cref="BeginBody"/> and sets
    /// <see cref="Payload"/> to the contiguous request ready to send on a socket.
    /// </summary>
    public void FinalizeRequest()
    {
        var lengthEnd = _bodyStart - HeaderEnd.Length;
        var lengthStart = lengthEnd;
        var remaining = _position - _bodyStart;

        do
        {
            _buffer[--lengthStart] = (byte)('0' + (remaining % 10));
            remaining /= 10;
        }
        while (remaining > 0);

        // The headers move up to the first digit.
        var headers = _buffer.AsSpan(0, lengthEnd - MaxContentLengthDigits);
        var start = lengthStart - headers.Length;
        headers.CopyTo(_buffer.AsSpan(start));

        Payload = _buffer.AsMemory(start, _position - start);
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

    public void Write(ReadOnlySpan<byte> value)
    {
        EnsureCapacity(_position + value.Length);
        value.CopyTo(_buffer.AsSpan(_position));
        _position += value.Length;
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
