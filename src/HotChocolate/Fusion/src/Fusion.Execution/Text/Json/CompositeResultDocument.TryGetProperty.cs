using System.Buffers;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using HotChocolate.Fusion.Execution.Nodes;
using HotChocolate.Text.Json;

namespace HotChocolate.Fusion.Text.Json;

public sealed partial class CompositeResultDocument
{
    internal bool TryGetNamedPropertyValue(
        Cursor startCursor,
        string propertyName,
        out CompositeResultElement value)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);

        var row = _metaDb.GetValue(ref startCursor);
        CheckExpectedType(ElementTokenType.StartObject, row.TokenType);

        var numberOfRows = row.NumberOfRows;

        // Only one row means it was EndObject.
        if (numberOfRows == 1)
        {
            value = default;
            return false;
        }

        if (row.OperationReferenceType is OperationReferenceType.SelectionSet)
        {
            var selectionSet = _operation.GetSelectionSetById(row.OperationReferenceId);
            if (selectionSet.TryGetSelection(propertyName, out var selection))
            {
                var propertyCursor = startCursor + (selection.Id - selectionSet.Id);
                Debug.Assert(_metaDb.Get(propertyCursor).OperationReferenceType is OperationReferenceType.Selection);
                Debug.Assert(_metaDb.Get(propertyCursor).OperationReferenceId == selection.Id);
                value = new CompositeResultElement(this, propertyCursor);
                return true;
            }

            value = default;
            return false;
        }

        var maxBytes = s_utf8Encoding.GetMaxByteCount(propertyName.Length);
        var endCursor = startCursor + (numberOfRows - 1);

        if (maxBytes < JsonConstants.StackallocByteThreshold)
        {
            Span<byte> utf8Name = stackalloc byte[JsonConstants.StackallocByteThreshold];
            var len = s_utf8Encoding.GetBytes(propertyName, utf8Name);
            utf8Name = utf8Name[..len];

            return TryGetNamedPropertyValue(
                startCursor + 1,
                endCursor,
                utf8Name,
                out value);
        }

        // Unescaping the property name will make the string shorter (or the same)
        // So the first viable candidate is one whose length in bytes matches, or
        // exceeds, our length in chars.
        //
        // The maximal escaping seems to be 6 -> 1 ("\u0030" => "0"), but just transcode
        // and switch once one viable long property is found.

        var minBytes = propertyName.Length;
        var candidate = endCursor;

        while (candidate > startCursor)
        {
            row = _metaDb.Get(candidate);
            Debug.Assert(row.OperationReferenceType is OperationReferenceType.Selection);
            var currentPropertyName = _operation.GetSelectionById(row.OperationReferenceId).Utf8ResponseName;

            if (currentPropertyName.Length >= minBytes)
            {
                var tmpUtf8 = ArrayPool<byte>.Shared.Rent(maxBytes);
                Span<byte> utf8Name = default;

                try
                {
                    var len = s_utf8Encoding.GetBytes(propertyName, tmpUtf8);
                    utf8Name = tmpUtf8.AsSpan(0, len);

                    return TryGetNamedPropertyValue(
                        startCursor + 1,
                        candidate,
                        utf8Name,
                        out value);
                }
                finally
                {
                    utf8Name.Clear();
                    ArrayPool<byte>.Shared.Return(tmpUtf8);
                }
            }

            candidate--;
        }

        // None of the property names were within the range that the UTF-8 encoding would have been.
        value = default;
        return false;
    }

    internal bool TryGetNamedPropertyValue(
        Cursor startCursor,
        string propertyName,
        ref PropertyLookupMemo memo,
        out CompositeResultElement value)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);

        var row = _metaDb.GetValue(ref startCursor);
        CheckExpectedType(ElementTokenType.StartObject, row.TokenType);

        var numberOfRows = row.NumberOfRows;

        // Only one row means it was EndObject.
        if (numberOfRows == 1)
        {
            value = default;
            return false;
        }

        if (row.OperationReferenceType is OperationReferenceType.SelectionSet)
        {
            var selectionSetId = row.OperationReferenceId;

            if (memo.Valid && memo.LastSelectionSetId == selectionSetId)
            {
                if (!memo.Hit)
                {
                    value = default;
                    return false;
                }

                var memoizedPropertyCursor = startCursor + memo.PropertyRowIndex;
                Debug.Assert(
                    _metaDb.Get(memoizedPropertyCursor).OperationReferenceType
                        is OperationReferenceType.Selection);
                Debug.Assert(
                    _metaDb.Get(memoizedPropertyCursor).OperationReferenceId
                        == selectionSetId + memo.PropertyRowIndex);
                value = new CompositeResultElement(this, memoizedPropertyCursor);
                return true;
            }

            var selectionSet = _operation.GetSelectionSetById(selectionSetId);
            memo.LastSelectionSetId = selectionSetId;
            memo.Valid = true;

            if (selectionSet.TryGetSelection(propertyName, out var selection))
            {
                var propertyRowIndex = selection.Id - selectionSet.Id;
                var propertyCursor = startCursor + propertyRowIndex;

                memo.PropertyRowIndex = propertyRowIndex;
                memo.Hit = true;

                Debug.Assert(_metaDb.Get(propertyCursor).OperationReferenceType is OperationReferenceType.Selection);
                Debug.Assert(_metaDb.Get(propertyCursor).OperationReferenceId == selection.Id);
                value = new CompositeResultElement(this, propertyCursor);
                return true;
            }

            memo.PropertyRowIndex = 0;
            memo.Hit = false;
            value = default;
            return false;
        }

        // Raw objects keep the existing linear lookup and do not participate in the memo.
        return TryGetNamedPropertyValue(startCursor, propertyName, out value);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryGetSelectionSetPropertyValue(
        Cursor objectStartCursor,
        int selectionSetId,
        string propertyName,
        ref PropertyLookupMemo memo,
        out CompositeResultElement value)
    {
        if (memo.Valid && memo.LastSelectionSetId == selectionSetId)
        {
            if (!memo.Hit)
            {
                value = default;
                return false;
            }

            var memoizedPropertyCursor = objectStartCursor + memo.PropertyRowIndex;
            Debug.Assert(
                _metaDb.Get(memoizedPropertyCursor).OperationReferenceType
                    is OperationReferenceType.Selection);
            Debug.Assert(
                _metaDb.Get(memoizedPropertyCursor).OperationReferenceId
                    == selectionSetId + memo.PropertyRowIndex);
            value = new CompositeResultElement(this, memoizedPropertyCursor);
            return true;
        }

        return TryGetSelectionSetPropertyValueSlow(
            objectStartCursor,
            selectionSetId,
            propertyName,
            ref memo,
            out value);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool TryGetSelectionSetPropertyValueSlow(
        Cursor objectStartCursor,
        int selectionSetId,
        string propertyName,
        ref PropertyLookupMemo memo,
        out CompositeResultElement value)
    {
        var selectionSet = _operation.GetSelectionSetById(selectionSetId);
        memo.LastSelectionSetId = selectionSetId;
        memo.Valid = true;

        if (selectionSet.TryGetSelection(propertyName, out var selection))
        {
            var propertyRowIndex = selection.Id - selectionSet.Id;
            var propertyCursor = objectStartCursor + propertyRowIndex;

            memo.PropertyRowIndex = propertyRowIndex;
            memo.Hit = true;

            Debug.Assert(
                _metaDb.Get(propertyCursor).OperationReferenceType
                    is OperationReferenceType.Selection);
            Debug.Assert(_metaDb.Get(propertyCursor).OperationReferenceId == selection.Id);
            value = new CompositeResultElement(this, propertyCursor);
            return true;
        }

        memo.PropertyRowIndex = 0;
        memo.Hit = false;
        value = default;
        return false;
    }

    internal bool TryGetNamedPropertyValue(
        Cursor startCursor,
        ReadOnlySpan<byte> propertyName,
        out CompositeResultElement value)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);

        var row = _metaDb.GetValue(ref startCursor);
        CheckExpectedType(ElementTokenType.StartObject, row.TokenType);

        var numberOfRows = row.NumberOfRows;

        // Only one row means it was EndObject.
        if (numberOfRows == 1)
        {
            value = default;
            return false;
        }

        if (row.OperationReferenceType is OperationReferenceType.SelectionSet)
        {
            var selectionSet = _operation.GetSelectionSetById(row.OperationReferenceId);
            if (selectionSet.TryGetSelection(propertyName, out var selection))
            {
                var propertyCursor = startCursor + (selection.Id - selectionSet.Id);
                Debug.Assert(_metaDb.Get(propertyCursor).OperationReferenceType is OperationReferenceType.Selection);
                Debug.Assert(_metaDb.Get(propertyCursor).OperationReferenceId == selection.Id);
                value = new CompositeResultElement(this, propertyCursor);
                return true;
            }

            value = default;
            return false;
        }

        var endCursor = startCursor + (numberOfRows - 1);

        return TryGetNamedPropertyValue(
            startCursor + 1,
            endCursor,
            propertyName,
            out value);
    }

    internal bool TryGetNamedPropertyValue(
        Cursor startCursor,
        ReadOnlySpan<byte> propertyName,
        out CompositeResultElement value,
        out Selection selection)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);

        var row = _metaDb.GetValue(ref startCursor);
        CheckExpectedType(ElementTokenType.StartObject, row.TokenType);

        var numberOfRows = row.NumberOfRows;

        // Only one row means it was EndObject.
        if (numberOfRows == 1)
        {
            value = default;
            selection = null!;
            return false;
        }

        if (row.OperationReferenceType is OperationReferenceType.SelectionSet)
        {
            var selectionSet = _operation.GetSelectionSetById(row.OperationReferenceId);
            if (selectionSet.TryGetSelection(propertyName, out var found))
            {
                selection = found;
                var propertyCursor = startCursor + (found.Id - selectionSet.Id);
                Debug.Assert(_metaDb.Get(propertyCursor).OperationReferenceType is OperationReferenceType.Selection);
                Debug.Assert(_metaDb.Get(propertyCursor).OperationReferenceId == found.Id);
                value = new CompositeResultElement(this, propertyCursor);
                return true;
            }

            value = default;
            selection = null!;
            return false;
        }

        var endCursor = startCursor + (numberOfRows - 1);

        if (TryGetNamedPropertyValue(startCursor + 1, endCursor, propertyName, out value))
        {
            selection = value.AssertSelection();
            return true;
        }

        selection = null!;
        return false;
    }

    private bool TryGetNamedPropertyValue(
        Cursor startCursor,
        Cursor endCursor,
        ReadOnlySpan<byte> propertyName,
        out CompositeResultElement value)
    {
        var cursor = endCursor;

        while (cursor >= startCursor)
        {
            var row = _metaDb.Get(cursor);
            Debug.Assert(row.OperationReferenceType is OperationReferenceType.Selection);
            var currentPropertyName = _operation.GetSelectionById(row.OperationReferenceId).Utf8ResponseName;

            if (currentPropertyName.SequenceEqual(propertyName))
            {
                value = new CompositeResultElement(this, cursor);
                return true;
            }

            cursor--;
        }

        value = default;
        return false;
    }

    /// <summary>
    /// Classifies the element at <paramref name="startCursor"/> in one step. Returns
    /// <c>false</c> for an undefined slot that still needs to be initialized, returns
    /// <c>true</c> with the object context for an object, and throws for any other
    /// value kind.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryGetObjectContext(Cursor startCursor, out CompositeObjectContext objectContext)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);

        var row = _metaDb.GetValue(ref startCursor);
        var tokenType = row.TokenType;

        if (tokenType is ElementTokenType.None)
        {
            objectContext = default;
            return false;
        }

        if (tokenType is ElementTokenType.StartObject
            && row.OperationReferenceType is OperationReferenceType.SelectionSet)
        {
            objectContext = new CompositeObjectContext(
                this,
                startCursor,
                _operation.GetSelectionSetById(row.OperationReferenceId),
                row.NumberOfRows);
            return true;
        }

        objectContext = GetRawObjectContext(startCursor, row);
        return true;
    }

    /// <summary>
    /// Creates the object context for the object row <paramref name="row"/> at
    /// <paramref name="startCursor"/> that no selection set describes, and throws for any other
    /// value kind.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private CompositeObjectContext GetRawObjectContext(Cursor startCursor, DbRow row)
    {
        CheckExpectedType(ElementTokenType.StartObject, row.TokenType);

        return new CompositeObjectContext(this, startCursor, selectionSet: null, row.NumberOfRows);
    }

    internal CompositeObjectContext GetObjectContext(Cursor startCursor)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);

        // Resolves the target object once (StartObject row, type check, selection-set
        // metadata) so each property lookup only joins the name and computes the cursor.
        // This is safe because the StartObject row does not change while its child values
        // are written and the document cannot be disposed while an object is completed.
        var row = _metaDb.GetValue(ref startCursor);
        CheckExpectedType(ElementTokenType.StartObject, row.TokenType);

        var numberOfRows = row.NumberOfRows;
        SelectionSet? selectionSet = null;

        if (row.OperationReferenceType is OperationReferenceType.SelectionSet)
        {
            selectionSet = _operation.GetSelectionSetById(row.OperationReferenceId);
        }

        return new CompositeObjectContext(this, startCursor, selectionSet, numberOfRows);
    }

    internal bool TryFindPropertyLinear(
        Cursor startCursor,
        Cursor endCursor,
        ReadOnlySpan<byte> propertyName,
        out CompositeResultElement value)
        => TryGetNamedPropertyValue(startCursor, endCursor, propertyName, out value);

    /// <summary>
    /// Gets the property of the selection with the ID <paramref name="selectionId"/>. When the
    /// object was upgraded to another selection set, the property with the same response name is
    /// returned.
    /// </summary>
    internal CompositeResultElement GetPropertyBySelectionId(
        Cursor startCursor,
        int selectionId)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);

        var row = _metaDb.GetValue(ref startCursor);
        Debug.Assert(row.TokenType is ElementTokenType.StartObject);
        Debug.Assert(row.OperationReferenceType is OperationReferenceType.SelectionSet);

        var selectionSetId = row.OperationReferenceId;

        // The IDs of the selections follow the ID of their selection set without a gap.
        if ((uint)(selectionId - selectionSetId - 1) >= (uint)row.SizeOrLength)
        {
            selectionId = GetSelectionIdByResponseName(selectionSetId, selectionId);
        }

        var propertyCursor = startCursor + (selectionId - selectionSetId);
        Debug.Assert(_metaDb.Get(propertyCursor).OperationReferenceType is OperationReferenceType.Selection);
        Debug.Assert(_metaDb.Get(propertyCursor).OperationReferenceId == selectionId);

        return new CompositeResultElement(this, propertyCursor);
    }

    /// <summary>
    /// Gets the ID of the selection in the selection set <paramref name="selectionSetId"/> that has
    /// the response name of the selection <paramref name="selectionId"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private int GetSelectionIdByResponseName(int selectionSetId, int selectionId)
    {
        var responseName = _operation.GetSelectionById(selectionId).ResponseName;

        if (!_operation.GetSelectionSetById(selectionSetId)
            .TryGetSelection(responseName, out var selection))
        {
            throw ThrowHelper.ResponseNameNotSelected(responseName);
        }

        return selection.Id;
    }

    internal Cursor GetStartCursor(Cursor cursor)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        (cursor, _) = _metaDb.GetStartCursor(cursor);
        return cursor;
    }

    internal Cursor GetEndCursor(Cursor cursor)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        return cursor + _metaDb.GetNumberOfRows(cursor);
    }
}
