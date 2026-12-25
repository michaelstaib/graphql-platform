using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Encodings.Web;
using System.Text.Json;
using HotChocolate.Execution;
using HotChocolate.Fusion.Execution.Nodes;
using HotChocolate.Text.Json;

namespace HotChocolate.Fusion.Text.Json;

public sealed partial class CompositeResultDocument : IRawJsonFormatter
{
    public void WriteDataTo(JsonWriter jsonWriter)
    {
        if (HasNullMarkers)
        {
            var formatter = new NullMarkerRawJsonFormatter(this, jsonWriter);
            formatter.Write();
        }
        else if (MinimizedRawJsonFormatter.CanWrite(jsonWriter))
        {
            var formatter = new MinimizedRawJsonFormatter(this, useNameTables: true);
            formatter.Write(jsonWriter);
        }
        else
        {
            var formatter = new RawJsonFormatter(this, jsonWriter);
            formatter.Write();
        }
    }

    internal readonly ref struct RawJsonFormatter(CompositeResultDocument document, JsonWriter writer)
    {
        public void Write()
        {
            var root = Cursor.CreateZero();
            var row = document._metaDb.Get(root);

            if (row.TokenType is ElementTokenType.Null
                || (ElementFlags.Invalidated & row.Flags) == ElementFlags.Invalidated)
            {
                writer.WriteNullValue();
            }
            else
            {
                WriteObject(root, row);
            }
        }

        public void WriteValue(Cursor cursor, DbRow row)
        {
            var tokenType = row.TokenType;

            // Inline reference resolution
            if (tokenType is ElementTokenType.Reference)
            {
                cursor = new Cursor(row.Location);
                row = document._metaDb.Get(cursor);
                tokenType = row.TokenType;
            }

            Debug.Assert(tokenType is not ElementTokenType.Reference);
            Debug.Assert(tokenType is not ElementTokenType.EndObject);
            Debug.Assert(tokenType is not ElementTokenType.EndArray);
            var isSourceResult = (ElementFlags.SourceResult & row.Flags) == ElementFlags.SourceResult;

            switch (tokenType)
            {
                case ElementTokenType.StartObject:
                    if (isSourceResult)
                    {
                        WriteSourceValue(row);
                    }
                    else
                    {
                        WriteObject(cursor, row);
                    }
                    break;

                case ElementTokenType.StartArray:
                    if (isSourceResult)
                    {
                        WriteSourceValue(row);
                    }
                    else
                    {
                        WriteArray(cursor, row);
                    }
                    break;

                case ElementTokenType.None:
                case ElementTokenType.Null:
                    writer.WriteNullValue();
                    break;

                case ElementTokenType.True:
                    writer.WriteBooleanValue(true);
                    break;

                case ElementTokenType.False:
                    writer.WriteBooleanValue(false);
                    break;

                case ElementTokenType.String:
                    if (isSourceResult)
                    {
                        document._sources[row.SourceDocumentId]
                            .WriteRawStringValueTo(writer, row.Location, row.SizeOrLength);
                    }
                    else
                    {
                        writer.WriteStringValue(document.ReadRawValue(row), skipEscaping: true);
                    }
                    break;

                case ElementTokenType.Number:
                    if (isSourceResult)
                    {
                        document._sources[row.SourceDocumentId]
                            .WriteRawNumberValueTo(writer, row.Location, row.SizeOrLength);
                    }
                    else
                    {
                        writer.WriteNumberValue(document.ReadRawValue(row));
                    }
                    break;

                default:
                    throw new NotSupportedException();
            }
        }

        private void WriteSourceValue(DbRow row)
        {
            var sourceDocument = document._sources[row.SourceDocumentId];
            // Reconstruct the source cursor from stored Location (Chunk) and SizeOrLength (Row)
            var sourceCursor = SourceResultDocument.Cursor.From(row.Location, row.SizeOrLength);
            var formatter = new SourceResultDocument.RawJsonFormatter(sourceDocument, writer);
            formatter.WriteValue(sourceCursor);
        }

        private void WriteObject(Cursor start, DbRow startRow)
        {
            Debug.Assert(startRow.TokenType is ElementTokenType.StartObject);

            var remainingRows = startRow.NumberOfRows - 1;
            var operation = document._operation;

            writer.WriteStartObject();

            if (remainingRows == 0)
            {
                writer.WriteEndObject();
                return;
            }

            var reader = document._metaDb.CreateSequentialReader(start + 1);

            while (remainingRows > 0)
            {
                var row = reader.PeekRow();

                if ((row.Flags & (ElementFlags.IsInternal | ElementFlags.IsExcluded)) == ElementFlags.None)
                {
                    writer.WritePropertyName(
                        operation
                            .GetSelectionById(row.OperationReferenceId)
                            .Utf8ResponseName);

                    WriteValue(reader.Cursor, row);
                }

                remainingRows--;

                if (remainingRows > 0)
                {
                    reader.Advance(1);
                }
            }

            writer.WriteEndObject();
        }

        private void WriteArray(Cursor start, DbRow startRow)
        {
            Debug.Assert(startRow.TokenType is ElementTokenType.StartArray);

            var remainingRows = startRow.NumberOfRows - 1;

            writer.WriteStartArray();

            if (remainingRows == 0)
            {
                writer.WriteEndArray();
                return;
            }

            var reader = document._metaDb.CreateSequentialReader(start + 1);

            while (remainingRows > 0)
            {
                WriteValue(reader.Cursor, reader.PeekRow());
                remainingRows--;

                if (remainingRows > 0)
                {
                    reader.Advance(1);
                }
            }

            writer.WriteEndArray();
        }
    }

    /// <summary>
    /// Writes the document as minimized JSON directly into the buffer of a
    /// <see cref="JsonWriter"/> that neither indents nor omits nulls.
    /// </summary>
    internal ref struct MinimizedRawJsonFormatter
    {
        private const int NoChunk = -1;
        private const int SourceChunkCacheSize = 16;
        private const int SharedCacheBytesCapacity = 4096;
        private const int SharedCacheEntryCapacity = 16;
        private const int SourceResultFlag = (int)ElementFlags.SourceResult << DbRow.FlagsShift;
        private const int SkippedPropertyFlags =
            (int)(ElementFlags.IsInternal | ElementFlags.IsExcluded) << DbRow.FlagsShift;

        private readonly CompositeResultDocument _document;

        // The name tables of the operation by the ID of their selection set, or null when the
        // property names of every object are resolved from its property rows.
        private readonly byte[]?[]? _propertyNamesById;

        // The chunk of metadata rows that was read last.
        private ref byte _rowChunk;
        private int _rowChunkIndex;
        private int _rowChunkLength;

        // The most recently read data chunks. The low bits of a source document ID select the slot.
        private SourceChunkCache _sourceChunks;

        // Stack-backed cache of formatted JSON for leaf objects shared across multiple references.
        private readonly Span<byte> _sharedCacheBytes;
        private readonly Span<SharedObjectCacheEntry> _sharedCacheEntries;
        private int _sharedCacheBytePosition;
        private int _sharedCacheEntryCount;

        /// <summary>
        /// Initializes a new formatter for <paramref name="document"/>. When
        /// <paramref name="useNameTables"/> is <c>false</c>, the property names of every object
        /// are resolved from its property rows.
        /// </summary>
        public MinimizedRawJsonFormatter(CompositeResultDocument document, bool useNameTables)
            : this(document, useNameTables ? document._operation.PropertyNamesById : null, [], [])
        {
        }

        private MinimizedRawJsonFormatter(
            CompositeResultDocument document,
            byte[]?[]? propertyNamesById,
            Span<byte> sharedCacheBytes,
            Span<SharedObjectCacheEntry> sharedCacheEntries)
        {
            _document = document;
            _propertyNamesById = propertyNamesById;
            _rowChunkIndex = NoChunk;
            _sourceChunks = default;
            _sharedCacheBytes = sharedCacheBytes;
            _sharedCacheEntries = sharedCacheEntries;
            _sharedCacheBytePosition = 0;
            _sharedCacheEntryCount = 0;
        }

        public static bool CanWrite(JsonWriter writer)
        {
            var options = writer.Options;

            // Response names are GraphQL names, which these encoders never escape.
            return !options.Indented
                && writer.NullIgnoreCondition is JsonNullIgnoreCondition.None
                && (options.Encoder is null
                    || ReferenceEquals(options.Encoder, JavaScriptEncoder.UnsafeRelaxedJsonEscaping)
                    || ReferenceEquals(options.Encoder, JavaScriptEncoder.Default));
        }

        public void Write(JsonWriter writer)
        {
            Debug.Assert(CanWrite(writer));

            var root = Cursor.CreateZero();
            var row = _document._metaDb.Get(root);

            if (row.TokenType is ElementTokenType.Null
                || (ElementFlags.Invalidated & row.Flags) == ElementFlags.Invalidated)
            {
                writer.WriteNullValue();
                return;
            }

            if (_document._hasSharedFormattedObjects)
            {
                Span<byte> sharedCacheBytes = stackalloc byte[SharedCacheBytesCapacity];
                Span<SharedObjectCacheEntry> sharedCacheEntries =
                    stackalloc SharedObjectCacheEntry[SharedCacheEntryCapacity];
                var cached = new MinimizedRawJsonFormatter(
                    _document,
                    _propertyNamesById,
                    sharedCacheBytes,
                    sharedCacheEntries);
                cached.WriteCore(writer, root);
                return;
            }

            WriteCore(writer, root);
        }

        private void WriteCore(JsonWriter writer, Cursor root)
        {
            var maxDepth = writer.Options.MaxDepth == 0 ? 64 : writer.Options.MaxDepth;

            writer.WriteRawValueStart([]);
            var emitter = new MinimizedJsonEmitter(writer.InnerWriter, writer.CurrentDepth, maxDepth);
            WriteObject(ref emitter, ref GetRow(root));
            emitter.Flush();
            writer.WriteRawValueEnd(JsonTokenType.EndObject);
        }

        private void WriteValue(ref MinimizedJsonEmitter emitter, DbRow row)
        {
            var isSourceResult = (ElementFlags.SourceResult & row.Flags) == ElementFlags.SourceResult;

            switch (row.TokenType)
            {
                case ElementTokenType.Reference:
                    WriteReferencedRow(
                        ref emitter,
                        ref GetRow(new Cursor(row.Location)),
                        row.SizeOrLength);
                    break;

                // An object or array of the document itself is written from the reference to it.
                case ElementTokenType.StartObject or ElementTokenType.StartArray
                    when isSourceResult:
                    WriteSourceValue(ref emitter, row);
                    break;

                case ElementTokenType.None:
                case ElementTokenType.Null:
                    emitter.WriteRawValue(JsonConstants.NullValue);
                    break;

                case ElementTokenType.True:
                    emitter.WriteRawValue(JsonConstants.TrueValue);
                    break;

                case ElementTokenType.False:
                    emitter.WriteRawValue(JsonConstants.FalseValue);
                    break;

                case ElementTokenType.String:
                    if (isSourceResult)
                    {
                        _document._sources[row.SourceDocumentId]
                            .WriteRawStringValueTo(ref emitter, row.Location, row.SizeOrLength);
                    }
                    else
                    {
                        emitter.WriteStringValue(_document.ReadRawValue(row));
                    }
                    break;

                case ElementTokenType.Number:
                    if (isSourceResult)
                    {
                        _document._sources[row.SourceDocumentId]
                            .WriteRawNumberValueTo(ref emitter, row.Location, row.SizeOrLength);
                    }
                    else
                    {
                        emitter.WriteRawValue(_document.ReadRawValue(row));
                    }
                    break;

                default:
                    throw new NotSupportedException();
            }
        }

        private void WriteSourceValue(ref MinimizedJsonEmitter emitter, DbRow row)
        {
            var sourceDocument = _document._sources[row.SourceDocumentId];
            var sourceCursor = SourceResultDocument.Cursor.From(row.Location, row.SizeOrLength);
            sourceDocument.WriteValueTo(ref emitter, sourceCursor);
        }

        /// <summary>
        /// Writes the object whose first row is <paramref name="rows"/>. The row must lie in the
        /// chunk that was read last.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private void WriteObject(ref MinimizedJsonEmitter emitter, ref byte rows)
        {
            Debug.Assert(
                DbRow.ReadTokenType(ReadInt32(ref rows, DbRow.SourceAndTypeOffset))
                    is ElementTokenType.StartObject);

            var propertyNamesById = _propertyNamesById;
            var numberOfRows = DbRow.ReadLocationOrRows(
                ReadInt32(ref rows, DbRow.LocationOrRowsOffset));
            var selectionSetAndFlags = ReadInt32(ref rows, DbRow.SelectionAndFlagsOffset);

            // The name table of a selection set describes an object whose rows lie in one chunk
            // and whose row count is the one the object template of the selection set writes.
            // Every other object resolves its property names from its property rows.
            if (propertyNamesById is null
                || !IsWithinRowChunk(ref rows, numberOfRows)
                || DbRow.ReadOperationReferenceType(selectionSetAndFlags)
                    is not OperationReferenceType.SelectionSet)
            {
                WriteObjectSequential(ref emitter, ref rows);
                return;
            }

            var names = propertyNamesById[DbRow.ReadOperationReferenceId(selectionSetAndFlags)];

            if (names is null || PropertyNameTable.GetRowCount(names) != numberOfRows)
            {
                WriteObjectSequential(ref emitter, ref rows);
                return;
            }

            emitter.WriteStartObject();

            ref var entry = ref Unsafe.Add(
                ref MemoryMarshal.GetArrayDataReference(names),
                PropertyNameTable.HeaderSize);
            ref var end = ref Unsafe.Add(ref rows, numberOfRows * DbRow.Size);
            ref var propertyRow = ref Unsafe.Add(ref rows, DbRow.Size);

            for (;
                Unsafe.IsAddressLessThan(ref propertyRow, ref end);
                propertyRow = ref Unsafe.Add(ref propertyRow, DbRow.Size),
                entry = ref Unsafe.Add(ref entry, PropertyNameTable.EntrySize))
            {
                var selectionAndFlags = ReadInt32(ref propertyRow, DbRow.SelectionAndFlagsOffset);

                // A property row whose slot metadata still matches what the object template wrote
                // names the selection of its table entry. The entry of an internal selection and
                // of a name that does not fit matches no row.
                if ((selectionAndFlags & DbRow.PreserveSlotMask) == ReadInt32(ref entry, 0))
                {
                    var sourceAndType = ReadInt32(ref propertyRow, DbRow.SourceAndTypeOffset);
                    var tokenType = DbRow.ReadTokenType(sourceAndType);

                    if (tokenType is ElementTokenType.Reference)
                    {
                        WritePropertyName(ref emitter, ref entry);
                        WriteReferencedValue(ref emitter, ref propertyRow);
                        continue;
                    }

                    ref var value = ref GetValueBlock(
                        ref propertyRow,
                        selectionAndFlags,
                        tokenType,
                        DbRow.ReadSourceDocumentId(sourceAndType),
                        out var valueLength);

                    if (!Unsafe.IsNullRef(ref value)
                        && emitter.TryWriteSeparatedProperty(
                            ref Unsafe.Add(ref entry, PropertyNameTable.TokenOffset),
                            ReadInt32(ref entry, PropertyNameTable.LengthOffset),
                            ref value,
                            valueLength))
                    {
                        continue;
                    }

                    WritePropertyName(ref emitter, ref entry);
                }
                else if (!TryWritePropertyName(ref emitter, selectionAndFlags))
                {
                    continue;
                }

                WritePropertyValue(ref emitter, ref propertyRow);
            }

            emitter.WriteEndObject();
        }

        /// <summary>
        /// Writes the name token of the entry of a <see cref="PropertyNameTable"/> at
        /// <paramref name="entry"/>.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void WritePropertyName(ref MinimizedJsonEmitter emitter, ref byte entry)
        {
            emitter.EnsureBlock();
            emitter.WriteSeparatedPropertyName(
                ref Unsafe.Add(ref entry, PropertyNameTable.TokenOffset),
                ReadInt32(ref entry, PropertyNameTable.LengthOffset));
        }

        /// <summary>
        /// Writes the name of the property whose property row holds
        /// <paramref name="selectionAndFlags"/>.
        /// </summary>
        /// <returns>
        /// <c>false</c> if the property is internal or excluded and nothing was written;
        /// otherwise, <c>true</c>.
        /// </returns>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private readonly bool TryWritePropertyName(ref MinimizedJsonEmitter emitter, int selectionAndFlags)
        {
            if ((selectionAndFlags & SkippedPropertyFlags) != 0)
            {
                return false;
            }

            var selection = _document._operation.GetSelectionById(
                DbRow.ReadOperationReferenceId(selectionAndFlags));
            emitter.WritePropertyName(
                selection.PaddedUtf8JsonPropertyName,
                selection.Utf8JsonPropertyNameLength);
            return true;
        }

        /// <summary>
        /// Writes the value in the property row at <paramref name="propertyRow"/>.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private void WritePropertyValue(ref MinimizedJsonEmitter emitter, ref byte propertyRow)
        {
            // The row is copied here, so that the property loop of WriteObject holds no copy.
            WriteElementValue(ref emitter, Unsafe.ReadUnaligned<DbRow>(ref propertyRow));
        }

        /// <summary>
        /// Gets a reference to the raw JSON of the leaf value in the row at
        /// <paramref name="valueRow"/> when that JSON is written as it is, its data chunk was read
        /// before, and the complete blocks covering the value are readable; otherwise, a null
        /// reference.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private ref byte GetValueBlock(
            ref byte valueRow,
            int selectionAndFlags,
            ElementTokenType tokenType,
            int sourceDocumentId,
            out int length)
        {
            if (tokenType is ElementTokenType.String or ElementTokenType.Number)
            {
                if ((selectionAndFlags & SourceResultFlag) != 0)
                {
                    ref var chunk =
                        ref _sourceChunks[sourceDocumentId & (SourceChunkCacheSize - 1)];
                    var buffer = chunk.Buffer;
                    var size = DbRow.ReadSizeOrLength(ReadInt32(ref valueRow, DbRow.SizeOffset));
                    var location = DbRow.ReadLocationOrRows(ReadInt32(ref valueRow, DbRow.LocationOrRowsOffset));
                    var offset = location - chunk.Location;

                    // The offset of a location in another chunk is negative or beyond this chunk.
                    if (size is > 0 and <= MinimizedJsonEmitter.MaxInlineValueLength
                        && chunk.SourceDocumentId == sourceDocumentId
                        && (ulong)(uint)offset + (uint)MinimizedJsonEmitter.GetBlockLength(size)
                            <= (uint)chunk.Length
                        && buffer is not null)
                    {
                        ref var value = ref Unsafe.Add(
                            ref MemoryMarshal.GetArrayDataReference(buffer),
                            chunk.Offset + offset);

                        if (tokenType is ElementTokenType.Number || value == JsonConstants.Quote)
                        {
                            length = size;
                            return ref value;
                        }
                    }
                }
            }
            else if (tokenType is ElementTokenType.True)
            {
                length = JsonConstants.TrueValue.Length;
                return ref MinimizedJsonEmitter.TrueBlock;
            }
            else if (tokenType is ElementTokenType.False)
            {
                length = JsonConstants.FalseValue.Length;
                return ref MinimizedJsonEmitter.FalseBlock;
            }
            else if (tokenType is ElementTokenType.Null or ElementTokenType.None)
            {
                length = JsonConstants.NullValue.Length;
                return ref MinimizedJsonEmitter.NullBlock;
            }

            length = 0;
            return ref Unsafe.NullRef<byte>();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void WriteObjectSequential(ref MinimizedJsonEmitter emitter, ref byte rows)
        {
            var start = GetCursor(ref rows);
            var remainingRows =
                DbRow.ReadLocationOrRows(ReadInt32(ref rows, DbRow.LocationOrRowsOffset)) - 1;

            emitter.WriteStartObject();

            if (remainingRows > 0)
            {
                var operation = _document._operation;
                var reader = _document._metaDb.CreateSequentialReader(start + 1);

                while (true)
                {
                    var row = reader.PeekRow();

                    if ((row.Flags & (ElementFlags.IsInternal | ElementFlags.IsExcluded)) == ElementFlags.None)
                    {
                        var selection = operation.GetSelectionById(row.OperationReferenceId);
                        emitter.WritePropertyName(
                            selection.PaddedUtf8JsonPropertyName,
                            selection.Utf8JsonPropertyNameLength);

                        WriteElementValue(ref emitter, row);
                    }

                    if (--remainingRows == 0)
                    {
                        break;
                    }

                    reader.Advance(1);
                }
            }

            emitter.WriteEndObject();
        }

        /// <summary>
        /// Writes the array whose first row is <paramref name="rows"/>. The row must lie in the
        /// chunk that was read last.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private void WriteArray(ref MinimizedJsonEmitter emitter, ref byte rows)
        {
            Debug.Assert(
                DbRow.ReadTokenType(ReadInt32(ref rows, DbRow.SourceAndTypeOffset))
                    is ElementTokenType.StartArray);

            var numberOfRows = DbRow.ReadLocationOrRows(
                ReadInt32(ref rows, DbRow.LocationOrRowsOffset));

            if (!IsWithinRowChunk(ref rows, numberOfRows))
            {
                WriteArraySequential(ref emitter, ref rows);
                return;
            }

            emitter.WriteStartArray();

            for (var i = 1; i < numberOfRows; i++)
            {
                ref var row = ref Unsafe.Add(ref rows, i * DbRow.Size);

                if (DbRow.ReadTokenType(ReadInt32(ref row, DbRow.SourceAndTypeOffset))
                    is ElementTokenType.Reference)
                {
                    WriteReferencedValue(ref emitter, ref row);
                    continue;
                }

                WriteDirectValue(ref emitter, Unsafe.ReadUnaligned<DbRow>(ref row));
            }

            emitter.WriteEndArray();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void WriteArraySequential(ref MinimizedJsonEmitter emitter, ref byte rows)
        {
            var start = GetCursor(ref rows);
            var remainingRows =
                DbRow.ReadLocationOrRows(ReadInt32(ref rows, DbRow.LocationOrRowsOffset)) - 1;

            emitter.WriteStartArray();

            if (remainingRows > 0)
            {
                var reader = _document._metaDb.CreateSequentialReader(start + 1);

                while (true)
                {
                    WriteElementValue(ref emitter, reader.PeekRow());

                    if (--remainingRows == 0)
                    {
                        break;
                    }

                    reader.Advance(1);
                }
            }

            emitter.WriteEndArray();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void WriteElementValue(ref MinimizedJsonEmitter emitter, DbRow row)
        {
            if (row.TokenType is ElementTokenType.Reference)
            {
                WriteReferencedRow(
                    ref emitter,
                    ref GetRow(new Cursor(row.Location)),
                    row.SizeOrLength);
                return;
            }

            WriteDirectValue(ref emitter, row);
        }

        // Writes the value of a row that is not a reference.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void WriteDirectValue(ref MinimizedJsonEmitter emitter, DbRow row)
        {
            Debug.Assert(row.TokenType is not ElementTokenType.Reference);

            switch (row.TokenType)
            {
                case ElementTokenType.String
                    when (ElementFlags.SourceResult & row.Flags) == ElementFlags.SourceResult:
                    if (TryGetSourceValue(row, out var stringValue))
                    {
                        emitter.WriteStringValue(stringValue, row.SizeOrLength);
                    }
                    else
                    {
                        _document._sources[row.SourceDocumentId]
                            .WriteRawStringValueTo(ref emitter, row.Location, row.SizeOrLength);
                    }
                    break;

                case ElementTokenType.Number
                    when (ElementFlags.SourceResult & row.Flags) == ElementFlags.SourceResult:
                    if (TryGetSourceValue(row, out var numberValue))
                    {
                        emitter.WriteRawValue(numberValue, row.SizeOrLength);
                    }
                    else
                    {
                        _document._sources[row.SourceDocumentId]
                            .WriteRawNumberValueTo(ref emitter, row.Location, row.SizeOrLength);
                    }
                    break;

                case ElementTokenType.True:
                    emitter.WriteRawValue(JsonConstants.TrueValue);
                    break;

                case ElementTokenType.False:
                    emitter.WriteRawValue(JsonConstants.FalseValue);
                    break;

                case ElementTokenType.None:
                case ElementTokenType.Null:
                    emitter.WriteRawValue(JsonConstants.NullValue);
                    break;

                default:
                    WriteValue(ref emitter, row);
                    break;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void WriteReferencedValue(ref MinimizedJsonEmitter emitter, ref byte referenceRow)
        {
            var location = DbRow.ReadLocationOrRows(
                ReadInt32(ref referenceRow, DbRow.LocationOrRowsOffset));
            ref var row = ref GetRow(new Cursor(location));

            WriteReferencedRow(
                ref emitter,
                ref row,
                DbRow.ReadSizeOrLength(ReadInt32(ref referenceRow, DbRow.SizeOffset)));
        }

        // Writes the value of a row that a reference points to. canonicalValue is the cursor value
        // of the object whose formatted JSON the object at the row shares, or zero.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void WriteReferencedRow(
            ref MinimizedJsonEmitter emitter,
            ref byte row,
            int canonicalValue)
        {
            if ((ReadInt32(ref row, DbRow.SelectionAndFlagsOffset) & SourceResultFlag) == 0)
            {
                switch (DbRow.ReadTokenType(ReadInt32(ref row, DbRow.SourceAndTypeOffset)))
                {
                    case ElementTokenType.StartObject:
                        if ((ReadInt32(ref row, DbRow.LocationOrRowsOffset)
                            & DbRow.SharedFormattedBit) != 0)
                        {
                            WriteSharedObject(ref emitter, ref row, canonicalValue);
                            return;
                        }

                        WriteObject(ref emitter, ref row);
                        return;

                    case ElementTokenType.StartArray:
                        WriteArray(ref emitter, ref row);
                        return;
                }
            }

            WriteValue(ref emitter, Unsafe.ReadUnaligned<DbRow>(ref row));
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void WriteSharedObject(
            ref MinimizedJsonEmitter emitter,
            ref byte row,
            int canonicalValue)
        {
            if (canonicalValue == 0)
            {
                canonicalValue = GetCursor(ref row).Value;
            }

            foreach (ref readonly var entry in _sharedCacheEntries[.._sharedCacheEntryCount])
            {
                if (entry.CanonicalValue == canonicalValue)
                {
                    emitter.CheckObjectDepth();
                    emitter.WriteRawValueBlocks(ref _sharedCacheBytes[entry.Offset], entry.Length);
                    return;
                }
            }

            WriteUncachedSharedObject(ref emitter, ref row, canonicalValue);
        }

        /// <summary>
        /// Writes the shared object whose first row is <paramref name="row"/> and caches its
        /// formatted JSON under <paramref name="canonicalValue"/> when the cache has room for it.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private void WriteUncachedSharedObject(
            ref MinimizedJsonEmitter emitter,
            ref byte row,
            int canonicalValue)
        {
            var entries = _sharedCacheEntries;
            var count = _sharedCacheEntryCount;

            if (count < entries.Length)
            {
                // A cached value is read in complete blocks, so only the complete blocks that
                // are left in the cache can hold it.
                var availableBytes = (_sharedCacheBytes.Length - _sharedCacheBytePosition)
                    & -MinimizedJsonEmitter.BlockSize;
                var spanGeneration = emitter.BeginValueCapture(out var captureStart);
                WriteObject(ref emitter, ref row);

                if (emitter.TryEndValueCapture(spanGeneration, captureStart, out var captured)
                    && captured.Length <= availableBytes)
                {
                    captured.CopyTo(_sharedCacheBytes[_sharedCacheBytePosition..]);
                    entries[count] = new SharedObjectCacheEntry(
                        canonicalValue,
                        _sharedCacheBytePosition,
                        captured.Length);
                    _sharedCacheBytePosition += captured.Length;
                    _sharedCacheEntryCount = count + 1;
                }

                return;
            }

            WriteObject(ref emitter, ref row);
        }

        private readonly struct SharedObjectCacheEntry(int canonicalValue, int offset, int length)
        {
            public readonly int CanonicalValue = canonicalValue;
            public readonly int Offset = offset;
            public readonly int Length = length;
        }

        /// <summary>
        /// Gets a reference to the row at <paramref name="cursor"/>, whose chunk becomes the one
        /// that was read last.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private ref byte GetRow(Cursor cursor)
        {
            if (cursor.Chunk != _rowChunkIndex)
            {
                return ref LoadRow(cursor);
            }

            return ref Unsafe.Add(ref _rowChunk, cursor.ByteOffset);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private ref byte LoadRow(Cursor cursor)
        {
            _rowChunk = ref _document._metaDb.GetChunk(cursor.Chunk, out _rowChunkLength);
            _rowChunkIndex = cursor.Chunk;
            return ref Unsafe.Add(ref _rowChunk, cursor.ByteOffset);
        }

        /// <summary>
        /// Gets the cursor of <paramref name="row"/>, which must lie in the chunk that was read
        /// last.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private readonly Cursor GetCursor(ref byte row)
            => Cursor.FromByteOffset(
                _rowChunkIndex,
                (int)Unsafe.ByteOffset(ref _rowChunk, ref row));

        /// <summary>
        /// Determines whether <paramref name="numberOfRows"/> rows from <paramref name="row"/> on
        /// lie in the chunk that was read last, which must be the chunk of the row.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private readonly bool IsWithinRowChunk(ref byte row, int numberOfRows)
            => (long)numberOfRows * DbRow.Size
                <= _rowChunkLength - Unsafe.ByteOffset(ref _rowChunk, ref row);

        /// <summary>
        /// Gets the data from the location of the source value in <paramref name="row"/> to
        /// the end of its chunk when the value lies within that chunk.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool TryGetSourceValue(DbRow row, out ReadOnlySpan<byte> buffer)
        {
            var sourceDocumentId = row.SourceDocumentId;
            ref var chunk = ref _sourceChunks[sourceDocumentId & (SourceChunkCacheSize - 1)];
            var offset = row.Location - chunk.Location;

            if (chunk.SourceDocumentId != sourceDocumentId || (uint)offset >= (uint)chunk.Length)
            {
                LoadSourceChunk(sourceDocumentId, row.Location);
                offset = row.Location - chunk.Location;
            }

            var available = chunk.Length - offset;

            if (row.SizeOrLength <= available)
            {
                buffer = MemoryMarshal.CreateReadOnlySpan(
                    ref Unsafe.Add(
                        ref MemoryMarshal.GetArrayDataReference(chunk.Buffer!),
                        chunk.Offset + offset),
                    available);
                return true;
            }

            buffer = default;
            return false;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void LoadSourceChunk(int sourceDocumentId, int location)
        {
            var chunkIndex = SourceResultDocument.GetDataChunkIndex(location);
            var segment = _document._sources[sourceDocumentId].GetDataSegment(chunkIndex);
            ref var chunk = ref _sourceChunks[sourceDocumentId & (SourceChunkCacheSize - 1)];
            chunk.Buffer = segment.Buffer;
            chunk.Offset = segment.Offset;
            chunk.Length = segment.Length;
            chunk.Location = SourceResultDocument.EncodeDataLocation(chunkIndex, 0);
            chunk.SourceDocumentId = sourceDocumentId;
        }

        [InlineArray(SourceChunkCacheSize)]
        private struct SourceChunkCache
        {
            private CachedSourceChunk _element;
        }

        // A slot that holds no chunk has the length zero.
        private struct CachedSourceChunk
        {
            public byte[]? Buffer;
            public int Offset;
            public int Length;

            // The location of the first byte of the chunk.
            public int Location;
            public int SourceDocumentId;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int ReadInt32(ref byte row, int offset)
            => Unsafe.ReadUnaligned<int>(ref Unsafe.Add(ref row, offset));
    }

    internal readonly ref struct NullMarkerRawJsonFormatter(
        CompositeResultDocument document,
        JsonWriter writer)
    {
        public void Write()
        {
            var root = Cursor.CreateZero();
            var row = document._metaDb.Get(root);

            if (row.IsNullMarker
                || row.TokenType is ElementTokenType.Null
                || (ElementFlags.Invalidated & row.Flags) is ElementFlags.Invalidated)
            {
                writer.WriteNullValue();
            }
            else
            {
                WriteObject(root, row);
            }
        }

        public void WriteValue(Cursor cursor, DbRow row)
        {
            if (row.IsNullMarker)
            {
                writer.WriteNullValue();
                return;
            }

            var tokenType = row.TokenType;

            // The null marker belongs to this logical value/reference. Resolve only after
            // checking it so another path that references the same object remains unaffected.
            if (tokenType is ElementTokenType.Reference)
            {
                cursor = new Cursor(row.Location);
                row = document._metaDb.Get(cursor);
                tokenType = row.TokenType;
            }

            Debug.Assert(tokenType is not ElementTokenType.Reference);
            Debug.Assert(tokenType is not ElementTokenType.EndObject);
            Debug.Assert(tokenType is not ElementTokenType.EndArray);
            var isSourceResult = (ElementFlags.SourceResult & row.Flags) is ElementFlags.SourceResult;

            switch (tokenType)
            {
                case ElementTokenType.StartObject:
                    if (isSourceResult)
                    {
                        WriteSourceValue(row);
                    }
                    else
                    {
                        WriteObject(cursor, row);
                    }
                    break;

                case ElementTokenType.StartArray:
                    if (isSourceResult)
                    {
                        WriteSourceValue(row);
                    }
                    else
                    {
                        WriteArray(cursor, row);
                    }
                    break;

                case ElementTokenType.None:
                case ElementTokenType.Null:
                    writer.WriteNullValue();
                    break;

                case ElementTokenType.True:
                    writer.WriteBooleanValue(true);
                    break;

                case ElementTokenType.False:
                    writer.WriteBooleanValue(false);
                    break;

                case ElementTokenType.String:
                    if (isSourceResult)
                    {
                        document._sources[row.SourceDocumentId]
                            .WriteRawStringValueTo(writer, row.Location, row.SizeOrLength);
                    }
                    else
                    {
                        writer.WriteStringValue(document.ReadRawValue(row), skipEscaping: true);
                    }
                    break;

                case ElementTokenType.Number:
                    if (isSourceResult)
                    {
                        document._sources[row.SourceDocumentId]
                            .WriteRawNumberValueTo(writer, row.Location, row.SizeOrLength);
                    }
                    else
                    {
                        writer.WriteNumberValue(document.ReadRawValue(row));
                    }
                    break;

                default:
                    throw new NotSupportedException();
            }
        }

        private void WriteSourceValue(DbRow row)
        {
            var sourceDocument = document._sources[row.SourceDocumentId];
            var sourceCursor = SourceResultDocument.Cursor.From(row.Location, row.SizeOrLength);
            var formatter = new SourceResultDocument.RawJsonFormatter(sourceDocument, writer);
            formatter.WriteValue(sourceCursor);
        }

        private void WriteObject(Cursor start, DbRow startRow)
        {
            Debug.Assert(startRow.TokenType is ElementTokenType.StartObject);

            var current = start + 1;
            var end = start + startRow.NumberOfRows;

            writer.WriteStartObject();

            while (current < end)
            {
                var row = document._metaDb.Get(current);
                Debug.Assert(row.OperationReferenceType is OperationReferenceType.Selection);

                if ((ElementFlags.IsInternal & row.Flags) is ElementFlags.IsInternal
                    || (ElementFlags.IsExcluded & row.Flags) is ElementFlags.IsExcluded)
                {
                    current++;
                    continue;
                }

                writer.WritePropertyName(
                    document._operation
                        .GetSelectionById(row.OperationReferenceId)
                        .Utf8ResponseName);

                WriteValue(current, row);
                current++;
            }

            writer.WriteEndObject();
        }

        private void WriteArray(Cursor start, DbRow startRow)
        {
            Debug.Assert(startRow.TokenType is ElementTokenType.StartArray);

            var current = start + 1;
            var end = start + startRow.NumberOfRows;

            writer.WriteStartArray();

            while (current < end)
            {
                var row = document._metaDb.Get(current);
                WriteValue(current, row);
                current++;
            }

            writer.WriteEndArray();
        }
    }
}
