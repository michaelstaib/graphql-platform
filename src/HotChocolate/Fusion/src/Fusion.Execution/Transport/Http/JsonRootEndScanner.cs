using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace HotChocolate.Fusion.Transport.Http;

/// <summary>
/// Finds the end of the root object or array of a UTF-8 JSON document that arrives in several reads.
/// </summary>
internal struct JsonRootEndScanner
{
    private const int BlockSize = 64;
    private const int SmallBlockSize = 16;
    private const ulong OddBits = 0xAAAAAAAAAAAAAAAA;
    private const uint OddBits16 = 0xAAAAu;

    private int _depth;
    private bool _inString;
    private bool _escaped;
    private bool _completed;

    private static ReadOnlySpan<byte> WhitespaceBytes => " \t\r\n"u8;

    /// <summary>
    /// Scans the next bytes of the document and returns the index just past the end of the root
    /// object or array, or <c>-1</c> when the root has not ended within <paramref name="span"/>.
    /// After it reported an end, or after a closing bracket without a matching opening bracket,
    /// it returns <c>-1</c> for every further call.
    /// </summary>
    public int Scan(ReadOnlySpan<byte> span)
    {
        if (_completed)
        {
            return -1;
        }

        var i = 0;

        if (Vector128.IsHardwareAccelerated)
        {
            if (span.Length >= BlockSize)
            {
                var end = Vector256.IsHardwareAccelerated
                    ? ScanBlocks256(span, out i)
                    : ScanBlocks128(span, out i);

                if (_completed)
                {
                    return end;
                }
            }

            if (span.Length - i >= SmallBlockSize)
            {
                var end = ScanBlocks16(span, i, out i);

                if (_completed)
                {
                    return end;
                }
            }
        }

        return ScanScalar(span, i);
    }

    /// <summary>
    /// Returns <c>true</c> when <paramref name="span"/> contains only JSON whitespace.
    /// </summary>
    public static bool IsWhitespace(ReadOnlySpan<byte> span)
        => span.IndexOfAnyExcept(WhitespaceBytes) < 0;

    private int ScanBlocks128(ReadOnlySpan<byte> span, out int scanned)
    {
        ref var start = ref MemoryMarshal.GetReference(span);
        var lastBlock = span.Length - BlockSize;
        var depth = _depth;
        var inString = _inString ? ulong.MaxValue : 0UL;
        var nextIsEscaped = _escaped ? 1UL : 0UL;
        var i = 0;

        var vQuote = Vector128.Create((byte)'"');
        var vBackslash = Vector128.Create((byte)'\\');
        var vLower = Vector128.Create((byte)0x20);
        var vOpen = Vector128.Create((byte)'{');
        var vClose = Vector128.Create((byte)'}');

        for (; i <= lastBlock; i += BlockSize)
        {
            ref var block = ref Unsafe.Add(ref start, i);
            var v0 = Vector128.LoadUnsafe(ref block);
            var v1 = Vector128.LoadUnsafe(ref block, 16);
            var v2 = Vector128.LoadUnsafe(ref block, 32);
            var v3 = Vector128.LoadUnsafe(ref block, 48);

            var anyBackslash = Vector128.Equals(v0, vBackslash)
                | Vector128.Equals(v1, vBackslash)
                | Vector128.Equals(v2, vBackslash)
                | Vector128.Equals(v3, vBackslash);

            var quotes = CombineMasks128(
                Vector128.Equals(v0, vQuote),
                Vector128.Equals(v1, vQuote),
                Vector128.Equals(v2, vQuote),
                Vector128.Equals(v3, vQuote));

            if (anyBackslash == Vector128<byte>.Zero)
            {
                if ((quotes | ~inString) == 0)
                {
                    nextIsEscaped = 0;

                    while (i + BlockSize <= lastBlock
                        && IsStringContent128(ref Unsafe.Add(ref start, i + BlockSize), vQuote))
                    {
                        i += BlockSize;
                    }

                    continue;
                }

                quotes &= ~nextIsEscaped;
                nextIsEscaped = 0;
            }
            else
            {
                var backslashes = CombineMasks128(
                    Vector128.Equals(v0, vBackslash),
                    Vector128.Equals(v1, vBackslash),
                    Vector128.Equals(v2, vBackslash),
                    Vector128.Equals(v3, vBackslash));

                if ((quotes | (backslashes >> 63) | ~inString) == 0)
                {
                    nextIsEscaped = 0;
                    continue;
                }

                var potentialEscape = backslashes & ~nextIsEscaped;
                var escapeAndTerminalCode = (((potentialEscape << 1) | OddBits) - potentialEscape) ^ OddBits;
                quotes &= ~(escapeAndTerminalCode ^ (backslashes | nextIsEscaped));
                nextIsEscaped = (escapeAndTerminalCode & backslashes) >> 63;
            }

            var inStringBits = PrefixXor(quotes) ^ inString;
            inString = (ulong)((long)inStringBits >> 63);
            var notInString = ~inStringBits;

            v0 |= vLower;
            v1 |= vLower;
            v2 |= vLower;
            v3 |= vLower;

            var opens = CombineMasks128(
                Vector128.Equals(v0, vOpen),
                Vector128.Equals(v1, vOpen),
                Vector128.Equals(v2, vOpen),
                Vector128.Equals(v3, vOpen)) & notInString;

            var closes = CombineMasks128(
                Vector128.Equals(v0, vClose),
                Vector128.Equals(v1, vClose),
                Vector128.Equals(v2, vClose),
                Vector128.Equals(v3, vClose)) & notInString;

            if (closes == 0)
            {
                depth += BitOperations.PopCount(opens);
                continue;
            }

            var closeCount = BitOperations.PopCount(closes);

            if (depth > closeCount)
            {
                depth += BitOperations.PopCount(opens) - closeCount;
                continue;
            }

            // Applies the brackets of a block in which the root can end one at a time.
            var structural = opens | closes;

            while (structural != 0)
            {
                var index = BitOperations.TrailingZeroCount(structural);

                if ((closes & (1UL << index)) == 0)
                {
                    depth++;
                }
                else if (--depth <= 0)
                {
                    _depth = depth;
                    _completed = true;
                    scanned = i;
                    return depth == 0 ? i + index + 1 : -1;
                }

                structural &= structural - 1;
            }
        }

        _depth = depth;
        _inString = inString != 0;
        _escaped = nextIsEscaped != 0;
        scanned = i;
        return -1;
    }

    private int ScanBlocks256(ReadOnlySpan<byte> span, out int scanned)
    {
        ref var start = ref MemoryMarshal.GetReference(span);
        var lastBlock = span.Length - BlockSize;
        var depth = _depth;
        var inString = _inString ? ulong.MaxValue : 0UL;
        var nextIsEscaped = _escaped ? 1UL : 0UL;
        var i = 0;

        var vQuote = Vector256.Create((byte)'"');
        var vBackslash = Vector256.Create((byte)'\\');
        var vLower = Vector256.Create((byte)0x20);
        var vOpen = Vector256.Create((byte)'{');
        var vClose = Vector256.Create((byte)'}');

        for (; i <= lastBlock; i += BlockSize)
        {
            ref var block = ref Unsafe.Add(ref start, i);
            var v0 = Vector256.LoadUnsafe(ref block);
            var v1 = Vector256.LoadUnsafe(ref block, 32);

            var anyBackslash = Vector256.Equals(v0, vBackslash) | Vector256.Equals(v1, vBackslash);
            var quotes = CombineMasks256(
                Vector256.Equals(v0, vQuote),
                Vector256.Equals(v1, vQuote));

            if (anyBackslash == Vector256<byte>.Zero)
            {
                if ((quotes | ~inString) == 0)
                {
                    nextIsEscaped = 0;

                    while (i + BlockSize <= lastBlock
                        && IsStringContent256(ref Unsafe.Add(ref start, i + BlockSize), vQuote))
                    {
                        i += BlockSize;
                    }

                    continue;
                }

                quotes &= ~nextIsEscaped;
                nextIsEscaped = 0;
            }
            else
            {
                var backslashes = CombineMasks256(
                    Vector256.Equals(v0, vBackslash),
                    Vector256.Equals(v1, vBackslash));

                if ((quotes | (backslashes >> 63) | ~inString) == 0)
                {
                    nextIsEscaped = 0;
                    continue;
                }

                var potentialEscape = backslashes & ~nextIsEscaped;
                var escapeAndTerminalCode = (((potentialEscape << 1) | OddBits) - potentialEscape) ^ OddBits;
                quotes &= ~(escapeAndTerminalCode ^ (backslashes | nextIsEscaped));
                nextIsEscaped = (escapeAndTerminalCode & backslashes) >> 63;
            }

            var inStringBits = PrefixXor(quotes) ^ inString;
            inString = (ulong)((long)inStringBits >> 63);
            var notInString = ~inStringBits;

            v0 |= vLower;
            v1 |= vLower;

            var opens = CombineMasks256(
                Vector256.Equals(v0, vOpen),
                Vector256.Equals(v1, vOpen)) & notInString;

            var closes = CombineMasks256(
                Vector256.Equals(v0, vClose),
                Vector256.Equals(v1, vClose)) & notInString;

            if (closes == 0)
            {
                depth += BitOperations.PopCount(opens);
                continue;
            }

            var closeCount = BitOperations.PopCount(closes);

            if (depth > closeCount)
            {
                depth += BitOperations.PopCount(opens) - closeCount;
                continue;
            }

            var structural = opens | closes;

            while (structural != 0)
            {
                var index = BitOperations.TrailingZeroCount(structural);

                if ((closes & (1UL << index)) == 0)
                {
                    depth++;
                }
                else if (--depth <= 0)
                {
                    _depth = depth;
                    _completed = true;
                    scanned = i;
                    return depth == 0 ? i + index + 1 : -1;
                }

                structural &= structural - 1;
            }
        }

        _depth = depth;
        _inString = inString != 0;
        _escaped = nextIsEscaped != 0;
        scanned = i;
        return -1;
    }

    private int ScanBlocks16(ReadOnlySpan<byte> span, int i, out int scanned)
    {
        ref var start = ref MemoryMarshal.GetReference(span);
        var lastBlock = span.Length - SmallBlockSize;
        var depth = _depth;
        var inString = _inString ? 0xFFFFu : 0u;
        var nextIsEscaped = _escaped ? 1u : 0u;

        var vQuote = Vector128.Create((byte)'"');
        var vBackslash = Vector128.Create((byte)'\\');
        var vLower = Vector128.Create((byte)0x20);
        var vOpen = Vector128.Create((byte)'{');
        var vClose = Vector128.Create((byte)'}');

        for (; i <= lastBlock; i += SmallBlockSize)
        {
            var v = Vector128.LoadUnsafe(ref Unsafe.Add(ref start, i));
            var quotes = Vector128.Equals(v, vQuote).ExtractMostSignificantBits();
            var backslashes = Vector128.Equals(v, vBackslash).ExtractMostSignificantBits();

            if (backslashes == 0)
            {
                quotes &= ~nextIsEscaped;
                nextIsEscaped = 0;
            }
            else
            {
                var potentialEscape = backslashes & ~nextIsEscaped;
                var escapeAndTerminalCode = (((potentialEscape << 1) | OddBits16) - potentialEscape) ^ OddBits16;
                quotes &= ~(escapeAndTerminalCode ^ (backslashes | nextIsEscaped)) & 0xFFFFu;
                nextIsEscaped = (escapeAndTerminalCode & backslashes) >> 15;
            }

            var inStringBits = (PrefixXor16(quotes) ^ inString) & 0xFFFFu;
            inString = (inStringBits & 0x8000u) != 0 ? 0xFFFFu : 0u;
            var notInString = ~inStringBits;

            var lowered = v | vLower;
            var opens = Vector128.Equals(lowered, vOpen).ExtractMostSignificantBits() & notInString;
            var closes = Vector128.Equals(lowered, vClose).ExtractMostSignificantBits() & notInString;

            if (closes == 0)
            {
                depth += BitOperations.PopCount(opens);
                continue;
            }

            var closeCount = BitOperations.PopCount(closes);

            if (depth > closeCount)
            {
                depth += BitOperations.PopCount(opens) - closeCount;
                continue;
            }

            var structural = opens | closes;

            while (structural != 0)
            {
                var index = BitOperations.TrailingZeroCount(structural);

                if ((closes & (1u << index)) == 0)
                {
                    depth++;
                }
                else if (--depth <= 0)
                {
                    _depth = depth;
                    _completed = true;
                    scanned = i;
                    return depth == 0 ? i + index + 1 : -1;
                }

                structural &= structural - 1;
            }
        }

        _depth = depth;
        _inString = inString != 0;
        _escaped = nextIsEscaped != 0;
        scanned = i;
        return -1;
    }

    private int ScanScalar(ReadOnlySpan<byte> span, int i)
    {
        ref var start = ref MemoryMarshal.GetReference(span);
        var length = span.Length;
        var depth = _depth;
        var inString = _inString;
        var escaped = _escaped;

        for (; i < length; i++)
        {
            var b = Unsafe.Add(ref start, i);

            if (inString)
            {
                if (escaped)
                {
                    escaped = false;
                }
                else if (b == (byte)'\\')
                {
                    escaped = true;
                }
                else if (b == (byte)'"')
                {
                    inString = false;
                }
            }
            else if (b == (byte)'"')
            {
                inString = true;
            }
            else if ((b | 0x20) == (byte)'{')
            {
                depth++;
            }
            else if ((b | 0x20) == (byte)'}')
            {
                if (--depth <= 0)
                {
                    _depth = depth;
                    _inString = false;
                    _escaped = false;
                    _completed = true;
                    return depth == 0 ? i + 1 : -1;
                }
            }
        }

        _depth = depth;
        _inString = inString;
        _escaped = escaped;
        return -1;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong CombineMasks128(
        Vector128<byte> m0,
        Vector128<byte> m1,
        Vector128<byte> m2,
        Vector128<byte> m3)
    {
        var lo = m0.ExtractMostSignificantBits() | (m1.ExtractMostSignificantBits() << 16);
        var hi = m2.ExtractMostSignificantBits() | (m3.ExtractMostSignificantBits() << 16);
        return lo | ((ulong)hi << 32);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong CombineMasks256(Vector256<byte> m0, Vector256<byte> m1)
        => m0.ExtractMostSignificantBits() | ((ulong)m1.ExtractMostSignificantBits() << 32);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsStringContent128(ref byte block, Vector128<byte> quote)
    {
        if (Unsafe.Add(ref block, BlockSize - 1) == (byte)'\\')
        {
            return false;
        }

        var v0 = Vector128.LoadUnsafe(ref block);
        var v1 = Vector128.LoadUnsafe(ref block, 16);
        var v2 = Vector128.LoadUnsafe(ref block, 32);
        var v3 = Vector128.LoadUnsafe(ref block, 48);

        return (Vector128.Equals(v0, quote)
            | Vector128.Equals(v1, quote)
            | Vector128.Equals(v2, quote)
            | Vector128.Equals(v3, quote)) == Vector128<byte>.Zero;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsStringContent256(ref byte block, Vector256<byte> quote)
    {
        if (Unsafe.Add(ref block, BlockSize - 1) == (byte)'\\')
        {
            return false;
        }

        var v0 = Vector256.LoadUnsafe(ref block);
        var v1 = Vector256.LoadUnsafe(ref block, 32);

        return (Vector256.Equals(v0, quote) | Vector256.Equals(v1, quote)) == Vector256<byte>.Zero;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong PrefixXor(ulong bits)
    {
        if (Pclmulqdq.IsSupported)
        {
            return Pclmulqdq.CarrylessMultiply(
                Vector128.CreateScalarUnsafe(bits),
                Vector128.Create(ulong.MaxValue, 0UL),
                0x00).ToScalar();
        }

        bits ^= bits << 1;
        bits ^= bits << 2;
        bits ^= bits << 4;
        bits ^= bits << 8;
        bits ^= bits << 16;
        bits ^= bits << 32;
        return bits;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint PrefixXor16(uint bits)
    {
        bits ^= bits << 1;
        bits ^= bits << 2;
        bits ^= bits << 4;
        bits ^= bits << 8;
        return bits & 0xFFFFu;
    }
}
