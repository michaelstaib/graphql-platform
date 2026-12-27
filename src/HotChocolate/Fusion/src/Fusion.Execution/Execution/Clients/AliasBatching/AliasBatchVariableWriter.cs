using System.Buffers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using HotChocolate.Fusion.Transport.Http;
using HotChocolate.Language;
using HotChocolate.Text.Json;

namespace HotChocolate.Fusion.Execution.Clients.AliasBatching;

/// <summary>
/// Writes the <c>variables</c> object of a batched request. A shared variable keeps its name and
/// is written once; every other variable is written under the prefixed name of its item.
/// </summary>
internal static class AliasBatchVariableWriter
{
    private const int StackBufferLength = 256;
    private const int StackSharedFlagLimit = 32;

    /// <summary>
    /// Writes the merged variable values of <paramref name="items"/>.
    /// </summary>
    /// <param name="writer">The writer that receives the variables object.</param>
    /// <param name="items">The items of the batched request.</param>
    /// <param name="sharedVariables">The variable definitions that the items share.</param>
    public static void Write(
        JsonWriter writer,
        ReadOnlySpan<AliasBatchItem> items,
        List<Utf8VariableDefinitionNode> sharedVariables)
    {
        var sharedCount = sharedVariables.Count;
        var sharedWritten = sharedCount == 0
            ? []
            : sharedCount <= StackSharedFlagLimit
                ? stackalloc bool[sharedCount]
                : new bool[sharedCount];

        Span<byte> prefixedNameStackBuffer = stackalloc byte[StackBufferLength];
        var prefixedNameBuffer = new ScratchBuffer(prefixedNameStackBuffer);

        writer.WriteStartObject();

        try
        {
            for (var i = 0; i < items.Length; i++)
            {
                var values = items[i].Variables.Values;

                if (values.IsEmpty)
                {
                    continue;
                }

                var sequence = values.AsSequence();

                if (sequence.IsSingleSegment
                    && TryWriteSimpleSingleSegmentItem(
                        writer,
                        i,
                        sequence.FirstSpan,
                        sharedVariables,
                        sharedWritten,
                        ref prefixedNameBuffer))
                {
                    continue;
                }

                WriteItem(writer, i, sequence, sharedVariables, sharedWritten, ref prefixedNameBuffer);
            }
        }
        finally
        {
            prefixedNameBuffer.Dispose();
        }

        writer.WriteEndObject();
    }

    /// <summary>
    /// Fast path for a minimized or whitespace-formatted single-segment JSON object that copies
    /// nested objects and arrays and the escape sequences of strings without validating them. Falls
    /// back to <see cref="Utf8JsonReader"/> without having written partial output when a property
    /// name has an escape sequence or the data ends early.
    /// </summary>
    private static bool TryWriteSimpleSingleSegmentItem(
        JsonWriter writer,
        int index,
        ReadOnlySpan<byte> data,
        List<Utf8VariableDefinitionNode> sharedVariables,
        Span<bool> sharedWritten,
        ref ScratchBuffer prefixedNameBuffer)
    {
        var pos = SkipWs(data, 0);

        if (pos >= data.Length || data[pos] != (byte)'{')
        {
            return false;
        }

        pos = SkipWs(data, pos + 1);

        if (pos >= data.Length)
        {
            return false;
        }

        if (data[pos] == (byte)'}')
        {
            return true;
        }

        // First scan all properties so we never emit partial output before falling back.
        var scanPos = pos;

        while (true)
        {
            if (scanPos >= data.Length || data[scanPos] != (byte)'"')
            {
                return false;
            }

            scanPos++;

            while (scanPos < data.Length)
            {
                var b = data[scanPos];

                if (b == (byte)'"')
                {
                    break;
                }

                if (b == (byte)'\\' || b < (byte)' ')
                {
                    return false;
                }

                scanPos++;
            }

            if (scanPos >= data.Length)
            {
                return false;
            }

            scanPos = SkipWs(data, scanPos + 1);

            if (scanPos >= data.Length || data[scanPos] != (byte)':')
            {
                return false;
            }

            scanPos = SkipWs(data, scanPos + 1);

            if (!TryScanValue(data, ref scanPos))
            {
                return false;
            }

            scanPos = SkipWs(data, scanPos);

            if (scanPos >= data.Length)
            {
                return false;
            }

            if (data[scanPos] == (byte)',')
            {
                scanPos = SkipWs(data, scanPos + 1);
                continue;
            }

            if (data[scanPos] != (byte)'}')
            {
                return false;
            }

            break;
        }

        // Now emit all properties directly without Utf8JsonReader overhead.
        var hasShared = sharedVariables.Count > 0;

        while (true)
        {
            pos++; // skip opening '"'
            var nameStart = pos;

            while (data[pos] != (byte)'"')
            {
                pos++;
            }

            var name = data[nameStart..pos];
            pos = SkipWs(data, pos + 1);
            pos = SkipWs(data, pos + 1); // skip ':'

            var valueStart = pos;
            TryScanValue(data, ref pos);
            var value = data[valueStart..pos];

            if (hasShared)
            {
                var sharedIndex = IndexOfShared(sharedVariables, name);

                if (sharedIndex >= 0)
                {
                    if (!sharedWritten[sharedIndex])
                    {
                        sharedWritten[sharedIndex] = true;
                        writer.WritePropertyName(name);
                        writer.WriteRawValue(value);
                    }
                }
                else
                {
                    var buffer = prefixedNameBuffer.GetSpan(AliasBatchPrefixHelper.GetNameBufferLength(name.Length));
                    writer.WritePropertyName(AliasBatchPrefixHelper.ComposeName(buffer, index, name));
                    writer.WriteRawValue(value);
                }
            }
            else
            {
                var buffer = prefixedNameBuffer.GetSpan(AliasBatchPrefixHelper.GetNameBufferLength(name.Length));
                writer.WritePropertyName(AliasBatchPrefixHelper.ComposeName(buffer, index, name));
                writer.WriteRawValue(value);
            }

            pos = SkipWs(data, pos);

            if (data[pos] == (byte)',')
            {
                pos = SkipWs(data, pos + 1);
                continue;
            }

            return true;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int SkipWs(ReadOnlySpan<byte> data, int pos)
    {
        while ((uint)pos < (uint)data.Length
            && data[pos] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')
        {
            pos++;
        }

        return pos;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryScanValue(ReadOnlySpan<byte> data, ref int pos)
    {
        if (pos >= data.Length)
        {
            return false;
        }

        var first = data[pos];

        if (first == (byte)'"')
        {
            pos++;

            while (pos < data.Length)
            {
                var b = data[pos];

                if (b == (byte)'"')
                {
                    pos++;
                    return true;
                }

                if (b == (byte)'\\')
                {
                    pos += 2; // skip the escaped byte, which can be a quote
                    continue;
                }

                if (b < (byte)' ')
                {
                    return false;
                }

                pos++;
            }

            return false;
        }

        if (first == (byte)'-' || (uint)(first - (byte)'0') <= 9)
        {
            pos++;

            while (pos < data.Length)
            {
                var b = data[pos];

                if ((uint)(b - (byte)'0') <= 9
                    || b is (byte)'.' or (byte)'e' or (byte)'E' or (byte)'+' or (byte)'-')
                {
                    pos++;
                    continue;
                }

                break;
            }

            return true;
        }

        if (first == (byte)'t'
            && pos + 4 <= data.Length
            && data.Slice(pos, 4).SequenceEqual("true"u8))
        {
            pos += 4;
            return true;
        }

        if (first == (byte)'f'
            && pos + 5 <= data.Length
            && data.Slice(pos, 5).SequenceEqual("false"u8))
        {
            pos += 5;
            return true;
        }

        if (first == (byte)'n'
            && pos + 4 <= data.Length
            && data.Slice(pos, 4).SequenceEqual("null"u8))
        {
            pos += 4;
            return true;
        }

        if (first is (byte)'{' or (byte)'[')
        {
            var length = GetContainerLength(data[pos..]);

            if (length < 0)
            {
                return false;
            }

            pos += length;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Gets the length of the object or array at the start of <paramref name="data"/>, or a
    /// negative value when it does not end within <paramref name="data"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int GetContainerLength(ReadOnlySpan<byte> data)
    {
        var scanner = default(JsonRootEndScanner);
        return scanner.Scan(data);
    }

    private static void WriteItem(
        JsonWriter writer,
        int index,
        ReadOnlySequence<byte> values,
        List<Utf8VariableDefinitionNode> sharedVariables,
        Span<bool> sharedWritten,
        ref ScratchBuffer prefixedNameBuffer)
    {
        var reader = new Utf8JsonReader(values, isFinalBlock: true, state: default);

        if (!reader.Read() || reader.TokenType is not JsonTokenType.StartObject)
        {
            return;
        }

        // A gathered name is still read while the prefixed name is composed from it, so the two
        // buffers must stay separate.
        Span<byte> gatheredNameStackBuffer = stackalloc byte[StackBufferLength];
        var gatheredNameBuffer = new ScratchBuffer(gatheredNameStackBuffer);

        try
        {
            while (reader.Read() && reader.TokenType is JsonTokenType.PropertyName)
            {
                // A name that crosses a chunk boundary is gathered before it is compared and
                // written; the value it names never is.
                var name = reader.HasValueSequence
                    ? Gather(reader.ValueSequence, gatheredNameBuffer.GetSpan((int)reader.ValueSequence.Length))
                    : reader.ValueSpan;

                var sharedIndex = IndexOfShared(sharedVariables, name);

                reader.Read();
                var valueStart = reader.TokenStartIndex;
                reader.Skip();
                var value = values.Slice(valueStart, reader.BytesConsumed - valueStart);

                if (sharedIndex >= 0)
                {
                    if (sharedWritten[sharedIndex])
                    {
                        continue;
                    }

                    sharedWritten[sharedIndex] = true;
                    writer.WritePropertyName(name);
                }
                else
                {
                    var buffer = prefixedNameBuffer.GetSpan(AliasBatchPrefixHelper.GetNameBufferLength(name.Length));
                    writer.WritePropertyName(AliasBatchPrefixHelper.ComposeName(buffer, index, name));
                }

                WriteValue(writer, value);
            }
        }
        finally
        {
            gatheredNameBuffer.Dispose();
        }
    }

    /// <summary>
    /// Copies bytes that are stored in several chunks into one buffer.
    /// </summary>
    /// <param name="value">The bytes to gather.</param>
    /// <param name="destination">The buffer that receives them.</param>
    private static ReadOnlySpan<byte> Gather(ReadOnlySequence<byte> value, Span<byte> destination)
    {
        value.CopyTo(destination);
        return destination[..(int)value.Length];
    }

    /// <summary>
    /// Writes the value of one variable, chunk by chunk when it crosses a chunk boundary.
    /// </summary>
    private static void WriteValue(JsonWriter writer, ReadOnlySequence<byte> value)
    {
        if (value.IsSingleSegment)
        {
            writer.WriteRawValue(value.FirstSpan);
            return;
        }

        var isFirst = true;

        foreach (var segment in value)
        {
            if (isFirst)
            {
                isFirst = false;
                writer.WriteRawValueStart(segment.Span);
                continue;
            }

            writer.WriteRawValueContinuation(segment.Span);
        }

        writer.WriteRawValueEnd();
    }

    private static int IndexOfShared(
        List<Utf8VariableDefinitionNode> sharedVariables,
        ReadOnlySpan<byte> name)
    {
        for (var i = 0; i < sharedVariables.Count; i++)
        {
            if (sharedVariables[i].Utf8Name.SequenceEqual(name))
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>
    /// Hands out spans of a requested length, backed by the caller's stack buffer while the
    /// length fits into it and by a pooled array beyond it.
    /// </summary>
    private ref struct ScratchBuffer(Span<byte> stackBuffer)
    {
        private readonly Span<byte> _stackBuffer = stackBuffer;
        private byte[]? _rented;

        public Span<byte> GetSpan(int length)
        {
            if (length <= _stackBuffer.Length)
            {
                return _stackBuffer[..length];
            }

            if (_rented is not null && _rented.Length < length)
            {
                ArrayPool<byte>.Shared.Return(_rented);
                _rented = null;
            }

            return (_rented ??= ArrayPool<byte>.Shared.Rent(length)).AsSpan(0, length);
        }

        public void Dispose()
        {
            if (_rented is not null)
            {
                ArrayPool<byte>.Shared.Return(_rented);
                _rented = null;
            }
        }
    }
}
