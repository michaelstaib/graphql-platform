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

        for (var i = 0; i < cursors.Length; i++)
        {
            var startCursor = new Cursor(cursors[i]);
            var row = _metaDb.GetValue(ref startCursor);

            if (row.TokenType is not ElementTokenType.StartObject
                || row.OperationReferenceType is not OperationReferenceType.SelectionSet)
            {
                return false;
            }

            objects[i] = new SelectionSetObject(
                startCursor,
                row.OperationReferenceId,
                (row.Flags & ElementFlags.Invalidated) == ElementFlags.Invalidated);
        }

        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool AreLeafRowsPopulated(Cursor startCursor, ReadOnlySpan<int> rowOffsets)
        => _metaDb.AreLeafRowsPopulated(startCursor, rowOffsets);

    /// <summary>
    /// Points <paramref name="referenceSlot"/> to the object at <paramref name="canonicalStart"/>
    /// if both objects hold the same other leaf values. Values that were set at
    /// <paramref name="fieldRowOffsets"/> of the object the slot referred to count as replaced.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool TryShareLeafEntity(
        Cursor referenceSlot,
        Cursor expectedTarget,
        Cursor canonicalStart,
        ReadOnlySpan<int> fieldRowOffsets,
        ReadOnlySpan<int> otherLeafRowOffsets)
    {
        if (!_metaDb.TryShareLeafEntity(referenceSlot, expectedTarget, canonicalStart, otherLeafRowOffsets))
        {
            return false;
        }

        _hasSharedFormattedObjects = true;

        if (expectedTarget != canonicalStart)
        {
            foreach (var offset in fieldRowOffsets)
            {
                TrackValueReplacement(expectedTarget + offset);
            }
        }

        return true;
    }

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
        private ref byte _sourceChunk;
        private long _sourceKey;
        private int _sourceChunkLength;

        internal RawLeafValueReader(CompositeResultDocument document)
        {
            _document = document;
            _metaChunk = ref Unsafe.NullRef<byte>();
            _metaChunkIndex = -1;
            _sourceChunk = ref Unsafe.NullRef<byte>();
            _sourceKey = -1;
            _sourceChunkLength = 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool TryGetRawLeafValue(
            Cursor cursor,
            out ElementTokenType tokenType,
            out ReadOnlySpan<byte> value)
        {
            var chunkIndex = cursor.Chunk;

            if (chunkIndex != _metaChunkIndex)
            {
                LoadMetaChunk(chunkIndex);
            }

            ref var rowRef = ref Unsafe.Add(ref _metaChunk, cursor.ByteOffset);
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
                    var dataChunkIndex = SourceResultDocument.GetDataChunkIndex(location);
                    var key = ((long)dataChunkIndex << 32) | (uint)sourceDocumentId;

                    if (key != _sourceKey)
                    {
                        LoadSourceChunk(sourceDocumentId, dataChunkIndex, key);
                    }

                    var dataOffset = SourceResultDocument.GetDataChunkOffset(location);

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

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void LoadMetaChunk(int chunkIndex)
        {
            _metaChunk = ref _document._metaDb.GetChunk(chunkIndex, out _);
            _metaChunkIndex = chunkIndex;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void LoadSourceChunk(int sourceDocumentId, int dataChunkIndex, long key)
        {
            _sourceChunk = ref _document._sources[sourceDocumentId]
                .GetDataChunk(dataChunkIndex, out _sourceChunkLength);
            _sourceKey = key;
        }
    }

    /// <summary>
    /// The first row of an object that a selection set describes, the ID of that selection set,
    /// whether the object is invalidated and the producer that was found for the object.
    /// </summary>
    internal struct SelectionSetObject(Cursor startCursor, int selectionSetId, bool isInvalidated)
    {
        // The sign bit marks an invalidated object. Selection set IDs are never negative.
        private readonly int _idAndInvalidated =
            isInvalidated ? selectionSetId | int.MinValue : selectionSetId;

        public readonly Cursor StartCursor = startCursor;

        /// <summary>
        /// The index of the producer that fills the object, or <c>-1</c> if the object has no key.
        /// </summary>
        public int ProducerIndex;

        public readonly int SelectionSetId => _idAndInvalidated & int.MaxValue;

        public readonly bool IsInvalidated => _idAndInvalidated < 0;
    }
}
