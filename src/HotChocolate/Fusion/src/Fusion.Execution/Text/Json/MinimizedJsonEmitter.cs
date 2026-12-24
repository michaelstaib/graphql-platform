using System.Buffers;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using HotChocolate.Text.Json;

namespace HotChocolate.Fusion.Text.Json;

/// <summary>
/// Writes minimized JSON tokens into a buffer writer without escaping. Property names are
/// written as pre-encoded tokens and values as raw JSON. The written bytes are committed to
/// the buffer writer by <see cref="Flush"/>.
/// </summary>
internal ref struct MinimizedJsonEmitter
{
    /// <summary>
    /// The minimum size hint of every span requested from the buffer writer.
    /// </summary>
    private const int MinimumSpanSize = 2 * 1024;

    /// <summary>
    /// The number of bytes copied at once for a short token whose buffer extends past it.
    /// </summary>
    internal const int BlockSize = 32;

    /// <summary>
    /// The maximum length of a value that <see cref="TryWriteSeparatedProperty"/> accepts.
    /// </summary>
    internal const int MaxInlineValueLength = 2048;

    // The literals true, false and null, each followed by zero bytes up to the block size.
    private static ReadOnlySpan<byte> LiteralBlocks =>
        "true\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0"u8
        + "false\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0"u8
        + "null\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0"u8;

    private readonly IBufferWriter<byte> _output;
    private readonly int _maxDepth;

    // The start of the current output span, the position of the next write and the end of the span.
    private ref byte _start;
    private ref byte _next;
    private ref byte _end;

    private int _spanGeneration;
    private int _depth;

    // The number of bytes to skip in a name token that starts with a list separator: zero when
    // the next token needs a separator, one when it does not.
    private byte _separatorSkip;

    /// <summary>
    /// Initializes a new emitter that starts at <paramref name="depth"/> and writes the
    /// first token without a list separator.
    /// </summary>
    public MinimizedJsonEmitter(IBufferWriter<byte> output, int depth, int maxDepth)
    {
        _output = output;
        _depth = depth;
        _maxDepth = maxDepth;
        _spanGeneration = 0;
        _separatorSkip = 1;
    }

    /// <summary>
    /// Gets the literal <c>true</c> as a block of <see cref="BlockSize"/> readable bytes.
    /// </summary>
    public static ref byte TrueBlock
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => ref MemoryMarshal.GetReference(LiteralBlocks);
    }

    /// <summary>
    /// Gets the literal <c>false</c> as a block of <see cref="BlockSize"/> readable bytes.
    /// </summary>
    public static ref byte FalseBlock
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => ref Unsafe.Add(ref MemoryMarshal.GetReference(LiteralBlocks), BlockSize);
    }

    /// <summary>
    /// Gets the literal <c>null</c> as a block of <see cref="BlockSize"/> readable bytes.
    /// </summary>
    public static ref byte NullBlock
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => ref Unsafe.Add(ref MemoryMarshal.GetReference(LiteralBlocks), 2 * BlockSize);
    }

    /// <summary>
    /// Gets or sets a value indicating whether the next token needs a list separator.
    /// </summary>
    private bool NeedsSeparator
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        readonly get => _separatorSkip == 0;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        set => _separatorSkip = value ? (byte)0 : (byte)1;
    }

    /// <summary>
    /// Gets the number of uncommitted bytes in the current output span.
    /// </summary>
    private readonly int Written
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => (int)Unsafe.ByteOffset(ref _start, ref _next);
    }

    /// <summary>
    /// Gets the number of bytes that fit in the current output span.
    /// </summary>
    private readonly int Available
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => (int)Unsafe.ByteOffset(ref _next, ref _end);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteStartObject() => WriteStart(JsonConstants.OpenBrace);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteStartArray() => WriteStart(JsonConstants.OpenBracket);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteEndObject() => WriteEnd(JsonConstants.CloseBrace);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteEndArray() => WriteEnd(JsonConstants.CloseBracket);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void CheckObjectDepth()
    {
        if (_depth >= _maxDepth)
        {
            ThrowMaxDepthExceeded();
        }
    }

    /// <summary>
    /// Emits any pending comma separator and returns the generation of the current output span
    /// and the starting position so the caller can capture the formatted bytes of a single value.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int BeginValueCapture(out int startPosition)
    {
        if (NeedsSeparator)
        {
            if (Available < 1)
            {
                Grow(1);
            }

            _next = JsonConstants.Comma;
            Advance(1);
            NeedsSeparator = false;
        }

        startPosition = Written;
        return _spanGeneration;
    }

    /// <summary>
    /// Returns the bytes written since <see cref="BeginValueCapture"/> when no other output span
    /// was requested since then. The buffer writer may return the same memory for a new span.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryEndValueCapture(
        int spanGeneration,
        int startPosition,
        out ReadOnlySpan<byte> captured)
    {
        var length = Written - startPosition;

        if (spanGeneration == _spanGeneration && length > 0)
        {
            captured = MemoryMarshal.CreateReadOnlySpan(
                ref Unsafe.Add(ref _start, startPosition),
                length);
            return true;
        }

        captured = default;
        return false;
    }

    /// <summary>
    /// Writes a property name token that already contains the quotes and the colon.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WritePropertyName(ReadOnlySpan<byte> utf8PropertyNameToken)
    {
        var span = GetSpan(utf8PropertyNameToken.Length + 1);
        var written = 0;

        if (NeedsSeparator)
        {
            span[written++] = JsonConstants.Comma;
        }

        utf8PropertyNameToken.CopyTo(span[written..]);
        Advance(written + utf8PropertyNameToken.Length);
        NeedsSeparator = false;
    }

    /// <summary>
    /// Writes the property name token held by the first <paramref name="length"/> bytes of
    /// <paramref name="buffer"/>; the token already contains the quotes and the colon.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WritePropertyName(ReadOnlySpan<byte> buffer, int length)
    {
        Debug.Assert((uint)length <= (uint)buffer.Length);

        if (length > BlockSize || buffer.Length < BlockSize)
        {
            WritePropertyName(buffer[..length]);
            return;
        }

        WriteBlock(ref MemoryMarshal.GetReference(buffer), length);
        NeedsSeparator = false;
    }

    /// <summary>
    /// Ensures that the current output span has room for <see cref="BlockSize"/> bytes.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void EnsureBlock()
    {
        if (Available < BlockSize)
        {
            Grow(BlockSize);
        }
    }

    /// <summary>
    /// Writes a property name token of a list separator, the quoted name and a colon, without the
    /// separator when none is needed. <paramref name="token"/> must have <see cref="BlockSize"/> + 1
    /// readable bytes and <paramref name="length"/> must not exceed <see cref="BlockSize"/>.
    /// <see cref="EnsureBlock"/> must be called before.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteSeparatedPropertyName(ref byte token, int length)
    {
        Debug.Assert(length is > 1 and <= BlockSize);
        Debug.Assert(Available >= BlockSize);

        ref var destination = ref _next;
        var skipped = _separatorSkip;

        // The bytes a block writes past its token stay uncommitted until the next write
        // overwrites them.
        CopyBlock(ref Unsafe.Add(ref token, skipped), ref destination);
        _next = ref Unsafe.Add(ref destination, (uint)(length - skipped));
        NeedsSeparator = false;
    }

    /// <summary>
    /// Gets the number of bytes in the complete blocks covering a value.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int GetBlockLength(int length)
    {
        Debug.Assert(length is > 0 and <= int.MaxValue - BlockSize);
        return (length + BlockSize - 1) & -BlockSize;
    }

    /// <summary>
    /// Writes a property name as <see cref="WriteSeparatedPropertyName"/> does, followed by
    /// the raw JSON at <paramref name="value"/>. The complete blocks covering the value must
    /// be readable, including any padding after its final byte.
    /// </summary>
    /// <returns>
    /// <c>false</c> if the current output span has less than two blocks of room beyond the value
    /// and nothing was written; otherwise, <c>true</c>.
    /// </returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryWriteSeparatedProperty(
        ref byte token,
        int length,
        ref byte value,
        int valueLength)
    {
        Debug.Assert(length is > 1 and <= BlockSize);
        Debug.Assert(valueLength is > 0 and <= MaxInlineValueLength);

        // One block holds the name and the other one the padding of the value.
        if (Available < (2 * BlockSize) + valueLength)
        {
            return false;
        }

        ref var destination = ref _next;
        var skipped = _separatorSkip;

        CopyBlock(ref Unsafe.Add(ref token, skipped), ref destination);
        destination = ref Unsafe.Add(ref destination, (uint)(length - skipped));

        // The next token overwrites any uncommitted bytes in the last block.
        CopyBlocks(ref value, ref destination, valueLength);
        _next = ref Unsafe.Add(ref destination, (uint)valueLength);
        NeedsSeparator = true;
        return true;
    }

    /// <summary>
    /// Writes a quoted, already escaped property name followed by a colon.
    /// </summary>
    public void WriteQuotedPropertyName(ReadOnlySpan<byte> utf8QuotedPropertyName)
    {
        var span = GetSpan(utf8QuotedPropertyName.Length + 2);
        var written = 0;

        if (NeedsSeparator)
        {
            span[written++] = JsonConstants.Comma;
        }

        utf8QuotedPropertyName.CopyTo(span[written..]);
        written += utf8QuotedPropertyName.Length;
        span[written++] = JsonConstants.Colon;
        Advance(written);
        NeedsSeparator = false;
    }

    /// <summary>
    /// Writes a raw JSON value.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteRawValue(ReadOnlySpan<byte> utf8Value)
    {
        var span = GetSpan(utf8Value.Length + 1);
        var written = 0;

        if (NeedsSeparator)
        {
            span[written++] = JsonConstants.Comma;
        }

        utf8Value.CopyTo(span[written..]);
        Advance(written + utf8Value.Length);
        NeedsSeparator = true;
    }

    /// <summary>
    /// Writes the raw JSON value held by the first <paramref name="length"/> bytes of
    /// <paramref name="buffer"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteRawValue(ReadOnlySpan<byte> buffer, int length)
    {
        Debug.Assert((uint)length <= (uint)buffer.Length);

        if (length > BlockSize || buffer.Length < BlockSize)
        {
            WriteRawValue(buffer[..length]);
            return;
        }

        WriteBlock(ref MemoryMarshal.GetReference(buffer), length);
        NeedsSeparator = true;
    }

    /// <summary>
    /// Writes the raw JSON value of <paramref name="length"/> bytes at <paramref name="value"/>.
    /// The complete blocks covering the value must be readable.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteRawValueBlocks(ref byte value, int length)
    {
        // A value whose complete blocks do not fit is written with its real length, so that the
        // buffer writer is never asked for more room than the value needs.
        if (Available < GetBlockLength(length) + 1)
        {
            WriteRawValue(MemoryMarshal.CreateReadOnlySpan(ref value, length));
            return;
        }

        ref var destination = ref _next;
        var separator = _separatorSkip ^ 1;

        // The value overwrites the comma when no separator is needed, and the next token
        // overwrites any uncommitted bytes in the last block.
        destination = JsonConstants.Comma;
        destination = ref Unsafe.Add(ref destination, separator);
        CopyBlocks(ref value, ref destination, length);
        _next = ref Unsafe.Add(ref destination, (uint)length);
        NeedsSeparator = true;
    }

    /// <summary>
    /// Writes an already escaped string value. Quotes are added when the value
    /// does not start with one.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteStringValue(ReadOnlySpan<byte> utf8Value)
    {
        if (!utf8Value.IsEmpty && utf8Value[0] == JsonConstants.Quote)
        {
            WriteRawValue(utf8Value);
            return;
        }

        WriteUnquotedStringValue(utf8Value);
    }

    /// <summary>
    /// Writes the already escaped string value held by the first <paramref name="length"/>
    /// bytes of <paramref name="buffer"/>. Quotes are added when the value does not start
    /// with one.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteStringValue(ReadOnlySpan<byte> buffer, int length)
    {
        Debug.Assert((uint)length <= (uint)buffer.Length);

        if (length > 0 && buffer[0] == JsonConstants.Quote)
        {
            WriteRawValue(buffer, length);
            return;
        }

        WriteUnquotedStringValue(buffer[..length]);
    }

    private void WriteUnquotedStringValue(ReadOnlySpan<byte> utf8Value)
    {
        var span = GetSpan(utf8Value.Length + 3);
        var written = 0;

        if (NeedsSeparator)
        {
            span[written++] = JsonConstants.Comma;
        }

        span[written++] = JsonConstants.Quote;
        utf8Value.CopyTo(span[written..]);
        written += utf8Value.Length;
        span[written++] = JsonConstants.Quote;
        Advance(written);
        NeedsSeparator = true;
    }

    /// <summary>
    /// Begins a raw value that is written in several parts.
    /// </summary>
    public void WriteRawValueStart()
    {
        if (NeedsSeparator)
        {
            var span = GetSpan(1);
            span[0] = JsonConstants.Comma;
            Advance(1);
        }
    }

    /// <summary>
    /// Writes the next part of a raw value started with <see cref="WriteRawValueStart"/>.
    /// </summary>
    public void WriteRawValuePart(ReadOnlySpan<byte> utf8Json)
    {
        var span = GetSpan(utf8Json.Length);
        utf8Json.CopyTo(span);
        Advance(utf8Json.Length);
    }

    /// <summary>
    /// Completes a raw value started with <see cref="WriteRawValueStart"/>.
    /// </summary>
    public void WriteRawValueEnd() => NeedsSeparator = true;

    /// <summary>
    /// Commits the written bytes to the buffer writer.
    /// </summary>
    public void Flush()
    {
        Commit();

        _start = ref Unsafe.NullRef<byte>();
        _next = ref Unsafe.NullRef<byte>();
        _end = ref Unsafe.NullRef<byte>();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void WriteStart(byte token)
    {
        if (_depth >= _maxDepth)
        {
            ThrowMaxDepthExceeded();
        }

        if (Available < 2)
        {
            Grow(2);
        }

        ref var destination = ref _next;
        var separator = _separatorSkip ^ 1;

        // The token overwrites the comma when no separator is needed.
        destination = JsonConstants.Comma;
        Unsafe.Add(ref destination, separator) = token;
        _next = ref Unsafe.Add(ref destination, separator + 1);
        _depth++;
        NeedsSeparator = false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void WriteEnd(byte token)
    {
        if (Available < 1)
        {
            Grow(1);
        }

        ref var destination = ref _next;
        destination = token;
        _next = ref Unsafe.Add(ref destination, 1);
        NeedsSeparator = true;

        if (_depth != 0)
        {
            _depth--;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowMaxDepthExceeded()
        => ThrowHelper.ThrowInvalidOperationException_MaxDepthExceeded();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private Span<byte> GetSpan(int size)
    {
        if (Available < size)
        {
            Grow(size);
        }

        return MemoryMarshal.CreateSpan(ref _next, Available);
    }

    /// <summary>
    /// Writes the separator if one is needed, followed by the first <paramref name="length"/>
    /// bytes of the <see cref="BlockSize"/> readable bytes at <paramref name="source"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void WriteBlock(ref byte source, int length)
    {
        Debug.Assert((uint)length <= BlockSize);

        if (Available < BlockSize + 1)
        {
            Grow(BlockSize + 1);
        }

        ref var destination = ref _next;
        var separator = _separatorSkip ^ 1;

        // The block overwrites the comma when no separator is needed, and the bytes it writes
        // past the token stay uncommitted until the next write overwrites them.
        destination = JsonConstants.Comma;
        destination = ref Unsafe.Add(ref destination, separator);
        Vector128.LoadUnsafe(ref source).StoreUnsafe(ref destination);
        Vector128.LoadUnsafe(ref source, 16).StoreUnsafe(ref destination, 16);
        _next = ref Unsafe.Add(ref destination, length);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void CopyBlock(ref byte source, ref byte destination)
    {
        Vector128.LoadUnsafe(ref source).StoreUnsafe(ref destination);
        Vector128.LoadUnsafe(ref source, 16).StoreUnsafe(ref destination, 16);
    }

    /// <summary>
    /// Copies the complete blocks covering the first <paramref name="length"/> bytes at
    /// <paramref name="source"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void CopyBlocks(ref byte source, ref byte destination, int length)
    {
        nuint offset = 0;
        do
        {
            Vector128.LoadUnsafe(ref source, offset).StoreUnsafe(ref destination, offset);
            Vector128.LoadUnsafe(ref source, offset + 16).StoreUnsafe(ref destination, offset + 16);
            offset += BlockSize;
        }
        while (offset < (uint)length);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Advance(int count)
    {
        _next = ref Unsafe.Add(ref _next, count);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void Grow(int size)
    {
        Commit();

        var span = _output.GetSpan(Math.Max(size, MinimumSpanSize));
        _start = ref MemoryMarshal.GetReference(span);
        _next = ref _start;
        _end = ref Unsafe.Add(ref _start, span.Length);
        _spanGeneration++;
    }

    private readonly void Commit()
    {
        var written = Written;

        if (written > 0)
        {
            _output.Advance(written);
        }
    }
}
