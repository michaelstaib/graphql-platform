using System.Buffers;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Unicode;
using HotChocolate.Text.Json;

namespace HotChocolate.Fusion.Text.Json;

public sealed partial class CompositeResultDocument
{
    internal string? GetString(Cursor cursor, ElementTokenType expectedType)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);

        var row = _metaDb.Get(cursor);
        var tokenType = row.TokenType;

        if (tokenType == ElementTokenType.Null)
        {
            return null;
        }

        CheckExpectedType(expectedType, tokenType);

        var segment = ReadRawValue(row);

        if (tokenType is ElementTokenType.String)
        {
            segment = segment[1..^1];
        }

        return row.HasComplexChildren
            ? JsonReaderHelper.GetUnescapedString(segment)
            : JsonReaderHelper.TranscodeHelper(segment);
    }

    internal string GetRequiredString(Cursor cursor, ElementTokenType expectedType)
    {
        var value = GetString(cursor, expectedType);

        if (value is null)
        {
            throw new InvalidOperationException("The element value is null.");
        }

        return value;
    }

    internal string GetNameOfPropertyValue(Cursor valueCursor)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);

        var row = _metaDb.Get(valueCursor);
        Debug.Assert(row.OperationReferenceType is OperationReferenceType.Selection);

        return _operation.GetSelectionById(row.OperationReferenceId).ResponseName;
    }

    internal ReadOnlySpan<byte> GetPropertyNameRaw(Cursor valueCursor)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);

        var row = _metaDb.Get(valueCursor);
        Debug.Assert(row.OperationReferenceType is OperationReferenceType.Selection);

        return _operation.GetSelectionById(row.OperationReferenceId).Utf8ResponseName;
    }

    /// <summary>
    /// Gets a kind marker and the raw bytes of a non-null leaf value. Two leaf values with equal
    /// kind markers and equal raw bytes serialize to the same JSON.
    /// </summary>
    /// <returns>
    /// <c>false</c> if the value is null, a null marker, an object, a list or not yet set.
    /// </returns>
    internal bool TryGetLeafValueKey(Cursor cursor, out byte kind, out ReadOnlySpan<byte> value)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);

        var row = _metaDb.Get(cursor);

        if (!IsNonNullLeafValue(row))
        {
            kind = 0;
            value = default;
            return false;
        }

        var isSourceResult = (row.Flags & ElementFlags.SourceResult) == ElementFlags.SourceResult;
        kind = (byte)((byte)row.TokenType | (isSourceResult ? 0x80 : 0x00));
        value = ReadRawValue(row);
        return true;
    }

    /// <summary>
    /// Gets the number of raw bytes of a non-null leaf value.
    /// </summary>
    /// <returns>
    /// <c>false</c> if the value is null, a null marker, an object, a list or not yet set.
    /// </returns>
    internal bool TryGetLeafValueLength(Cursor cursor, out int length)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);

        var row = _metaDb.Get(cursor);

        if (!IsNonNullLeafValue(row))
        {
            length = 0;
            return false;
        }

        length = IsSourceStringOrNumber(row) ? row.SizeOrLength : ReadRawValue(row).Length;
        return true;
    }

    /// <summary>
    /// Copies the raw bytes of a non-null leaf value to the start of
    /// <paramref name="destination"/>, which must have room for them, and returns their number.
    /// </summary>
    internal int CopyLeafValue(Cursor cursor, Span<byte> destination)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);

        var row = _metaDb.Get(cursor);
        Debug.Assert(IsNonNullLeafValue(row));

        if (IsSourceStringOrNumber(row))
        {
            _sources[row.SourceDocumentId].CopyRawValueTo(
                row.Location,
                row.SizeOrLength,
                destination);
            return row.SizeOrLength;
        }

        var value = ReadRawValue(row);
        value.CopyTo(destination);
        return value.Length;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsSourceStringOrNumber(DbRow row)
        => row.TokenType is ElementTokenType.String or ElementTokenType.Number
            && (row.Flags & ElementFlags.SourceResult) == ElementFlags.SourceResult;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsNonNullLeafValue(DbRow row)
        => row.TokenType is ElementTokenType.String
                or ElementTokenType.Number
                or ElementTokenType.True
                or ElementTokenType.False
            && !row.IsNullMarker;

    internal string GetRawValueAsString(Cursor cursor)
    {
        var segment = GetRawValue(cursor, includeQuotes: true);
        return JsonReaderHelper.TranscodeHelper(segment);
    }

    internal ReadOnlySpan<byte> GetRawValue(Cursor cursor, bool includeQuotes)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);

        var row = _metaDb.Get(cursor);

        if (row.IsSimpleValue)
        {
            if (!includeQuotes && row.TokenType == ElementTokenType.String)
            {
                // Skip opening/closing quotes
                return ReadRawValue(row)[1..^1];
            }

            return ReadRawValue(row);
        }

        // TODO: this is more complex with the new design, we gonna tackle this later.
        // var endCursor = GetEndCursor(cursor, includeEndElement: false);
        // var start = row.Location;
        // var endRow = _metaDb.Get(endCursor);
        // return _utf8Json.Slice(start, endRow.Location - start + endRow.SizeOrLength);
        throw new NotImplementedException();
    }

    internal string GetPropertyRawValueAsString(Cursor valueCursor)
    {
        var segment = GetPropertyRawValue(valueCursor);
        return JsonReaderHelper.TranscodeHelper(segment);
    }

    private ReadOnlySpan<byte> GetPropertyRawValue(Cursor valueCursor)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);

        var row = _metaDb.Get(valueCursor);
        Debug.Assert(row.OperationReferenceType is OperationReferenceType.Selection);

        if (row.IsSimpleValue)
        {
            return ReadRawValue(row);
        }

        // var endCursor = GetEndCursor(valueCursor, includeEndElement: false);
        // var endRow = _metaDb.Get(endCursor);
        // return _utf8Json.Slice(start, end - start);
        throw new NotSupportedException("Properties are expected to be simple values.");
    }

    internal bool TextEquals(Cursor cursor, ReadOnlySpan<char> otherText, bool isPropertyName)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);

        byte[]? otherUtf8TextArray = null;

        var length = checked(otherText.Length * JsonConstants.MaxExpansionFactorWhileTranscoding);
        var otherUtf8Text = length <= JsonConstants.StackallocByteThreshold
            ? stackalloc byte[JsonConstants.StackallocByteThreshold]
            : (otherUtf8TextArray = ArrayPool<byte>.Shared.Rent(length));

        var status = Utf8.FromUtf16(
            otherText, otherUtf8Text, out var charsRead, out var written,
            replaceInvalidSequences: false, isFinalBlock: true);

        Debug.Assert(status is OperationStatus.Done or
            OperationStatus.DestinationTooSmall or
            OperationStatus.InvalidData);
        Debug.Assert(charsRead == otherText.Length || status is not OperationStatus.Done);

        bool result;
        if (status == OperationStatus.InvalidData)
        {
            result = false;
        }
        else
        {
            Debug.Assert(status == OperationStatus.Done);
            result = TextEquals(cursor, otherUtf8Text[..written], isPropertyName, shouldUnescape: true);
        }

        if (otherUtf8TextArray != null)
        {
            otherUtf8Text[..written].Clear();
            ArrayPool<byte>.Shared.Return(otherUtf8TextArray);
        }

        return result;
    }

    internal bool TextEquals(Cursor cursor, ReadOnlySpan<byte> otherUtf8Text, bool isPropertyName, bool shouldUnescape)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);

        var row = _metaDb.Get(cursor);

        if (isPropertyName)
        {
            Debug.Assert(row.OperationReferenceType is OperationReferenceType.Selection);
            var propertyName = _operation.GetSelectionById(row.OperationReferenceId).Utf8ResponseName;
            return propertyName.SequenceEqual(otherUtf8Text);
        }

        CheckExpectedType(ElementTokenType.String, row.TokenType);

        var segment = ReadRawValue(row)[1..^1];

        if (otherUtf8Text.Length > segment.Length || (!shouldUnescape && otherUtf8Text.Length != segment.Length))
        {
            return false;
        }

        if (row.HasComplexChildren && shouldUnescape)
        {
            if (otherUtf8Text.Length < segment.Length / JsonConstants.MaxExpansionFactorWhileEscaping)
            {
                return false;
            }

            var idx = segment.IndexOf(JsonConstants.BackSlash);
            Debug.Assert(idx != -1);

            if (!otherUtf8Text.StartsWith(segment[..idx]))
            {
                return false;
            }

            return JsonReaderHelper.UnescapeAndCompare(segment[idx..], otherUtf8Text[idx..]);
        }

        return segment.SequenceEqual(otherUtf8Text);
    }
}
