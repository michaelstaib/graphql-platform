using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace HotChocolate.Fusion.Text.Json;

public sealed partial class CompositeResultDocument
{
    /// <summary>
    /// Resolves the objects at <paramref name="cursors"/> to the first rows of objects that a
    /// selection set describes and writes one entry per cursor to <paramref name="objects"/>.
    /// </summary>
    /// <returns>
    /// <c>true</c> if every cursor refers to an object with a selection set; otherwise, <c>false</c>.
    /// </returns>
    internal bool TryGetSelectionSetObjects(ReadOnlySpan<int> cursors, Span<SelectionSetObject> objects)
    {
        objects = objects[..cursors.Length];
        var rows = new MetaDb.RowReader(in _metaDb);

        for (var i = 0; i < cursors.Length; i++)
        {
            var startCursor = new Cursor(cursors[i]);
            ref var row = ref rows.GetValueRow(ref startCursor);
            var selectionAndFlags = DbRow.ReadSelectionAndFlags(ref row);

            if (DbRow.ReadTokenType(ref row) is not ElementTokenType.StartObject
                || DbRow.ReadOperationReferenceType(selectionAndFlags) is not OperationReferenceType.SelectionSet)
            {
                return false;
            }

            objects[i] = new SelectionSetObject(
                startCursor,
                DbRow.ReadOperationReferenceId(selectionAndFlags),
                (DbRow.ReadFlags(selectionAndFlags) & ElementFlags.Invalidated) == ElementFlags.Invalidated,
                equalTargetIndex: i);
        }

        return true;
    }

    // Not inlined: a lookup asks this once per producer unless a leaf of a target is unset.
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal bool AreLeafRowsPopulated(Cursor startCursor, ReadOnlySpan<int> rowOffsets)
        => _metaDb.AreLeafRowsPopulated(startCursor, rowOffsets);

    /// <summary>
    /// Lets the object at <paramref name="expectedTarget"/>, which
    /// <paramref name="referenceSlot"/> refers to, share the formatted JSON of the object at
    /// <paramref name="canonicalStart"/> until one of its values is replaced.
    /// <paramref name="rows"/> and <paramref name="canonicalRows"/> must read the rows of this
    /// document.
    /// </summary>
    /// <returns>
    /// <c>true</c> if the values at <paramref name="otherLeafRowOffsets"/> are the same in both
    /// objects; otherwise, <c>false</c> and nothing is shared.
    /// </returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryShareLeafEntity(
        ref MetaDb.RowReader rows,
        ref MetaDb.RowReader canonicalRows,
        Cursor referenceSlot,
        Cursor expectedTarget,
        Cursor canonicalStart,
        scoped ReadOnlySpan<int> otherLeafRowOffsets)
    {
        if (!_metaDb.TryShareLeafEntity(
            ref rows,
            ref canonicalRows,
            referenceSlot,
            expectedTarget,
            canonicalStart,
            otherLeafRowOffsets))
        {
            return false;
        }

        _hasSharedFormattedObjects = true;
        return true;
    }

    internal MetaDb.RowReader CreateRowReader() => new(in _metaDb);

    internal RawLeafValueReader CreateRawLeafValueReader() => new(this);

    /// <summary>
    /// Reads raw leaf values across repeated lookups while caching the last metadata and source
    /// data chunks.
    /// </summary>
    internal ref struct RawLeafValueReader
    {
        private readonly CompositeResultDocument _document;
        private ref byte _metaChunk;
        private int _metaChunkIndex;
        private int _metaChunkRows;
        private ref byte _sourceChunk;
        private int _sourceDocumentId;
        private int _sourceChunkIndex;
        private int _sourceChunkLength;

        internal RawLeafValueReader(CompositeResultDocument document)
        {
            _document = document;
            _metaChunk = ref Unsafe.NullRef<byte>();
            _metaChunkIndex = -1;
            _metaChunkRows = 0;
            _sourceChunk = ref Unsafe.NullRef<byte>();
            _sourceDocumentId = -1;
            _sourceChunkIndex = -1;
            _sourceChunkLength = 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool TryGetRawLeafValue(
            Cursor startCursor,
            int rowOffset,
            out ElementTokenType tokenType,
            out ReadOnlySpan<byte> value)
        {
            ref var rowRef = ref GetMetaRow(startCursor, rowOffset);
            var sourceAndType = Unsafe.ReadUnaligned<int>(
                ref Unsafe.Add(ref rowRef, DbRow.SourceAndTypeOffset));
            tokenType = DbRow.ReadTokenType(sourceAndType);

            switch (tokenType)
            {
                case ElementTokenType.String or ElementTokenType.Number:
                    var selectionAndFlags = Unsafe.ReadUnaligned<int>(
                        ref Unsafe.Add(ref rowRef, DbRow.SelectionAndFlagsOffset));

                    if ((DbRow.ReadFlags(selectionAndFlags) & ElementFlags.SourceResult) != ElementFlags.SourceResult)
                    {
                        value = default;
                        return false;
                    }

                    var location = DbRow.ReadLocationOrRows(
                        Unsafe.ReadUnaligned<int>(ref Unsafe.Add(ref rowRef, DbRow.LocationOrRowsOffset)));
                    var size = DbRow.ReadSizeOrLength(
                        Unsafe.ReadUnaligned<int>(ref Unsafe.Add(ref rowRef, DbRow.SizeOffset)));
                    var sourceDocumentId = DbRow.ReadSourceDocumentId(sourceAndType);
                    var dataOffset = GetSourceOffset(sourceDocumentId, location);

                    if (dataOffset + size <= _sourceChunkLength)
                    {
                        value = MemoryMarshal.CreateReadOnlySpan(
                            ref Unsafe.Add(ref _sourceChunk, dataOffset),
                            size);
                        return true;
                    }

                    value = _document._sources[sourceDocumentId].ReadRawValue(location, size);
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
        /// Reads a source result string or number of at most eight raw bytes at
        /// <paramref name="rowOffset"/> of the object at <paramref name="startCursor"/>.
        /// <paramref name="value"/> holds the bytes, the first one lowest and zeros after the last.
        /// </summary>
        /// <returns>
        /// <c>false</c> if the value has to be read by <see cref="TryGetRawLeafValue"/>.
        /// </returns>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool TryGetShortRawLeafValue(
            Cursor startCursor,
            int rowOffset,
            out ElementTokenType tokenType,
            out int length,
            out ulong value)
        {
            if (BitConverter.IsLittleEndian)
            {
                ref var row = ref GetMetaRow(startCursor, rowOffset);
                var sourceAndType = Unsafe.ReadUnaligned<int>(
                    ref Unsafe.Add(ref row, DbRow.SourceAndTypeOffset));
                tokenType = DbRow.ReadTokenType(sourceAndType);
                var flags = DbRow.ReadFlags(DbRow.ReadSelectionAndFlags(ref row));
                length = DbRow.ReadSizeOrLength(
                    Unsafe.ReadUnaligned<int>(ref Unsafe.Add(ref row, DbRow.SizeOffset)));

                if (tokenType is ElementTokenType.String or ElementTokenType.Number
                    && (flags & ElementFlags.SourceResult) == ElementFlags.SourceResult
                    && length is >= 1 and <= sizeof(ulong))
                {
                    var location = DbRow.ReadLocationOrRows(ref row);
                    var sourceDocumentId = DbRow.ReadSourceDocumentId(sourceAndType);
                    var dataOffset = GetSourceOffset(sourceDocumentId, location);

                    // One read of eight bytes covers every length, the mask drops the bytes after
                    // the value. A value in the last bytes of its chunk is left to the caller.
                    if (dataOffset + sizeof(ulong) <= _sourceChunkLength)
                    {
                        value = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref _sourceChunk, dataOffset))
                            & (ulong.MaxValue >> ((sizeof(ulong) - length) * 8));
                        return true;
                    }
                }
            }

            tokenType = default;
            length = 0;
            value = 0;
            return false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private ref byte GetMetaRow(Cursor startCursor, int rowOffset)
        {
            var row = startCursor.Row + rowOffset;

            if (startCursor.Chunk == _metaChunkIndex && (uint)row < (uint)_metaChunkRows)
            {
                return ref Unsafe.Add(ref _metaChunk, row * DbRow.Size);
            }

            return ref LoadMetaRow(startCursor, rowOffset);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private ref byte LoadMetaRow(Cursor startCursor, int rowOffset)
        {
            var cursor = startCursor + rowOffset;
            _metaChunk = ref _document._metaDb.GetChunk(cursor.Chunk, out var length);
            _metaChunkRows = length / DbRow.Size;
            _metaChunkIndex = cursor.Chunk;
            return ref Unsafe.Add(ref _metaChunk, cursor.ByteOffset);
        }

        // Selects the source chunk and returns the offset within it.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private int GetSourceOffset(int sourceDocumentId, int location)
        {
            var chunkIndex = SourceResultDocument.GetDataChunkIndex(location);

            if (sourceDocumentId != _sourceDocumentId || chunkIndex != _sourceChunkIndex)
            {
                LoadSourceChunk(sourceDocumentId, chunkIndex);
            }

            return SourceResultDocument.GetDataChunkOffset(location);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void LoadSourceChunk(int sourceDocumentId, int chunkIndex)
        {
            _sourceChunk = ref _document._sources[sourceDocumentId]
                .GetDataChunk(chunkIndex, out _sourceChunkLength);
            _sourceDocumentId = sourceDocumentId;
            _sourceChunkIndex = chunkIndex;
        }
    }

    /// <summary>
    /// The first row of an object that a selection set describes, the ID of that selection set,
    /// whether the object is invalidated and the producer that was found for the object.
    /// </summary>
    internal struct SelectionSetObject(
        Cursor startCursor,
        int selectionSetId,
        bool isInvalidated,
        int equalTargetIndex)
    {
        // The sign bit marks an invalidated object. Selection set IDs are never negative.
        private readonly int _idAndInvalidated =
            isInvalidated ? selectionSetId | int.MinValue : selectionSetId;

        public readonly Cursor StartCursor = startCursor;

        /// <summary>
        /// The index of the producer that fills the object, or <c>-1</c> if the object has no key.
        /// </summary>
        public int ProducerIndex = equalTargetIndex;

        /// <summary>
        /// The index of the first object that is known to have the same key, or the index of the
        /// object itself. It is replaced once <see cref="ProducerIndex"/> is set.
        /// </summary>
        public int EqualTargetIndex
        {
            readonly get => ProducerIndex;
            set => ProducerIndex = value;
        }

        public readonly int SelectionSetId => _idAndInvalidated & int.MaxValue;

        /// <summary>
        /// Whether a producer was found for the object and the object is not invalidated.
        /// </summary>
        public readonly bool IsFillable => (_idAndInvalidated | ProducerIndex) >= 0;
    }
}
