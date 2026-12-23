using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using HotChocolate.Types;

namespace HotChocolate.Fusion.Text.Json;

public sealed partial class CompositeResultDocument
{
    /// <summary>
    /// Appends the cursors of the non-null values of the field <paramref name="fieldName"/> of the
    /// objects in <paramref name="objects"/>, from <paramref name="start"/> on, to <paramref name="values"/>.
    /// A list value adds the cursors of its non-null elements, with nested lists flattened.
    /// </summary>
    /// <returns>
    /// The index of the first object that has no selection set or whose field holds a leaf value,
    /// or the length of <paramref name="objects"/> if every object was handled.
    /// </returns>
    internal int AppendFieldValues(
        ReadOnlySpan<int> objects,
        int start,
        string fieldName,
        ref PropertyLookupMemo memo,
        ref int[] values,
        ref int count)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);

        for (var i = start; i < objects.Length; i++)
        {
            var cursor = new Cursor(objects[i]);
            var row = _metaDb.GetValue(ref cursor);

            if (row.TokenType is not ElementTokenType.StartObject
                || row.OperationReferenceType is not OperationReferenceType.SelectionSet)
            {
                return i;
            }

            // Only one row means it was EndObject.
            if (row.NumberOfRows == 1)
            {
                continue;
            }

            var selectionSetId = row.OperationReferenceId;

            if (!memo.Valid || memo.LastSelectionSetId != selectionSetId)
            {
                UpdatePropertyLookupMemo(selectionSetId, fieldName, ref memo);
            }

            if (!memo.Hit)
            {
                continue;
            }

            var valueCursor = cursor + (memo.PropertyRowIndex + 1);
            var rawRow = _metaDb.Get(valueCursor);
            var tokenType = rawRow.TokenType;

            if (tokenType is ElementTokenType.None or ElementTokenType.Null)
            {
                continue;
            }

            if (tokenType is ElementTokenType.Reference)
            {
                if (memo.IsObjectField)
                {
                    AppendCursor(ref values, ref count, valueCursor.Value);
                    continue;
                }

                var valueStart = new Cursor(rawRow.Location);
                var valueRow = _metaDb.GetValue(ref valueStart);

                if (valueRow.TokenType is ElementTokenType.StartArray)
                {
                    if (memo.IsFlatList)
                    {
                        AppendFlatListElements(valueStart, valueRow.NumberOfRows, ref values, ref count);
                    }
                    else
                    {
                        AppendListElements(valueStart, valueRow.NumberOfRows, ref values, ref count);
                    }

                    continue;
                }

                if (valueRow.TokenType is ElementTokenType.StartObject)
                {
                    AppendCursor(ref values, ref count, valueCursor.Value);
                    continue;
                }

                if (valueRow.TokenType is ElementTokenType.None or ElementTokenType.Null)
                {
                    continue;
                }

                return i;
            }

            if (tokenType is ElementTokenType.StartObject)
            {
                AppendCursor(ref values, ref count, valueCursor.Value);
                continue;
            }

            if (tokenType is ElementTokenType.StartArray)
            {
                if (memo.IsFlatList)
                {
                    AppendFlatListElements(valueCursor, rawRow.NumberOfRows, ref values, ref count);
                }
                else
                {
                    AppendListElements(valueCursor, rawRow.NumberOfRows, ref values, ref count);
                }

                continue;
            }

            return i;
        }

        return objects.Length;
    }

    private void UpdatePropertyLookupMemo(int selectionSetId, string fieldName, ref PropertyLookupMemo memo)
    {
        var selectionSet = _operation.GetSelectionSetById(selectionSetId);
        memo.LastSelectionSetId = selectionSetId;
        memo.Valid = true;

        if (selectionSet.TryGetSelection(fieldName, out var selection))
        {
            memo.PropertyRowIndex = ((selection.Id - selectionSet.Id - 1) * 2) + 1;
            memo.Hit = true;
            var unwrappedKind = selection.UnwrappedKind;
            memo.IsFlatList = unwrappedKind is TypeKind.List
                && selection.ListElementKind is not TypeKind.List;
            memo.IsObjectField = unwrappedKind
                is TypeKind.Object or TypeKind.Interface or TypeKind.Union;
            return;
        }

        memo.PropertyRowIndex = 0;
        memo.Hit = false;
        memo.IsFlatList = false;
        memo.IsObjectField = false;
    }

    private void AppendFlatListElements(Cursor list, int numberOfRows, ref int[] values, ref int count)
    {
        var elementCount = numberOfRows - 1;

        if (elementCount <= 0)
        {
            return;
        }

        var first = list + 1;
        ref var chunk = ref _metaDb.GetChunk(first.Chunk, out var chunkBytes);
        var firstByteOffset = first.ByteOffset;

        if ((long)elementCount * DbRow.Size <= chunkBytes - firstByteOffset)
        {
            var required = count + elementCount;

            if (required > values.Length)
            {
                GrowCursors(ref values, count, required);
            }

            ref var rowRef = ref Unsafe.Add(ref chunk, firstByteOffset);
            ref var dst = ref MemoryMarshal.GetArrayDataReference(values);
            var outCount = count;
            var cursorVal = first.Value;

            for (var i = 0; i < elementCount; i++)
            {
                var tokenType = DbRow.ReadTokenType(
                    Unsafe.ReadUnaligned<int>(ref Unsafe.Add(ref rowRef, DbRow.SourceAndTypeOffset)));

                if (tokenType is ElementTokenType.Reference
                    or ElementTokenType.StartObject
                    or (>= ElementTokenType.String and <= ElementTokenType.False))
                {
                    Unsafe.Add(ref dst, outCount++) = cursorVal;
                }

                rowRef = ref Unsafe.Add(ref rowRef, DbRow.Size);
                cursorVal++;
            }

            count = outCount;
            return;
        }

        AppendListElements(list, numberOfRows, ref values, ref count);
    }

    private void AppendListElements(Cursor list, int numberOfRows, ref int[] values, ref int count)
    {
        var end = list + numberOfRows;

        for (var cursor = list + 1; cursor < end; cursor++)
        {
            var element = cursor;
            var row = _metaDb.GetValue(ref element);
            var tokenType = row.TokenType;

            if (tokenType is ElementTokenType.StartArray)
            {
                AppendListElements(element, row.NumberOfRows, ref values, ref count);
            }
            else if (tokenType is ElementTokenType.StartObject
                or (>= ElementTokenType.String and <= ElementTokenType.False))
            {
                AppendCursor(ref values, ref count, cursor.Value);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AppendCursor(ref int[] values, ref int count, int cursor)
    {
        if (count == values.Length)
        {
            GrowCursors(ref values, count, count + 1);
        }

        values[count++] = cursor;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void GrowCursors(ref int[] values, int count, int minLength)
    {
        var targetLength = Math.Max(minLength, Math.Max(64, values.Length * 2));
        var grown = ArrayPool<int>.Shared.Rent(targetLength);
        values.AsSpan(0, count).CopyTo(grown);

        if (values.Length > 0)
        {
            ArrayPool<int>.Shared.Return(values);
        }

        values = grown;
    }
}
