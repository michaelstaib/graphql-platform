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

        var rows = new MetaDb.RowReader(in _metaDb);

        for (var i = start; i < objects.Length; i++)
        {
            var cursor = new Cursor(objects[i]);
            ref var row = ref rows.GetValueRow(ref cursor);
            var selectionAndFlags = DbRow.ReadSelectionAndFlags(ref row);

            if (DbRow.ReadTokenType(ref row) is not ElementTokenType.StartObject
                || DbRow.ReadOperationReferenceType(selectionAndFlags) is not OperationReferenceType.SelectionSet)
            {
                return i;
            }

            // Only one row means it was EndObject.
            if (DbRow.ReadLocationOrRows(ref row) == 1)
            {
                continue;
            }

            var selectionSetId = DbRow.ReadOperationReferenceId(selectionAndFlags);
            var sameLayout = memo.Valid && memo.LastSelectionSetId == selectionSetId;

            if (!sameLayout)
            {
                UpdatePropertyLookupMemo(selectionSetId, fieldName, ref memo);
            }

            if (!memo.Hit)
            {
                continue;
            }

            var valueCursor = cursor;
            ref var valueRow = ref rows.GetRow(ref valueCursor, memo.PropertyRowIndex);
            var tokenType = DbRow.ReadTokenType(ref valueRow);

            if (memo.IsObjectField)
            {
                if (tokenType is ElementTokenType.Reference or ElementTokenType.StartObject)
                {
                    AppendCursor(ref values, ref count, valueCursor.Value);
                }
                else if (tokenType is not (ElementTokenType.None or ElementTokenType.Null))
                {
                    return i;
                }

                // The second object with one selection set starts a run of such objects.
                if (sameLayout && i + 1 < objects.Length)
                {
                    i += AppendObjectFieldValues(
                        objects[(i + 1)..],
                        selectionAndFlags,
                        memo.PropertyRowIndex,
                        values,
                        ref count);
                }

                continue;
            }

            var valueStart = valueCursor;

            if (tokenType is ElementTokenType.Reference)
            {
                valueStart = new Cursor(DbRow.ReadLocationOrRows(ref valueRow));
                valueRow = ref rows.GetValueRow(ref valueStart);
                tokenType = DbRow.ReadTokenType(ref valueRow);
            }

            if (tokenType is ElementTokenType.StartArray)
            {
                if (memo.IsFlatList)
                {
                    AppendFlatListElements(
                        valueStart,
                        ref valueRow,
                        rows.GetRemainingBytes(valueStart),
                        ref values,
                        ref count);
                }
                else
                {
                    AppendListElements(
                        valueStart,
                        DbRow.ReadLocationOrRows(ref valueRow),
                        ref values,
                        ref count);
                }
            }
            else if (tokenType is ElementTokenType.StartObject)
            {
                AppendCursor(ref values, ref count, valueCursor.Value);
            }
            else if (tokenType is not (ElementTokenType.None or ElementTokenType.Null))
            {
                return i;
            }
        }

        return objects.Length;
    }

    /// <summary>
    /// Appends the cursors of the non-null values of the object field at
    /// <paramref name="rowOffset"/> for the leading objects that have the selection set in
    /// <paramref name="selectionAndFlags"/>. It stops at an object with another selection set, at
    /// one whose field lies in another chunk and when <paramref name="values"/> is full.
    /// </summary>
    /// <returns>
    /// The number of objects that were handled.
    /// </returns>
    private int AppendObjectFieldValues(
        ReadOnlySpan<int> objects,
        int selectionAndFlags,
        int rowOffset,
        int[] values,
        ref int count)
    {
        const int referenceMask = (1 << DbRow.FlagsShift) - 1;
        var selectionSet = selectionAndFlags & referenceMask;
        var byteOffset = rowOffset * DbRow.Size;
        var rows = new MetaDb.RowReader(in _metaDb);
        var written = count;
        var i = 0;

        for (; i < objects.Length; i++)
        {
            var cursor = new Cursor(objects[i]);
            ref var row = ref rows.GetValueRow(ref cursor);

            if (DbRow.ReadTokenType(ref row) is not ElementTokenType.StartObject
                || (DbRow.ReadSelectionAndFlags(ref row) & referenceMask) != selectionSet
                || byteOffset + DbRow.Size > rows.GetRemainingBytes(cursor))
            {
                break;
            }

            var tokenType = DbRow.ReadTokenType(ref Unsafe.Add(ref row, byteOffset));

            if (tokenType is ElementTokenType.Reference or ElementTokenType.StartObject)
            {
                if ((uint)written >= (uint)values.Length)
                {
                    break;
                }

                values[written++] = cursor.Value + rowOffset;
            }
            else if (tokenType is not (ElementTokenType.None or ElementTokenType.Null))
            {
                break;
            }
        }

        count = written;
        return i;
    }

    private void UpdatePropertyLookupMemo(int selectionSetId, string fieldName, ref PropertyLookupMemo memo)
    {
        var selectionSet = _operation.GetSelectionSetById(selectionSetId);
        memo.LastSelectionSetId = selectionSetId;
        memo.Valid = true;

        if (selectionSet.TryGetSelection(fieldName, out var selection))
        {
            memo.PropertyRowIndex = selection.Id - selectionSet.Id;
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

    // The remaining bytes reach from the first row of the list to the end of its chunk.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void AppendFlatListElements(
        Cursor list,
        ref byte listRow,
        int remainingBytes,
        ref int[] values,
        ref int count)
    {
        var numberOfRows = DbRow.ReadLocationOrRows(ref listRow);
        var elementCount = numberOfRows - 1;

        if (elementCount <= 0)
        {
            return;
        }

        if ((long)numberOfRows * DbRow.Size <= remainingBytes)
        {
            var required = count + elementCount;

            if (required > values.Length)
            {
                GrowCursors(ref values, count, required);
            }

            ref var rowRef = ref Unsafe.Add(ref listRow, DbRow.Size);
            ref var dst = ref MemoryMarshal.GetArrayDataReference(values);
            var outCount = count;
            var cursorVal = list.Value + 1;

            for (var i = 0; i < elementCount; i++)
            {
                var tokenType = DbRow.ReadTokenType(ref rowRef);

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
