using System.Buffers;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Text;
using HotChocolate.Buffers;
using HotChocolate.Execution;
using HotChocolate.Fusion.Execution.Nodes;
using HotChocolate.Fusion.Types;
using HotChocolate.Text.Json;
using HotChocolate.Types;

namespace HotChocolate.Fusion.Text.Json;

public sealed partial class CompositeResultDocument : IDisposable
{
    private const int InitialSourceCapacity = 32;
    private static readonly Encoding s_utf8Encoding = Encoding.UTF8;
    private SourceResultDocument[] _sources = [];
    private int _sourceCount;
    private readonly Operation _operation;
    private readonly ulong _includeFlags;
    private readonly ulong _deferFlags;
    private readonly ulong[]? _wideIncludeFlags;
    private readonly ulong[]? _wideDeferFlags;
    private PathSegmentLocalPool? _pathPool;
    internal MetaDb _metaDb;
    private NullMarkerState _nullMarkerState;
    private int _layoutVersion;
    private int _shapeVersion;
    private int _valueVersion;
    private bool _hasSharedFormattedObjects;
    private int _disposed;

    internal CompositeResultDocument(
        IMemoryArena arena,
        Operation operation,
        ulong includeFlags,
        ulong deferFlags = 0,
        PathSegmentLocalPool? pathPool = null,
        ulong[]? wideIncludeFlags = null,
        ulong[]? wideDeferFlags = null)
        : this(
            arena,
            operation,
            new ConditionFlags(includeFlags, wideIncludeFlags),
            new ConditionFlags(deferFlags, wideDeferFlags),
            pathPool)
    {
    }

    internal CompositeResultDocument(
        IMemoryArena arena,
        Operation operation,
        ConditionFlags includeFlags,
        ConditionFlags deferFlags = default,
        PathSegmentLocalPool? pathPool = null)
    {
        ArgumentNullException.ThrowIfNull(arena);

        var zero = Cursor.CreateZero();

        _metaDb = MetaDb.Create(arena);
        _operation = operation;
        _includeFlags = includeFlags.Word0;
        _deferFlags = deferFlags.Word0;
        _wideIncludeFlags = includeFlags.Overflow;
        _wideDeferFlags = deferFlags.Overflow;
        _pathPool = pathPool;

        Data = CreateObject(zero, operation.RootSelectionSet);
    }

    public CompositeResultElement Data { get; }

    /// <summary>
    /// Gets a version that changes whenever a value that references an object or a list is
    /// replaced. While it is unchanged, every element keeps the path it had when it was read.
    /// </summary>
    internal int LayoutVersion => _layoutVersion;

    /// <summary>
    /// Gets a version that changes whenever an object or a list is assigned to a value or a value
    /// that references an object or a list is replaced. While it is unchanged, walking the same
    /// field path from the root reaches the same objects.
    /// </summary>
    internal int ShapeVersion => _shapeVersion;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal int EnsureSourceRegistered(SourceResultDocument source)
    {
        var id = source.Id;

        if (id == -1)
        {
            Debug.Assert(
                !IsSourceRegistered(source),
                "The source document is marked as unbound but is already registered.");
            RegisterSource(source);
            id = source.Id;
        }

        return id;
    }

    /// <summary>
    /// Gets a version that changes whenever a value that was set is replaced or an object is
    /// invalidated. While it is unchanged, every value that was set stays the same.
    /// </summary>
    internal int ValueVersion => _valueVersion;

    /// <summary>
    /// Stops this document from renting path segment arrays from the request scoped pool.
    /// Paths created afterwards are allocated.
    /// </summary>
    internal void DetachPathPool() => Volatile.Write(ref _pathPool, null);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ElementTokenType GetElementTokenType(Cursor cursor)
        => _metaDb.GetElementTokenType(cursor);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal Operation GetOperation()
        => _operation;

    internal SelectionSet? GetSelectionSet(Cursor cursor)
    {
        var row = _metaDb.Get(cursor);

        if (row.TokenType is ElementTokenType.Reference)
        {
            row = _metaDb.Get(new Cursor(row.Location));
        }

        if (row.OperationReferenceType is not OperationReferenceType.SelectionSet)
        {
            return null;
        }

        return _operation.GetSelectionSetById(row.OperationReferenceId);
    }

    internal Selection? GetSelection(Cursor cursor)
    {
        if (cursor.IsZero)
        {
            return null;
        }

        var row = _metaDb.Get(cursor);

        if (row.OperationReferenceType is not OperationReferenceType.Selection)
        {
            return null;
        }

        return _operation.GetSelectionById(row.OperationReferenceId);
    }

    internal CompositeResultElement GetArrayIndexElement(Cursor current, int arrayIndex)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);

        var row = _metaDb.GetValue(ref current);
        CheckExpectedType(ElementTokenType.StartArray, row.TokenType);

        if ((uint)arrayIndex >= (uint)row.NumberOfRows)
        {
            throw new IndexOutOfRangeException(
                $"Array index '{arrayIndex}' is out of range for an array of length "
                + $"{row.NumberOfRows}.");
        }

        // first element is at +1 after StartArray
        return new CompositeResultElement(this, current.AddRows(arrayIndex + 1));
    }

    internal int GetArrayLength(Cursor current)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);

        var row = _metaDb.GetValue(ref current);
        CheckExpectedType(ElementTokenType.StartArray, row.TokenType);

        return row.SizeOrLength;
    }

    internal int GetPropertyCount(Cursor current)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);

        var row = _metaDb.GetValue(ref current);
        CheckExpectedType(ElementTokenType.StartObject, row.TokenType);

        return row.SizeOrLength;
    }

    /// <summary>
    /// Creates the path of the element at <paramref name="current"/>. When <paramref name="pooled"/>
    /// is <c>false</c>, the path arrays are allocated instead of rented from the request scoped pool.
    /// </summary>
    [SkipLocalsInit]
    internal CompactPath CreateCompactPath(Cursor current, bool pooled = true)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);

        var firstRow = _metaDb.Get(current);

        // Stop at root via IsRoot flag.
        if ((firstRow.Flags & ElementFlags.IsRoot) == ElementFlags.IsRoot)
        {
            return CompactPath.Root;
        }

        Span<Cursor> chain = stackalloc Cursor[64];
        Span<DbRow> rows = stackalloc DbRow[64];
        chain[0] = current;
        rows[0] = firstRow;
        var written = 1;

        var parentCursor = new Cursor(firstRow.Parent);
        while (!parentCursor.IsZero)
        {
            var row = _metaDb.Get(parentCursor);
            chain[written] = parentCursor;
            rows[written] = row;
            written++;

            parentCursor = new Cursor(row.Parent);

            if (written >= 64)
            {
                throw new InvalidOperationException("The path is to deep.");
            }
        }

        Span<int> pathBuffer = stackalloc int[32];
        var path = new CompactPathBuilder(pathBuffer, pooled ? Volatile.Read(ref _pathPool) : null);
        var parentTokenType = ElementTokenType.StartObject;

        for (var i = written - 1; i >= 0; i--)
        {
            var cursor = chain[i];
            var row = rows[i];
            var tokenType = row.TokenType;

            if (row.OperationReferenceType is OperationReferenceType.Selection)
            {
                path.AppendField(row.OperationReferenceId);
            }
            else if (written - 1 > i)
            {
                var arrayParentCursor = chain[i + 1];

                if (parentTokenType is ElementTokenType.StartArray)
                {
                    // arrayIndex = abs(child) - (abs(parent) + 1)
                    var arrayIndex = cursor.Index - (arrayParentCursor.Index + 1);
                    path.AppendIndex(arrayIndex);
                }
            }

            parentTokenType = tokenType;
        }

        return path.ToPath();
    }

    internal Path CreatePath(Cursor current)
        => CreateCompactPath(current).ToPath(_operation);

    internal CompositeResultElement GetParent(Cursor current)
    {
        // The null cursor represents the data object, which is the utmost root.
        // If we have reached that we simply return an undefined element
        if (current.IsZero)
        {
            return default;
        }

        var parent = _metaDb.GetParentCursor(current);
        var parentRow = _metaDb.Get(parent);

        // if we have not yet reached the root and the element type of the parent is an object or an array
        // then we need to get still the parent of this row as we want to get the logical parent
        // which is the value level of the property or the element in an array.
        if (!parent.IsZero
            && parentRow.TokenType is ElementTokenType.StartObject or ElementTokenType.StartArray)
        {
            parent = new Cursor(parentRow.Parent);

            // in this case the parent must be a reference, otherwise we would have
            // found an inconsistency in the database.
            Debug.Assert(_metaDb.Get(parent).TokenType == ElementTokenType.Reference);
        }

        return new CompositeResultElement(this, parent);
    }

    internal bool IsInvalidated(Cursor current)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);

        var row = _metaDb.Get(current);

        if (row.TokenType is ElementTokenType.StartObject)
        {
            return (row.Flags & ElementFlags.Invalidated) == ElementFlags.Invalidated;
        }

        if (row.TokenType is ElementTokenType.Reference)
        {
            row = _metaDb.Get(new Cursor(row.Location));

            if (row.TokenType is ElementTokenType.StartObject)
            {
                return (row.Flags & ElementFlags.Invalidated) == ElementFlags.Invalidated;
            }
        }

        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool IsNullOrInvalidated(Cursor current)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);

        var row = _metaDb.Get(current);

        if (row.TokenType is ElementTokenType.Null)
        {
            return true;
        }

        if (row.TokenType is ElementTokenType.Reference)
        {
            row = _metaDb.Get(new Cursor(row.Location));
        }

        if (row.TokenType is ElementTokenType.StartObject)
        {
            return (row.Flags & ElementFlags.Invalidated) == ElementFlags.Invalidated;
        }

        return false;
    }

    internal bool RequiresNullMarkerFinalization
        => (_nullMarkerState & NullMarkerState.RequiresFinalization)
            is NullMarkerState.RequiresFinalization;

    internal bool HasNullMarkers
        => (_nullMarkerState & NullMarkerState.HasMarkers) is NullMarkerState.HasMarkers;

    internal bool IsNullMarker(Cursor current)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);

        return (_metaDb.GetFlags(current) & ElementFlags.NullMarker) is ElementFlags.NullMarker;
    }

    internal void RequireNullMarkerFinalization()
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);

        _nullMarkerState |= NullMarkerState.RequiresFinalization;
    }

    internal void CompleteNullMarkerFinalization()
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);

        _nullMarkerState &= ~NullMarkerState.RequiresFinalization;
    }

    internal void SetNullMarker(Cursor current)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);

        var flags = _metaDb.GetFlags(current);
        if ((flags & ElementFlags.NullMarker) is not ElementFlags.NullMarker)
        {
            _metaDb.SetFlags(current, flags | ElementFlags.NullMarker);
        }

        _nullMarkerState |= NullMarkerState.HasMarkers;
    }

    [Flags]
    private enum NullMarkerState : byte
    {
        None = 0,
        RequiresFinalization = 1,
        HasMarkers = 2
    }

    internal bool IsInternalProperty(Cursor current)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);

        var flags = _metaDb.GetFlags(current);
        return (flags & ElementFlags.IsInternal) == ElementFlags.IsInternal;
    }

    internal bool IsExcludedProperty(Cursor current)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);

        var flags = _metaDb.GetFlags(current);
        return (flags & ElementFlags.IsExcluded) == ElementFlags.IsExcluded;
    }

    internal bool IsSourceValue(Cursor current)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);

        var row = _metaDb.GetValue(ref current);
        return (row.Flags & ElementFlags.SourceResult) == ElementFlags.SourceResult;
    }

    internal bool IsEnumValueProperty(Cursor current)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);

        var flags = _metaDb.GetFlags(current);
        return (flags & ElementFlags.IsEnumValue) == ElementFlags.IsEnumValue;
    }

    internal void Invalidate(Cursor current)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);

        var row = _metaDb.Get(current);

        if (row.TokenType is ElementTokenType.Reference)
        {
            current = new Cursor(row.Location);
            row = _metaDb.Get(current);
        }

        if (row.TokenType is ElementTokenType.None or ElementTokenType.StartArray)
        {
            return;
        }

        if (row.TokenType is ElementTokenType.StartObject)
        {
            _metaDb.SetFlags(current, row.Flags | ElementFlags.Invalidated);
            _valueVersion++;
            return;
        }

        Debug.Fail("Only objects can be invalidated.");
    }

    private ReadOnlySpan<byte> ReadRawValue(DbRow row)
    {
        if (row.TokenType == ElementTokenType.Null)
        {
            return JsonConstants.NullValue;
        }

        if (row.TokenType == ElementTokenType.True)
        {
            return JsonConstants.TrueValue;
        }

        if (row.TokenType == ElementTokenType.False)
        {
            return JsonConstants.FalseValue;
        }

        if (row.TokenType == ElementTokenType.PropertyName)
        {
            return _operation.GetSelectionById(row.OperationReferenceId).Utf8ResponseName;
        }

        if ((row.Flags & ElementFlags.SourceResult) == ElementFlags.SourceResult)
        {
            var document = _sources[row.SourceDocumentId];
            return document.ReadRawValue(row.Location, row.SizeOrLength);
        }

        if (row.TokenType == ElementTokenType.String)
        {
            // An inline string value synthesized by the result layer (the __typename
            // introspection field). Its concrete type comes from the enclosing selection set,
            // which the merge has already specialized to the runtime type.
            var typeName = _operation.GetSelectionSetById(row.Location).Type.Name;
            var token = Utf8StringCache.GetJsonPropertyName(typeName);
            return token.AsSpan(0, token.Length - Utf8StringCache.JsonPropertyNamePadding - 1);
        }

        throw new NotSupportedException();
    }

    internal CompositeResultElement CreateObject(Cursor parent, SelectionSet selectionSet)
        => CreateObject(parent, selectionSet, out _);

    internal CompositeResultElement CreateObject(
        Cursor parent,
        SelectionSet selectionSet,
        out CompositeObjectContext objectContext)
    {
        var template = selectionSet.ObjectTemplate;
        Debug.Assert(template.Rows.Length > 0, "The selection set is in an invalid state.");

        var selections = selectionSet.Selections;

        var startObjectCursor = template.ConditionalSelections.IsEmpty
            ? _metaDb.AppendObjectBlock(template.Rows, parent.Value, selections.Length)
            : AppendConditionalObjectBlock(parent, template, selections);

        objectContext = new CompositeObjectContext(
            this,
            startObjectCursor,
            selectionSet,
            selections.Length + 1);

        return new CompositeResultElement(this, startObjectCursor);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private Cursor AppendConditionalObjectBlock(
        Cursor parent,
        ObjectTemplate template,
        ReadOnlySpan<Selection> selections)
    {
        // The template rows are canonical: they never carry IsExcluded. Each document evaluates
        // its own skip/include and defer state and hands the block-relative property row offsets
        // of the selections it excludes to the block append, which stamps the flag alongside the
        // parent pointers.
        var conditionalSelections = template.ConditionalSelections;
        var excludedRowOffsets = conditionalSelections.Length <= 256
            ? stackalloc int[conditionalSelections.Length]
            : new int[conditionalSelections.Length];
        var excludedCount = 0;

        if (_wideIncludeFlags is null && _wideDeferFlags is null)
        {
            foreach (var index in conditionalSelections)
            {
                if (IsExcluded(selections[index]))
                {
                    // The property row of selection index i is row i + 1 of the object block.
                    excludedRowOffsets[excludedCount++] = index + 1;
                }
            }
        }
        else
        {
            foreach (var index in conditionalSelections)
            {
                if (IsExcludedWide(selections[index]))
                {
                    // The property row of selection index i is row i + 1 of the object block.
                    excludedRowOffsets[excludedCount++] = index + 1;
                }
            }
        }

        return _metaDb.AppendObjectBlock(
            template.Rows,
            parent.Value,
            excludedRowOffsets[..excludedCount]);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool IsExcluded(Selection selection)
        => !selection.IsIncludedUnchecked(_includeFlags)
            || selection.IsDeferredUnchecked(_deferFlags);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool IsExcludedWide(Selection selection)
        => !selection.IsIncludedWide(_includeFlags, _wideIncludeFlags)
            || selection.IsDeferredWide(_deferFlags, _wideDeferFlags);

    /// <summary>
    /// Upgrades an interface-typed element produced by an <c>@interfaceObject</c> stand-in to its
    /// recovered concrete type, which <paramref name="concreteSelectionSet"/> describes. Completed
    /// values that the concrete type accepts are kept by response name.
    /// </summary>
    internal void UpgradeObject(CompositeResultElement element, SelectionSet concreteSelectionSet)
    {
        var newObject = CarryObject(
            _metaDb.GetLocationCursor(element.Cursor),
            element.AssertSelectionSet(),
            element.Cursor,
            concreteSelectionSet);

        AssignCompositeValue(element, newObject);
    }

    /// <summary>
    /// Creates an object for <paramref name="selectionSet"/> below <paramref name="parent"/> that
    /// holds the values of the object at <paramref name="source"/> by response name.
    /// </summary>
    private CompositeResultElement CarryObject(
        Cursor source,
        SelectionSet sourceSelectionSet,
        Cursor parent,
        SelectionSet selectionSet)
    {
        var target = CreateObject(parent, selectionSet);

        foreach (var sourceSelection in sourceSelectionSet.Selections)
        {
            // __typename is synthesized from the new selection set; the interface-named
            // placeholder on an opaque object must never overwrite it.
            if (sourceSelection.Field.IsIntrospectionField
                || !selectionSet.TryGetSelection(
                    sourceSelection.Utf8ResponseName,
                    out var selection))
            {
                continue;
            }

            CarryValue(
                source + GetValueRowOffset(sourceSelectionSet, sourceSelection),
                target.Cursor + GetValueRowOffset(selectionSet, selection),
                selection);
        }

        return target;
    }

    /// <summary>
    /// Assigns the value of the slot at <paramref name="source"/> to the slot at
    /// <paramref name="target"/>, which belongs to <paramref name="selection"/>. The slot stays
    /// undefined when the value is undefined or an object that the field type does not accept.
    /// </summary>
    private void CarryValue(Cursor source, Cursor target, Selection selection)
    {
        var row = _metaDb.Get(source);
        var location = row.Location;
        var sizeOrLength = row.SizeOrLength;

        if (row.TokenType is ElementTokenType.Reference)
        {
            var value = new Cursor(location);

            // The carried object does not share its formatted JSON with another object.
            sizeOrLength = 0;

            if (selection.IsLeaf)
            {
                // A list of leaf values has no selection sets, so its rows are used as they are.
                _metaDb.SetParent(value, target);
            }
            else if (TryCarryObjectOrList(value, target, selection, out var carried))
            {
                location = carried.Value;
            }
            else
            {
                return;
            }
        }

        _metaDb.ReplaceValue(
            cursor: target,
            tokenType: row.TokenType,
            location: location,
            sizeOrLength: sizeOrLength,
            sourceDocumentId: row.SourceDocumentId,
            flags: row.Flags);
    }

    private bool TryCarryObjectOrList(
        Cursor source,
        Cursor parent,
        Selection selection,
        out Cursor carried)
    {
        var row = _metaDb.Get(source);

        if (row.TokenType is ElementTokenType.StartArray)
        {
            var length = row.SizeOrLength;
            var array = CreateArray(parent, length);

            // The first element is at +1 after StartArray.
            for (var i = 1; i <= length; i++)
            {
                CarryValue(source + i, array.Cursor + i, selection);
            }

            carried = array.Cursor;
            return true;
        }

        var sourceSelectionSet = _operation.GetSelectionSetById(row.OperationReferenceId);
        var type = sourceSelectionSet.Type;

        // The concrete type can narrow the field to an object type or to another interface.
        if (type is not FusionObjectTypeDefinition objectType)
        {
            // An object that is still interface-typed takes the type of the field.
            type = (IComplexTypeDefinition)selection.NamedType;
        }
        else if (!selection.NamedType.IsPossibleType(objectType))
        {
            carried = default;
            return false;
        }

        var selectionSet = selection.GetSelectionSet(type)!;
        carried = CarryObject(source, sourceSelectionSet, parent, selectionSet).Cursor;
        return true;
    }

    internal CompositeResultElement CreateArray(Cursor parent, int length)
    {
        var cursor = _metaDb.AppendArrayBlock(parent.Value, length);
        return new CompositeResultElement(this, cursor);
    }

    /// <summary>
    /// Gets a reference to the first byte of the row at <paramref name="cursor"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ref byte GetRowReference(Cursor cursor) => ref _metaDb.RowRef(cursor);

    /// <summary>
    /// Creates an object for <paramref name="selectionSet"/>, assigns it to the undefined slot
    /// at <paramref name="target"/>, whose row is <paramref name="targetRow"/>, and returns a
    /// reference to its contiguous row block, or a null reference when the rows span several
    /// chunks.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ref byte InitializeNewObjectBlock(
        ref byte targetRow,
        Cursor target,
        SelectionSet selectionSet,
        out Cursor startCursor,
        out int numberOfRows)
    {
        Debug.Assert(
            _metaDb.GetElementTokenType(target) is ElementTokenType.None,
            "Only an undefined slot can be initialized.");
        Debug.Assert(
            Unsafe.AreSame(ref targetRow, ref _metaDb.RowRef(target)),
            "The row is not the row of the target.");

        var template = selectionSet.ObjectTemplate;
        Debug.Assert(template.Rows.Length > 0, "The selection set is in an invalid state.");

        var selectionCount = selectionSet.Selections.Length;
        numberOfRows = selectionCount + 1;
        startCursor = default;

        ref var blockStart = ref template.ConditionalSelections.IsEmpty
            ? ref _metaDb.TryAppendObjectBlock(
                template.Rows,
                target.Value,
                selectionCount,
                out startCursor)
            : ref Unsafe.NullRef<byte>();

        if (Unsafe.IsNullRef(ref blockStart))
        {
            startCursor = AppendObjectBlockSlow(target, selectionSet);
            blockStart = ref _metaDb.TryGetContiguousObjectBlock(startCursor, numberOfRows);
        }

        _shapeVersion++;
        MetaDb.WriteReference(ref targetRow, startCursor);

        return ref blockStart;
    }

    /// <summary>
    /// Creates an array of <paramref name="length"/> undefined elements, assigns it to the
    /// undefined slot at <paramref name="target"/>, whose row is <paramref name="targetRow"/>, and
    /// returns a reference to its contiguous row block, or a null reference when the current chunk
    /// has no room for the block and one more row.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ref byte InitializeNewArrayBlock(
        ref byte targetRow,
        Cursor target,
        int length,
        out Cursor startCursor)
    {
        Debug.Assert(
            _metaDb.GetElementTokenType(target) is ElementTokenType.None,
            "Only an undefined slot can be initialized.");
        Debug.Assert(
            Unsafe.AreSame(ref targetRow, ref _metaDb.RowRef(target)),
            "The row is not the row of the target.");

        ref var blockStart = ref _metaDb.TryAppendArrayBlock(target.Value, length, out startCursor);

        if (Unsafe.IsNullRef(ref blockStart))
        {
            startCursor = _metaDb.AppendArrayBlockSpanning(target.Value, length);
        }

        _shapeVersion++;
        MetaDb.WriteReference(ref targetRow, startCursor);

        return ref blockStart;
    }

    /// <summary>
    /// Appends the rows of an object that has conditional selections or does not fit into the
    /// current chunk together with one more row, and returns the cursor of its first row.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private Cursor AppendObjectBlockSlow(Cursor parent, SelectionSet selectionSet)
    {
        var template = selectionSet.ObjectTemplate;

        return template.ConditionalSelections.IsEmpty
            ? _metaDb.AppendObjectBlock(template.Rows, parent.Value, excludedRowOffsets: [])
            : AppendConditionalObjectBlock(parent, template, selectionSet.Selections);
    }

    /// <summary>
    /// Creates an object for <paramref name="selectionSet"/> and assigns it to the undefined
    /// slot at <paramref name="target"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void InitializeObject(
        Cursor target,
        SelectionSet selectionSet,
        out CompositeObjectContext objectContext)
    {
        Debug.Assert(
            _metaDb.GetElementTokenType(target) is ElementTokenType.None,
            "Only an undefined slot can be initialized.");

        var obj = CreateObject(target, selectionSet, out objectContext);
        _shapeVersion++;

        _metaDb.ReplaceValue(
            cursor: target,
            tokenType: ElementTokenType.Reference,
            location: obj.Cursor.Value);
    }

    /// <summary>
    /// Creates an array of <paramref name="length"/> undefined elements and assigns it to the
    /// undefined slot at <paramref name="target"/>.
    /// </summary>
    /// <returns>
    /// An enumerator over the elements of the new array.
    /// </returns>
    internal CompositeResultElement.ArrayEnumerator InitializeArray(Cursor target, int length)
    {
        Debug.Assert(
            _metaDb.GetElementTokenType(target) is ElementTokenType.None,
            "Only an undefined slot can be initialized.");

        var array = CreateArray(target, length);
        _shapeVersion++;

        _metaDb.ReplaceValue(
            cursor: target,
            tokenType: ElementTokenType.Reference,
            location: array.Cursor.Value);

        return new CompositeResultElement.ArrayEnumerator(this, array.Cursor, length);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void AssignCompositeValue(CompositeResultElement target, CompositeResultElement value)
    {
        TrackValueReplacement(target.Cursor);
        _shapeVersion++;
        _metaDb.ReplaceValue(
            cursor: target.Cursor,
            tokenType: ElementTokenType.Reference,
            location: value.Cursor.Value);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void AssignSourceValue(CompositeResultElement target, SourceResultElement source)
        => AssignSourceValue(target, source._parent, source._cursor, source.GetValueRow());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void AssignSourceValue(
        CompositeResultElement target,
        SourceResultDocument source,
        SourceResultDocument.Cursor sourceCursor,
        SourceResultDocument.DbRow sourceRow)
    {
        var parent = source;

        if (parent.Id == -1)
        {
            Debug.Assert(!IsSourceRegistered(parent), "The source document is marked as unbound but is already registered.");
            RegisterSource(parent);
        }

        Debug.Assert(IsSourceRegistered(parent), "Expected the source document of the source element to be registered.");

        var tokenType = sourceRow.TokenType.ToElementTokenType();
        TrackValueReplacement(target.Cursor);

        if (tokenType is ElementTokenType.StartObject or ElementTokenType.StartArray)
        {
            _shapeVersion++;
            _metaDb.ReplaceValue(
                cursor: target.Cursor,
                tokenType: tokenType,
                location: sourceCursor.Chunk,
                sizeOrLength: sourceCursor.Row,
                sourceDocumentId: parent.Id,
                flags: ElementFlags.SourceResult);
            return;
        }

        _metaDb.ReplaceValue(
            cursor: target.Cursor,
            tokenType: tokenType,
            location: sourceRow.Location,
            sizeOrLength: sourceRow.SizeOrLength,
            sourceDocumentId: parent.Id,
            flags: ElementFlags.SourceResult);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void AssignNullValue(CompositeResultElement target)
    {
        TrackValueReplacement(target.Cursor);
        _metaDb.ReplaceValue(
            cursor: target.Cursor,
            tokenType: ElementTokenType.Null);
    }

    /// <summary>
    /// Assigns the leaf value of <paramref name="source"/> to <paramref name="target"/> without
    /// copying the value data. Both elements must belong to this document.
    /// </summary>
    /// <returns>
    /// <c>true</c> if the source holds a non-null leaf value that was assigned;
    /// otherwise, <c>false</c> and the target is unchanged.
    /// </returns>
    internal bool TryAssignLeafValue(CompositeResultElement target, CompositeResultElement source)
        => TryAssignLeafValue(target.Cursor, source.Cursor);

    /// <summary>
    /// Assigns the leaf value at <paramref name="source"/> to the slot at <paramref name="target"/>
    /// without copying the value data.
    /// </summary>
    /// <returns>
    /// <c>true</c> if the source holds a non-null leaf value that was assigned;
    /// otherwise, <c>false</c> and the target is unchanged.
    /// </returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryAssignLeafValue(Cursor target, Cursor source)
    {
        var row = _metaDb.Get(source);

        if (!IsAssignableLeafValue(row))
        {
            return false;
        }

        AssignLeafValue(target, row);
        return true;
    }

    /// <summary>
    /// Assigns the leaf value row <paramref name="source"/> to the slot at <paramref name="target"/>
    /// without copying the value data. The source must hold an assignable leaf value.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void AssignLeafValue(Cursor target, in DbRow source)
    {
        Debug.Assert(IsAssignableLeafValue(source), "The source row must hold an assignable leaf value.");

        TrackValueReplacement(target);
        _metaDb.ReplaceValue(
            cursor: target,
            tokenType: source.TokenType,
            location: source.Location,
            sizeOrLength: source.SizeOrLength,
            sourceDocumentId: source.SourceDocumentId,
            flags: source.Flags);
    }

    /// <summary>
    /// Assigns the leaf values <paramref name="fieldValues"/> to the slots at
    /// <paramref name="fieldRowOffsets"/> of the object at <paramref name="startCursor"/>, each as
    /// <see cref="AssignLeafValue"/> does. The slots lie within the first
    /// <paramref name="requiredRows"/> rows of the object. <paramref name="rows"/> must read the
    /// rows of this document.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void AssignLeafValues(
        ref MetaDb.RowReader rows,
        Cursor startCursor,
        scoped ReadOnlySpan<int> fieldRowOffsets,
        scoped ReadOnlySpan<LeafValuePayload> fieldValues,
        int requiredRows)
    {
        ref var blockStart = ref rows.GetRow(startCursor);

        if (requiredRows * DbRow.Size > rows.GetRemainingBytes(startCursor))
        {
            AssignLeafValuesAcrossChunks(startCursor, fieldRowOffsets, fieldValues);
            return;
        }

        for (var j = 0; j < fieldRowOffsets.Length; j++)
        {
            ref var dstRow = ref Unsafe.Add(ref blockStart, fieldRowOffsets[j] * DbRow.Size);
            fieldValues[j].WriteTo(this, ref blockStart, ref dstRow);
        }
    }

    // Assigns the values of an object whose rows continue in the next chunk.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void AssignLeafValuesAcrossChunks(
        Cursor startCursor,
        ReadOnlySpan<int> fieldRowOffsets,
        ReadOnlySpan<LeafValuePayload> fieldValues)
    {
        var rows = CreateRowReader();
        ref var blockStart = ref rows.GetRow(startCursor);

        for (var j = 0; j < fieldRowOffsets.Length; j++)
        {
            ref var dstRow = ref rows.GetRow(startCursor + fieldRowOffsets[j]);
            fieldValues[j].WriteTo(this, ref blockStart, ref dstRow);
        }
    }

    /// <summary>
    /// The value of an assignable leaf, without its parent, selection or slot flags.
    /// </summary>
    internal readonly struct LeafValuePayload
    {
        private readonly Vector128<byte> _value;

        private static Vector128<byte> SlotMask
            => Vector128.Create(DbRow.PreserveSlotMask, 0, 0, 0).AsByte();

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal LeafValuePayload(in DbRow source)
        {
            Debug.Assert(IsAssignableLeafValue(source));
            Debug.Assert(!source.HasComplexChildren);
            ref var row = ref Unsafe.As<DbRow, byte>(ref Unsafe.AsRef(in source));
            _value = Vector128.LoadUnsafe(ref row, DbRow.SelectionAndFlagsOffset) & ~SlotMask;
        }

        /// <summary>
        /// Replaces the value of the slot at <paramref name="row"/> in the object whose first row
        /// is <paramref name="blockStart"/>, as
        /// <see cref="CompositeResultDocument.AssignLeafValue"/> does.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void WriteTo(CompositeResultDocument document, ref byte blockStart, ref byte row)
        {
            if (document.TrackValueReplacement(DbRow.ReadTokenType(ref row)))
            {
                MetaDb.ClearSharedFormattedBit(ref blockStart);
            }

            var slot = Vector128.LoadUnsafe(ref row, DbRow.SelectionAndFlagsOffset) & SlotMask;
            (slot | _value).StoreUnsafe(ref row, DbRow.SelectionAndFlagsOffset);
        }
    }

    /// <summary>
    /// Classifies the slot at <paramref name="cursor"/> for
    /// <see cref="TryAssignLeafValue(Cursor, Cursor)"/>.
    /// </summary>
    internal LeafValueState GetLeafValueState(Cursor cursor)
        => GetLeafValueState(cursor, out _);

    /// <summary>
    /// Classifies the slot at <paramref name="cursor"/> for
    /// <see cref="TryAssignLeafValue(Cursor, Cursor)"/> and gets its value if assignable.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal LeafValueState GetLeafValueState(Cursor cursor, out LeafValuePayload value)
    {
        var row = _metaDb.Get(cursor);

        if (IsAssignableLeafValue(row))
        {
            value = new LeafValuePayload(in row);
            return LeafValueState.Assignable;
        }

        value = default;
        return row.TokenType is ElementTokenType.Null
            or ElementTokenType.None
            or ElementTokenType.StartObject
            or ElementTokenType.StartArray
            ? LeafValueState.NotALeaf
            : LeafValueState.Unsupported;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsAssignableLeafValue(DbRow row)
        => (row.TokenType is ElementTokenType.String
                or ElementTokenType.Number
                or ElementTokenType.True
                or ElementTokenType.False)
            && (row.Flags & ElementFlags.Invalidated) != ElementFlags.Invalidated;

    /// <summary>
    /// Reads the token type and raw bytes of the value at <paramref name="cursor"/> for a key
    /// comparison. Only values that serialize as their raw bytes are readable: source result
    /// strings and numbers, booleans, null and an unset slot (<see cref="ElementTokenType.None"/>).
    /// </summary>
    /// <returns>
    /// <c>true</c> if the value is readable; otherwise, <c>false</c>.
    /// </returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryGetRawLeafValue(Cursor cursor, out ElementTokenType tokenType, out ReadOnlySpan<byte> value)
    {
        var row = _metaDb.Get(cursor);
        tokenType = row.TokenType;

        switch (tokenType)
        {
            case ElementTokenType.String or ElementTokenType.Number
                when (row.Flags & ElementFlags.SourceResult) == ElementFlags.SourceResult:
                value = _sources[row.SourceDocumentId].ReadRawValue(row.Location, row.SizeOrLength);
                return true;

            case ElementTokenType.True
                or ElementTokenType.False
                or ElementTokenType.Null
                or ElementTokenType.None:
                value = default;
                return true;

            default:
                value = default;
                return false;
        }
    }

    /// <summary>
    /// Resolves the object at <paramref name="cursor"/> to the first row of an object that a
    /// selection set describes.
    /// </summary>
    /// <returns>
    /// <c>true</c> if the cursor refers to an object with a selection set; otherwise, <c>false</c>.
    /// </returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryGetSelectionSetObject(
        Cursor cursor,
        out Cursor startCursor,
        out int selectionSetId,
        out int numberOfRows)
        => TryGetSelectionSetObject(cursor, out startCursor, out selectionSetId, out numberOfRows, out _);

    /// <summary>
    /// Resolves the object at <paramref name="cursor"/> to the first row of an object that a
    /// selection set describes. <paramref name="isInvalidated"/> is <c>true</c> when the object
    /// was invalidated.
    /// </summary>
    /// <returns>
    /// <c>true</c> if the cursor refers to an object with a selection set; otherwise, <c>false</c>.
    /// </returns>
    internal bool TryGetSelectionSetObject(
        Cursor cursor,
        out Cursor startCursor,
        out int selectionSetId,
        out int numberOfRows,
        out bool isInvalidated)
    {
        startCursor = cursor;
        var row = _metaDb.GetValue(ref startCursor);

        if (row.TokenType is not ElementTokenType.StartObject
            || row.OperationReferenceType is not OperationReferenceType.SelectionSet)
        {
            selectionSetId = 0;
            numberOfRows = 0;
            isInvalidated = false;
            return false;
        }

        selectionSetId = row.OperationReferenceId;
        numberOfRows = row.NumberOfRows;
        isInvalidated = (row.Flags & ElementFlags.Invalidated) == ElementFlags.Invalidated;
        return true;
    }

    /// <summary>
    /// Gets the row offset of the value slot of <paramref name="selection"/> from the first row
    /// of an object that <paramref name="selectionSet"/> describes.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int GetValueRowOffset(SelectionSet selectionSet, Selection selection)
    {
        Debug.Assert(selection.Id > selectionSet.Id);
        return selection.Id - selectionSet.Id;
    }

    private void RegisterSource(SourceResultDocument source)
    {
        var count = _sourceCount;

        if (count > DbRow.MaxSourceDocumentId)
        {
            throw ThrowHelper.TooManySourceDocuments();
        }

        if (count == _sources.Length)
        {
            GrowSources();
        }

        source.Id = count;
        _sources[count] = source;
        _sourceCount = count + 1;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void GrowSources()
    {
        ObjectDisposedException.ThrowIf(_disposed == 1, this);

        var current = _sources;
        var grown = ArrayPool<SourceResultDocument>.Shared.Rent(
            current.Length == 0 ? InitialSourceCapacity : current.Length * 2);

        if (current.Length > 0)
        {
            current.AsSpan(0, _sourceCount).CopyTo(grown);
            ArrayPool<SourceResultDocument>.Shared.Return(current, clearArray: true);
        }

        _sources = grown;
    }

    private bool IsSourceRegistered(SourceResultDocument source)
        => Array.IndexOf(_sources, source, 0, _sourceCount) >= 0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void TrackValueReplacement(Cursor target)
    {
        var replacedTokenType = _metaDb.GetElementTokenType(target, resolveReferences: false);

        if (TrackValueReplacement(replacedTokenType))
        {
            _metaDb.ClearSharedFormattedBit(target);
        }
    }

    // Counts the replacement of a value. Returns true when the caller must stop the object of
    // the value from sharing its formatted JSON.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TrackValueReplacement(ElementTokenType replacedTokenType)
    {
        // An object that shares its formatted JSON has no empty slot.
        if (replacedTokenType is ElementTokenType.None)
        {
            return false;
        }

        _valueVersion++;

        if (replacedTokenType
            is ElementTokenType.Reference or ElementTokenType.StartObject or ElementTokenType.StartArray)
        {
            _layoutVersion++;
            _shapeVersion++;
        }

        return _hasSharedFormattedObjects;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private Cursor WriteStartArray(Cursor parent, int length = 0)
        => _metaDb.AppendStartArray(parent.Value, length, ElementFlags.None);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void WriteEndArray() => _metaDb.AppendEndArray();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void WriteEmptyValue(Cursor parent) => _metaDb.AppendNull(parent.Value);

    private static void CheckExpectedType(ElementTokenType expected, ElementTokenType actual)
    {
        if (expected != actual)
        {
            throw new ArgumentOutOfRangeException($"Expected '{expected}' but found '{actual}'.");
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _metaDb.Dispose();

        var sources = _sources;
        _sources = [];
        _sourceCount = 0;

        if (sources.Length > 0)
        {
            ArrayPool<SourceResultDocument>.Shared.Return(sources, clearArray: true);
        }
    }
}
