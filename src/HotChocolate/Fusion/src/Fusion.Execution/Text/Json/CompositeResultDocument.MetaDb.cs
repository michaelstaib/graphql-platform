using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using HotChocolate.Buffers;
using static HotChocolate.Fusion.Text.Json.MetaDbEventSource;

namespace HotChocolate.Fusion.Text.Json;

public sealed partial class CompositeResultDocument
{
    internal struct MetaDb : IDisposable
    {
        private IMemoryArena _arena;
        private MemorySegment[] _chunks;
        private Cursor _next;
        // Byte capacity of the chunk _next currently points into. The geometric schedule derives it
        // from the chunk index, so it only changes when _next moves to a new chunk; appends compare
        // against this cached value instead of recomputing the shift each time.
        private int _chunkBytes;
        private bool _disposed;

        internal static MetaDb Create(IMemoryArena arena)
        {
            const int chunksNeeded = 4;
            var chunks = arena.RentSegmentTable(chunksNeeded);
            var log = Log;

            log.MetaDbCreated(2, Cursor.RowsPerChunkFor(0), 1);

            // Rent the first chunk now to avoid branching on first append. The document always
            // starts at chunk 0 (Size1K) and ramps up as it grows.
            var chunkBytes = 1 << (10 + (int)Cursor.ChunkSizeFor(0));
            chunks[0] = arena.RentDetached(chunkBytes);
            log.ChunkAllocated(2, 0);

            return new MetaDb
            {
                _arena = arena,
                _chunks = chunks,
                _next = Cursor.CreateZero(),
                _chunkBytes = chunkBytes
            };
        }

        public readonly Cursor NextCursor => _next;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal Cursor Append(
            ElementTokenType tokenType,
            int location = 0,
            int sizeOrLength = 0,
            int sourceDocumentId = 0,
            int parentRow = 0,
            int operationReferenceId = 0,
            OperationReferenceType operationReferenceType = OperationReferenceType.None,
            int numberOfRows = 0,
            ElementFlags flags = ElementFlags.None)
        {
            var (chunk, byteOffset, cursor) = ReserveRow();

            var row = new DbRow(
                tokenType,
                location,
                sizeOrLength,
                sourceDocumentId,
                parentRow,
                operationReferenceId,
                operationReferenceType,
                numberOfRows,
                flags);

            ref var dest = ref MemoryMarshal.GetArrayDataReference(chunk.Buffer);
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref dest, chunk.Offset + byteOffset), row);

            _next = cursor + 1;
            return cursor;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal Cursor AppendNull(int parentRow)
        {
            Debug.Assert(parentRow is >= 0 and <= 0x1FFFFFFF);

            var (chunk, byteOffset, cursor) = ReserveRow();

            ref var dest = ref MemoryMarshal.GetArrayDataReference(chunk.Buffer);
            ref var row = ref Unsafe.Add(ref dest, chunk.Offset + byteOffset);

            // int 0: parent cursor value (TokenType=None lives at off 16 and is zero here)
            Unsafe.WriteUnaligned(ref row, parentRow);
            // ints 1..4 stamped zero via a single 16-byte vector store
            // (off 16 = TokenType.None(0) for free)
            Vector128<byte>.Zero.StoreUnsafe(ref Unsafe.Add(ref row, 4));

            _next = cursor + 1;
            return cursor;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal Cursor AppendEmptyProperty(int parentRow, int selectionId, ElementFlags flags)
        {
            Debug.Assert(parentRow is >= 0 and <= 0x1FFFFFFF);
            Debug.Assert(selectionId is >= 0 and <= DbRow.OperationReferenceIdMask);
            Debug.Assert((int)flags is >= 0 and <= DbRow.FlagsMask);

            var (chunk, byteOffset, cursor) = ReserveRow();

            ref var dest = ref MemoryMarshal.GetArrayDataReference(chunk.Buffer);
            ref var row = ref Unsafe.Add(ref dest, chunk.Offset + byteOffset);

            // int 0: parent cursor value
            Unsafe.WriteUnaligned(ref row, parentRow);

            // int 1: selectionId + opRefType=Selection + flags
            Unsafe.WriteUnaligned(
                ref Unsafe.Add(ref row, 4),
                selectionId
                | ((int)OperationReferenceType.Selection << DbRow.OperationReferenceTypeShift)
                | (((int)flags & DbRow.FlagsMask) << DbRow.FlagsShift));

            // ints 2..4 must be zero (TokenType.None = 0, SourceDocumentId = 0)
            Unsafe.InitBlockUnaligned(ref Unsafe.Add(ref row, 8), 0, 12);

            _next = cursor + 1;
            return cursor;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal Cursor AppendStartObject(int parentRow, int selectionSetId, int propertyCount, ElementFlags flags)
        {
            Debug.Assert(parentRow is >= 0 and <= 0x1FFFFFFF);
            Debug.Assert(selectionSetId is >= 0 and <= DbRow.OperationReferenceIdMask);
            Debug.Assert(propertyCount is >= 0 and <= 0x1FFFFFFE); // room for count+1 in 29 bits
            Debug.Assert((int)flags is >= 0 and <= DbRow.FlagsMask);

            var (chunk, byteOffset, cursor) = ReserveRow();

            ref var dest = ref MemoryMarshal.GetArrayDataReference(chunk.Buffer);
            ref var row = ref Unsafe.Add(ref dest, chunk.Offset + byteOffset);

            // int 0: parent cursor value
            Unsafe.WriteUnaligned(ref row, parentRow);

            // int 1: selectionSetId + SelectionSet + flags
            Unsafe.WriteUnaligned(
                ref Unsafe.Add(ref row, 4),
                selectionSetId
                | ((int)OperationReferenceType.SelectionSet << DbRow.OperationReferenceTypeShift)
                | (((int)flags & DbRow.FlagsMask) << DbRow.FlagsShift));

            // int 2: sizeOrLength = property count
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref row, 8), propertyCount);

            // int 3: numberOfRows = count + 1 (1 row per property)
            Unsafe.WriteUnaligned(
                ref Unsafe.Add(ref row, 12),
                (propertyCount + 1) & 0x1FFFFFFF);

            // int 4: StartObject token (sourceDocumentId = 0)
            Unsafe.WriteUnaligned(
                ref Unsafe.Add(ref row, 16),
                DbRow.PackSourceAndType(ElementTokenType.StartObject, 0));

            _next = cursor + 1;
            return cursor;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal Cursor AppendStartArray(int parentRow, int length, ElementFlags flags)
        {
            Debug.Assert(parentRow is >= 0 and <= 0x1FFFFFFF);
            Debug.Assert(length is >= 0 and <= int.MaxValue);
            Debug.Assert((int)flags is >= 0 and <= DbRow.FlagsMask);

            var (chunk, byteOffset, cursor) = ReserveRow();

            ref var dest = ref MemoryMarshal.GetArrayDataReference(chunk.Buffer);
            ref var row = ref Unsafe.Add(ref dest, chunk.Offset + byteOffset);

            // int 0: parent cursor value
            Unsafe.WriteUnaligned(ref row, parentRow);

            // int 1: flags only (no OpRefId / no OpRefType for arrays)
            Unsafe.WriteUnaligned(
                ref Unsafe.Add(ref row, 4),
                ((int)flags & DbRow.FlagsMask) << DbRow.FlagsShift);

            // int 2: sizeOrLength = length
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref row, 8), length);

            // int 3: numberOfRows = length + 1
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref row, 12), (length + 1) & 0x1FFFFFFF);

            // int 4: StartArray token (sourceDocumentId = 0)
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref row, 16), DbRow.PackSourceAndType(ElementTokenType.StartArray, 0));

            _next = cursor + 1;
            return cursor;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal Cursor AppendEndObject()
        {
            var (chunk, byteOffset, cursor) = ReserveRow();

            ref var dest = ref MemoryMarshal.GetArrayDataReference(chunk.Buffer);
            ref var row = ref Unsafe.Add(ref dest, chunk.Offset + byteOffset);

            // int 0: no parent
            Unsafe.WriteUnaligned(ref row, 0);
            // ints 1..3 zeroed (int 4 is written directly below)
            Unsafe.InitBlockUnaligned(ref Unsafe.Add(ref row, 4), 0, 12);
            // int 4: EndObject token
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref row, 16), DbRow.PackSourceAndType(ElementTokenType.EndObject, 0));

            _next = cursor + 1;
            return cursor;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal Cursor AppendEndArray()
        {
            var (chunk, byteOffset, cursor) = ReserveRow();

            ref var dest = ref MemoryMarshal.GetArrayDataReference(chunk.Buffer);
            ref var row = ref Unsafe.Add(ref dest, chunk.Offset + byteOffset);

            // int 0: no parent
            Unsafe.WriteUnaligned(ref row, 0);
            // ints 1..3 zeroed (int 4 is written directly below)
            Unsafe.InitBlockUnaligned(ref Unsafe.Add(ref row, 4), 0, 12);
            // int 4: EndArray token
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref row, 16), DbRow.PackSourceAndType(ElementTokenType.EndArray, 0));

            _next = cursor + 1;
            return cursor;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void AppendNullRange(int parentRow, int count)
        {
            Debug.Assert(parentRow is >= 0 and <= 0x1FFFFFFF);
            Debug.Assert(count >= 0);

            if (count == 0)
            {
                return;
            }

            var next = _next;
            var byteOffset = next.ByteOffset;
            var bytesNeeded = count * DbRow.Size;

            // Fast path: all rows fit in the current chunk.
            if (byteOffset + bytesNeeded <= _chunkBytes
                && next.Chunk < _chunks.Length
                && _chunks[next.Chunk] is { Buffer: { } buffer } segment)
            {
                ref var dest = ref MemoryMarshal.GetArrayDataReference(buffer);
                ref var region = ref Unsafe.Add(ref dest, segment.Offset + byteOffset);

                // Zero the whole range once (off 16 = TokenType.None for free), then
                // stamp the parent cursor value into int 0 of each row.
                Unsafe.InitBlockUnaligned(ref region, 0, (uint)bytesNeeded);

                for (var i = 0; i < count; i++)
                {
                    Unsafe.WriteUnaligned(
                        ref Unsafe.Add(ref region, i * DbRow.Size),
                        parentRow);
                }

                _next = next + count;
                return;
            }

            // Slow path: crosses chunk boundary or chunk not yet rented.
            for (var i = 0; i < count; i++)
            {
                AppendNull(parentRow);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal Cursor AppendArrayBlock(int parentRow, int length)
        {
            ref var blockStart = ref TryAppendArrayBlock(parentRow, length, out var startCursor);

            return Unsafe.IsNullRef(ref blockStart)
                ? AppendArrayBlockSpanning(parentRow, length)
                : startCursor;
        }

        /// <summary>
        /// Appends an array row block when the current chunk has room for the block and one more
        /// row, and returns a reference to its first row. Otherwise appends nothing and returns a
        /// null reference.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal ref byte TryAppendArrayBlock(int parentRow, int length, out Cursor startCursor)
        {
            Debug.Assert(parentRow is >= 0 and <= 0x1FFFFFFF);
            Debug.Assert(length >= 0);

            var next = _next;
            var byteOffset = next.ByteOffset;
            var totalRows = length + 2;
            var bytesNeeded = (long)totalRows * DbRow.Size;
            var chunks = _chunks;

            // With room for one more row the next cursor stays in this chunk.
            if (bytesNeeded + DbRow.Size <= _chunkBytes - byteOffset
                && (uint)next.Chunk < (uint)chunks.Length
                && chunks[next.Chunk] is { Buffer: { } buffer } segment)
            {
                Debug.Assert(_chunkBytes == 1 << (10 + (int)Cursor.ChunkSizeFor(next.Chunk)));

                ref var blockStart = ref Unsafe.Add(
                    ref MemoryMarshal.GetArrayDataReference(buffer),
                    segment.Offset + byteOffset);
                ref var dst = ref blockStart;

                var arrayCursor = next.Value;
                var zero = Vector128<byte>.Zero;

                // StartArray row
                Unsafe.WriteUnaligned(ref dst, parentRow);
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref dst, 4), 0);
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref dst, 8), length);
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref dst, 12), (length + 1) & 0x1FFFFFFF);
                Unsafe.WriteUnaligned(
                    ref Unsafe.Add(ref dst, 16),
                    DbRow.PackSourceAndType(ElementTokenType.StartArray, 0));

                // Element rows (unset slots with parent pointing to StartArray)
                ref var slot = ref Unsafe.Add(ref dst, DbRow.Size);
                ref var slotEnd = ref Unsafe.Add(ref slot, length * DbRow.Size);

                for (; Unsafe.IsAddressLessThan(ref slot, ref slotEnd); slot = ref Unsafe.Add(ref slot, DbRow.Size))
                {
                    Unsafe.WriteUnaligned(ref slot, arrayCursor);
                    Unsafe.WriteUnaligned(ref Unsafe.Add(ref slot, 4), zero);
                }

                // EndArray row
                Unsafe.WriteUnaligned(ref slot, zero);
                Unsafe.WriteUnaligned(
                    ref Unsafe.Add(ref slot, 16),
                    DbRow.PackSourceAndType(ElementTokenType.EndArray, 0));

                _next = new Cursor(arrayCursor + totalRows);
                startCursor = next;
                return ref blockStart;
            }

            startCursor = default;
            return ref Unsafe.NullRef<byte>();
        }

        /// <summary>
        /// Appends an array row block across as many chunks as it needs.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal Cursor AppendArrayBlockSpanning(int parentRow, int length)
        {
            var cursor = AppendStartArray(parentRow, length, ElementFlags.None);
            AppendNullRange(cursor.Value, length);
            AppendEndArray();
            return cursor;
        }

        /// <summary>
        /// Appends a pre-built object row block with no excluded properties in a single pass,
        /// stamping the per-instance parent pointers as each row is written.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal Cursor AppendObjectBlock(
            ReadOnlySpan<byte> template,
            int parentRow,
            int selectionCount)
        {
            ref var blockStart = ref TryAppendObjectBlock(
                template,
                parentRow,
                selectionCount,
                out var startCursor);

            return Unsafe.IsNullRef(ref blockStart)
                ? AppendObjectBlockSpanning(template, parentRow, excludedRowOffsets: [])
                : startCursor;
        }

        /// <summary>
        /// Appends a pre-built object row block with no excluded properties when the current chunk
        /// has room for the block and one more row, and returns a reference to its first row.
        /// Otherwise appends nothing and returns a null reference.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal ref byte TryAppendObjectBlock(
            ReadOnlySpan<byte> template,
            int parentRow,
            int selectionCount,
            out Cursor startCursor)
        {
            Debug.Assert(parentRow is >= 0 and <= 0x1FFFFFFF);
            Debug.Assert(template.Length == (selectionCount + 2) * DbRow.Size);

            var next = _next;
            var byteOffset = next.ByteOffset;
            var chunks = _chunks;

            // With room for one more row the next cursor stays in this chunk.
            if (byteOffset + template.Length + DbRow.Size <= _chunkBytes
                && (uint)next.Chunk < (uint)chunks.Length
                && chunks[next.Chunk] is { Buffer: { } buffer } segment)
            {
                Debug.Assert(_chunkBytes == 1 << (10 + (int)Cursor.ChunkSizeFor(next.Chunk)));

                ref var blockStart = ref Unsafe.Add(
                    ref MemoryMarshal.GetArrayDataReference(buffer),
                    segment.Offset + byteOffset);
                ref var dst = ref blockStart;
                ref var src = ref MemoryMarshal.GetReference(template);

                // StartObject row: parent is caller's parent, remaining 16 bytes come from template.
                Unsafe.WriteUnaligned(ref dst, parentRow);
                Unsafe.WriteUnaligned(
                    ref Unsafe.Add(ref dst, 4),
                    Unsafe.ReadUnaligned<Vector128<byte>>(ref Unsafe.Add(ref src, 4)));

                var startValue = next.Value;
                dst = ref Unsafe.Add(ref dst, DbRow.Size);
                src = ref Unsafe.Add(ref src, DbRow.Size);
                ref var dstEnd = ref Unsafe.Add(ref dst, selectionCount * DbRow.Size);

                while (Unsafe.IsAddressLessThan(ref dst, ref dstEnd))
                {
                    Unsafe.WriteUnaligned(ref dst, startValue);
                    Unsafe.WriteUnaligned(
                        ref Unsafe.Add(ref dst, 4),
                        Unsafe.ReadUnaligned<Vector128<byte>>(ref Unsafe.Add(ref src, 4)));

                    dst = ref Unsafe.Add(ref dst, DbRow.Size);
                    src = ref Unsafe.Add(ref src, DbRow.Size);
                }

                // EndObject row
                Unsafe.WriteUnaligned(ref dst, Vector128<byte>.Zero);
                Unsafe.WriteUnaligned(
                    ref Unsafe.Add(ref dst, 16),
                    DbRow.PackSourceAndType(ElementTokenType.EndObject, 0));

                _next = new Cursor(startValue + selectionCount + 2);
                startCursor = next;
                return ref blockStart;
            }

            startCursor = default;
            return ref Unsafe.NullRef<byte>();
        }

        /// <summary>
        /// Appends a pre-built object row block (StartObject, one property row per selection,
        /// EndObject) and stamps the per-instance parent pointers: the StartObject row points at
        /// the caller's parent and every property row points at the StartObject row.
        /// <paramref name="excludedRowOffsets"/> lists the block-relative offsets of the property
        /// rows to mark <see cref="ElementFlags.IsExcluded"/>, in ascending order; the flag is
        /// stamped while the parent pointers are written. Returns the cursor of the StartObject row.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal Cursor AppendObjectBlock(
            ReadOnlySpan<byte> template,
            int parentRow,
            ReadOnlySpan<int> excludedRowOffsets)
        {
            Debug.Assert(parentRow is >= 0 and <= 0x1FFFFFFF);
            Debug.Assert(template.Length >= DbRow.Size * 2);
            Debug.Assert(template.Length % DbRow.Size == 0);

            var next = _next;
            var byteOffset = next.ByteOffset;
            var chunks = _chunks;

            // Fast path: the whole block fits into the current chunk.
            if (byteOffset + template.Length <= _chunkBytes
                && (uint)next.Chunk < (uint)chunks.Length
                && chunks[next.Chunk] is { Buffer: { } buffer } segment)
            {
                Debug.Assert(_chunkBytes == 1 << (10 + (int)Cursor.ChunkSizeFor(next.Chunk)));

                ref var dest = ref Unsafe.Add(
                    ref MemoryMarshal.GetArrayDataReference(buffer),
                    segment.Offset + byteOffset);

                Unsafe.CopyBlockUnaligned(
                    ref dest,
                    ref MemoryMarshal.GetReference(template),
                    (uint)template.Length);

                // Stamp the StartObject row's parent; the trailing EndObject row keeps its
                // template parent of zero.
                Unsafe.WriteUnaligned(ref dest, parentRow);

                var rowCount = template.Length / DbRow.Size;
                var startValue = next.Value;

                if (excludedRowOffsets.IsEmpty)
                {
                    ref var propDest = ref Unsafe.Add(ref dest, DbRow.Size);

                    for (var rowOffset = 1; rowOffset < rowCount - 1; rowOffset++)
                    {
                        Unsafe.WriteUnaligned(ref propDest, startValue);
                        propDest = ref Unsafe.Add(ref propDest, DbRow.Size);
                    }
                }
                else
                {
                    // Excluded offsets are ascending and name property rows, so the loop visits
                    // every one of them; a sentinel merge stamps the flag into the int right next
                    // to the parent pointer that was just written.
                    var excludedIndex = 0;
                    var nextExcluded = excludedRowOffsets[0];

                    for (var rowOffset = 1; rowOffset < rowCount - 1; rowOffset++)
                    {
                        Unsafe.WriteUnaligned(
                            ref Unsafe.Add(ref dest, rowOffset * DbRow.Size),
                            startValue);

                        if (rowOffset == nextExcluded)
                        {
                            ref var flagsRef = ref Unsafe.Add(
                                ref dest,
                                (rowOffset * DbRow.Size) + DbRow.SelectionAndFlagsOffset);
                            Unsafe.WriteUnaligned(
                                ref flagsRef,
                                Unsafe.ReadUnaligned<int>(ref flagsRef)
                                    | ((int)ElementFlags.IsExcluded << DbRow.FlagsShift));
                            excludedIndex++;
                            nextExcluded = excludedIndex < excludedRowOffsets.Length
                                ? excludedRowOffsets[excludedIndex]
                                : int.MaxValue;
                        }
                    }

                    Debug.Assert(excludedIndex == excludedRowOffsets.Length);
                }

                _next = byteOffset + template.Length + DbRow.Size <= _chunkBytes
                    ? new Cursor(startValue + rowCount)
                    : next + rowCount;
                return next;
            }

            return AppendObjectBlockSpanning(template, parentRow, excludedRowOffsets);
        }

        private Cursor AppendObjectBlockSpanning(
            ReadOnlySpan<byte> template,
            int parentRow,
            ReadOnlySpan<int> excludedRowOffsets)
        {
            var totalRows = template.Length / DbRow.Size;
            var startObjectCursor = default(Cursor);
            var startObjectValue = 0;
            var rowIndex = 0;

            var excludedIndex = 0;
            var nextExcluded = excludedRowOffsets.IsEmpty ? int.MaxValue : excludedRowOffsets[0];

            while (rowIndex < totalRows)
            {
                var (chunk, byteOffset, cursor) = ReserveRow();
                var segmentRows = Math.Min(
                    (_chunkBytes - byteOffset) / DbRow.Size,
                    totalRows - rowIndex);

                ref var dest = ref Unsafe.Add(
                    ref MemoryMarshal.GetArrayDataReference(chunk.Buffer),
                    chunk.Offset + byteOffset);

                Unsafe.CopyBlockUnaligned(
                    ref dest,
                    ref Unsafe.Add(
                        ref MemoryMarshal.GetReference(template),
                        rowIndex * DbRow.Size),
                    (uint)(segmentRows * DbRow.Size));

                if (rowIndex == 0)
                {
                    startObjectCursor = cursor;
                    startObjectValue = cursor.Value;
                    Unsafe.WriteUnaligned(ref dest, parentRow);
                }

                for (var i = 0; i < segmentRows; i++)
                {
                    var blockRow = rowIndex + i;

                    if (blockRow == 0 || blockRow == totalRows - 1)
                    {
                        continue;
                    }

                    Unsafe.WriteUnaligned(
                        ref Unsafe.Add(ref dest, i * DbRow.Size),
                        startObjectValue);

                    if (blockRow == nextExcluded)
                    {
                        ref var flagsRef = ref Unsafe.Add(
                            ref dest,
                            (i * DbRow.Size) + DbRow.SelectionAndFlagsOffset);
                        Unsafe.WriteUnaligned(
                            ref flagsRef,
                            Unsafe.ReadUnaligned<int>(ref flagsRef)
                                | ((int)ElementFlags.IsExcluded << DbRow.FlagsShift));
                        excludedIndex++;
                        nextExcluded = excludedIndex < excludedRowOffsets.Length ? excludedRowOffsets[excludedIndex] : int.MaxValue;
                    }
                }

                rowIndex += segmentRows;
                _next = cursor + segmentRows;
            }

            Debug.Assert(excludedIndex == excludedRowOffsets.Length);

            return startObjectCursor;
        }

        /// <summary>
        /// Reserves the next row slot, advancing to a new chunk if necessary. Does not
        /// advance <see cref="_next"/>; the caller updates it after writing the row.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private (MemorySegment chunk, int byteOffset, Cursor cursor) ReserveRow()
        {
            var next = _next;

            if (next == Cursor.End)
            {
                throw new InvalidOperationException("The metadata database has reached its maximum capacity.");
            }

            var chunkIndex = next.Chunk;
            var byteOffset = next.ByteOffset;

            if (byteOffset + DbRow.Size > _chunkBytes)
            {
                chunkIndex++;
                byteOffset = 0;
                next = Cursor.FromByteOffset(chunkIndex, byteOffset);
                // The chunk size follows the geometric schedule, so it is derived from the index.
                _chunkBytes = 1 << (10 + (int)Cursor.ChunkSizeFor(chunkIndex));
            }

            var chunks = _chunks.AsSpan();
            if (chunkIndex >= chunks.Length)
            {
                GrowChunks(chunks.Length);
                chunks = _chunks.AsSpan();
            }

            var chunk = chunks[chunkIndex];
            if (chunk.Buffer is null)
            {
                // A new chunk is materialized here both on the byte-overflow roll above and after a
                // fast path filled the previous chunk exactly, so refresh the cached capacity.
                _chunkBytes = 1 << (10 + (int)Cursor.ChunkSizeFor(chunkIndex));
                chunk = chunks[chunkIndex] = _arena.RentDetached(_chunkBytes);
                Log.ChunkAllocated(2, chunkIndex);
            }

            return (chunk, byteOffset, next);
        }

        private void GrowChunks(int currentLength)
        {
            _arena.GrowSegmentTable(ref _chunks);
            Log.ChunksExpanded(2, currentLength, _chunks.Length);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal readonly void Replace(
            Cursor cursor,
            ElementTokenType tokenType,
            int location = 0,
            int sizeOrLength = 0,
            int sourceDocumentId = 0,
            int parentRow = 0,
            int operationReferenceId = 0,
            OperationReferenceType operationReferenceType = OperationReferenceType.None,
            int numberOfRows = 0,
            ElementFlags flags = ElementFlags.None)
        {
            AssertValidCursor(cursor);

            var row = new DbRow(
                tokenType,
                location,
                sizeOrLength,
                sourceDocumentId,
                parentRow,
                operationReferenceId,
                operationReferenceType,
                numberOfRows,
                flags);

            MemoryMarshal.Write(RowSpan(cursor), in row);
        }

        // Overwrites an existing row's value payload in place while preserving its parent pointer
        // (int 0) and slot-owned selection metadata and flags in int 1.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal readonly void ReplaceValue(
            Cursor cursor,
            ElementTokenType tokenType,
            int location = 0,
            int sizeOrLength = 0,
            int sourceDocumentId = 0,
            ElementFlags flags = ElementFlags.None)
        {
            AssertValidCursor(cursor);
            Debug.Assert(sourceDocumentId is >= 0 and <= DbRow.MaxSourceDocumentId);
            Debug.Assert((int)flags is >= 0 and <= DbRow.FlagsMask);

            ref var row = ref RowRef(cursor);

            // int 1: preserve OperationReferenceId, OperationReferenceType, and slot flags; replace value flags.
            ref var selectionAndFlagsRef = ref Unsafe.Add(ref row, DbRow.SelectionAndFlagsOffset);
            var preservedSlot = Unsafe.ReadUnaligned<int>(ref selectionAndFlagsRef) & DbRow.PreserveSlotMask;
            Unsafe.WriteUnaligned(
                ref selectionAndFlagsRef,
                preservedSlot | ((int)(flags & DbRow.ValueFlagsMask) << DbRow.FlagsShift));

            // int 2: SizeOrLength (full 32 bits; preserves the sign bit / UnknownSize sentinel)
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref row, DbRow.SizeOffset), sizeOrLength);

            // int 3: Location
            Unsafe.WriteUnaligned(
                ref Unsafe.Add(ref row, DbRow.LocationOrRowsOffset),
                location & 0x1FFFFFFF);

            // int 4: SourceDocumentId + TokenType. int 0 (parent) is intentionally left untouched.
            Unsafe.WriteUnaligned(
                ref Unsafe.Add(ref row, DbRow.SourceAndTypeOffset),
                DbRow.PackSourceAndType(tokenType, sourceDocumentId));
        }

        // Overwrites an existing row's value payload in place, preserving only its parent pointer
        // (int 0). Every other packed field is fully rewritten so no stale bits survive from a
        // prior value written into this slot.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal readonly void ReplacePreserveParent(
            Cursor cursor,
            ElementTokenType tokenType,
            int location = 0,
            int sizeOrLength = 0,
            int sourceDocumentId = 0,
            int operationReferenceId = 0,
            OperationReferenceType operationReferenceType = OperationReferenceType.None,
            int numberOfRows = 0,
            ElementFlags flags = ElementFlags.None)
        {
            AssertValidCursor(cursor);
            Debug.Assert(sourceDocumentId is >= 0 and <= DbRow.MaxSourceDocumentId);
            Debug.Assert((int)flags is >= 0 and <= DbRow.FlagsMask);

            ref var row = ref RowRef(cursor);

            // int 1: OperationReferenceId + OperationReferenceType + Flags
            Unsafe.WriteUnaligned(
                ref Unsafe.Add(ref row, DbRow.SelectionAndFlagsOffset),
                operationReferenceId
                | ((int)operationReferenceType << DbRow.OperationReferenceTypeShift)
                | (((int)flags & DbRow.FlagsMask) << DbRow.FlagsShift));

            // int 2: SizeOrLength (full 32 bits; preserves the sign bit / UnknownSize sentinel)
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref row, DbRow.SizeOffset), sizeOrLength);

            // int 3: Location or NumberOfRows (they share this slot)
            Unsafe.WriteUnaligned(
                ref Unsafe.Add(ref row, DbRow.LocationOrRowsOffset),
                (location != 0 ? location : numberOfRows) & 0x1FFFFFFF);

            // int 4: SourceDocumentId + TokenType. int 0 (parent) is intentionally left untouched.
            Unsafe.WriteUnaligned(
                ref Unsafe.Add(ref row, DbRow.SourceAndTypeOffset),
                DbRow.PackSourceAndType(tokenType, sourceDocumentId));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal readonly DbRow Get(Cursor cursor)
        {
            AssertValidCursor(cursor);

            return Unsafe.ReadUnaligned<DbRow>(ref RowRef(cursor));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal readonly bool AreLeafRowsPopulated(Cursor startCursor, ReadOnlySpan<int> rowOffsets)
        {
            for (var i = 0; i < rowOffsets.Length; i++)
            {
                ref var row = ref RowRef(startCursor + rowOffsets[i]);
                var tokenType = DbRow.ReadTokenType(
                    Unsafe.ReadUnaligned<int>(ref Unsafe.Add(ref row, DbRow.SourceAndTypeOffset)));

                if (tokenType is < ElementTokenType.String or > ElementTokenType.Null)
                {
                    return false;
                }

                var flags = DbRow.ReadFlags(
                    Unsafe.ReadUnaligned<int>(ref Unsafe.Add(ref row, DbRow.SelectionAndFlagsOffset)));

                if ((flags & ElementFlags.Invalidated) != ElementFlags.None)
                {
                    return false;
                }
            }

            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal readonly bool TryShareLeafEntity(
            ref RowReader rows,
            ref RowReader canonicalRows,
            Cursor referenceSlot,
            Cursor expectedTarget,
            Cursor canonicalStart,
            scoped ReadOnlySpan<int> otherLeafRowOffsets)
        {
            ref var canonicalStartRow = ref canonicalRows.GetRow(canonicalStart);
            ref var targetStartRow = ref rows.GetRow(expectedTarget);

            // The rows of both objects up to this length lie in the chunks of their first rows.
            var availableBytes = Math.Min(
                canonicalRows.GetRemainingBytes(canonicalStart),
                rows.GetRemainingBytes(expectedTarget));

            foreach (var offset in otherLeafRowOffsets)
            {
                var byteOffset = offset * DbRow.Size;

                if (byteOffset + DbRow.Size <= availableBytes)
                {
                    if (!HasEqualValue(
                        ref Unsafe.Add(ref canonicalStartRow, byteOffset),
                        ref Unsafe.Add(ref targetStartRow, byteOffset)))
                    {
                        return false;
                    }
                }
                else if (!HasEqualValue(canonicalStart, expectedTarget, offset))
                {
                    return false;
                }
            }

            ref var slotRow = ref rows.GetRow(referenceSlot);
            var sourceAndType = Unsafe.ReadUnaligned<int>(
                ref Unsafe.Add(ref slotRow, DbRow.SourceAndTypeOffset));

            if (DbRow.ReadTokenType(sourceAndType) is not ElementTokenType.Reference)
            {
                return false;
            }

            var currentLocation = DbRow.ReadLocationOrRows(
                Unsafe.ReadUnaligned<int>(ref Unsafe.Add(ref slotRow, DbRow.LocationOrRowsOffset)));

            if (currentLocation != expectedTarget.Value)
            {
                return false;
            }

            Unsafe.WriteUnaligned(
                ref Unsafe.Add(ref slotRow, DbRow.SizeOffset),
                canonicalStart.Value);
            SetSharedFormattedBit(ref canonicalStartRow);
            SetSharedFormattedBit(ref targetStartRow);

            return true;
        }

        // Compares the rows at one offset of two objects that can continue in another chunk.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private readonly bool HasEqualValue(Cursor firstStart, Cursor secondStart, int rowOffset)
            => HasEqualValue(ref RowRef(firstStart + rowOffset), ref RowRef(secondStart + rowOffset));

        // Compares everything behind the parent, which is the first field of a row.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool HasEqualValue(ref byte firstRow, ref byte secondRow)
            => Vector128.LoadUnsafe(ref firstRow, DbRow.SelectionAndFlagsOffset)
                == Vector128.LoadUnsafe(ref secondRow, DbRow.SelectionAndFlagsOffset);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void SetSharedFormattedBit(ref byte startRow)
        {
            ref var numberOfRows = ref Unsafe.Add(ref startRow, DbRow.LocationOrRowsOffset);
            Unsafe.WriteUnaligned(
                ref numberOfRows,
                Unsafe.ReadUnaligned<int>(ref numberOfRows) | DbRow.SharedFormattedBit);
        }

        /// <summary>
        /// Stops the object that holds the property value at <paramref name="valueCursor"/> from
        /// sharing its formatted JSON.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal readonly void ClearSharedFormattedBit(Cursor valueCursor)
        {
            var startCursor = GetParentCursor(valueCursor);
            ClearSharedFormattedBit(ref RowRef(startCursor));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void ClearSharedFormattedBit(ref byte blockStart)
        {
            ref var numberOfRows = ref Unsafe.Add(ref blockStart, DbRow.LocationOrRowsOffset);
            Unsafe.WriteUnaligned(
                ref numberOfRows,
                Unsafe.ReadUnaligned<int>(ref numberOfRows) & ~DbRow.SharedFormattedBit);
        }

        /// <summary>
        /// Gets a reference to the first byte of the object block at <paramref name="startCursor"/>
        /// when all <paramref name="numberOfRows"/> rows lie in a single chunk; otherwise returns a
        /// null reference.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal readonly ref byte TryGetContiguousObjectBlock(Cursor startCursor, int numberOfRows)
        {
            var chunk = _chunks[startCursor.Chunk];
            var byteOffset = startCursor.ByteOffset;

            if (byteOffset + (numberOfRows * DbRow.Size) <= chunk.Length)
            {
                return ref Unsafe.Add(
                    ref MemoryMarshal.GetArrayDataReference(chunk.Buffer),
                    chunk.Offset + byteOffset);
            }

            return ref Unsafe.NullRef<byte>();
        }

        /// <summary>
        /// Gets a reference to the row at <paramref name="rowOffset"/> of a contiguous row block.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static ref byte GetBlockRow(ref byte blockStart, int rowOffset)
            => ref Unsafe.Add(ref blockStart, rowOffset * DbRow.Size);

        /// <summary>
        /// Writes a reference to the object or array at <paramref name="value"/> into the value
        /// row <paramref name="row"/>, preserving its parent pointer, selection metadata and slot
        /// flags.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void WriteReference(ref byte row, Cursor value)
        {
            ref var selectionAndFlagsRef = ref Unsafe.Add(ref row, DbRow.SelectionAndFlagsOffset);
            Unsafe.WriteUnaligned(
                ref selectionAndFlagsRef,
                Unsafe.ReadUnaligned<int>(ref selectionAndFlagsRef) & DbRow.PreserveSlotMask);
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref row, DbRow.SizeOffset), 0);
            Unsafe.WriteUnaligned(
                ref Unsafe.Add(ref row, DbRow.LocationOrRowsOffset),
                value.Value & 0x1FFFFFFF);
            Unsafe.WriteUnaligned(
                ref Unsafe.Add(ref row, DbRow.SourceAndTypeOffset),
                DbRow.PackSourceAndType(ElementTokenType.Reference, 0));
        }

        /// <summary>
        /// Writes a scalar source leaf value directly into a property row inside a contiguous
        /// object block, preserving its parent pointer, selection metadata and slot flags.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void WriteNewObjectScalarLeaf(
            ref byte blockStart,
            int rowOffset,
            ElementTokenType tokenType,
            int location,
            int sizeOrLength,
            int sourceDocumentId)
        {
            ref var row = ref Unsafe.Add(ref blockStart, rowOffset * DbRow.Size);
            ref var selectionAndFlagsRef = ref Unsafe.Add(ref row, DbRow.SelectionAndFlagsOffset);
            Unsafe.WriteUnaligned(
                ref selectionAndFlagsRef,
                (Unsafe.ReadUnaligned<int>(ref selectionAndFlagsRef) & DbRow.PreserveSlotMask)
                    | ((int)ElementFlags.SourceResult << DbRow.FlagsShift));
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref row, DbRow.SizeOffset), sizeOrLength);
            Unsafe.WriteUnaligned(
                ref Unsafe.Add(ref row, DbRow.LocationOrRowsOffset),
                location & 0x1FFFFFFF);
            Unsafe.WriteUnaligned(
                ref Unsafe.Add(ref row, DbRow.SourceAndTypeOffset),
                DbRow.PackSourceAndType(tokenType, sourceDocumentId));
        }

        /// <summary>
        /// Gets a reference to the first row of the chunk at <paramref name="chunkIndex"/>.
        /// <paramref name="length"/> is the size of the chunk in bytes.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal readonly ref byte GetChunk(int chunkIndex, out int length)
        {
            var chunk = _chunks[chunkIndex];
            length = chunk.Length;
            return ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(chunk.Buffer), chunk.Offset);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal readonly SequentialReader CreateSequentialReader(Cursor cursor)
        {
            AssertValidCursor(cursor);
            return new SequentialReader(_chunks, cursor);
        }

        internal readonly struct PropertyMetadata
        {
            private readonly int _selectionAndFlags;

            internal PropertyMetadata(int selectionAndFlags)
            {
                _selectionAndFlags = selectionAndFlags;
            }

            internal int SelectionId
                => DbRow.ReadOperationReferenceId(_selectionAndFlags);

            internal ElementFlags Flags
                => DbRow.ReadFlags(_selectionAndFlags);
        }

        internal ref struct SequentialReader
        {
            private readonly MemorySegment[] _chunks;
            private ref byte _chunkBase;
            private int _chunkIndex;
            private int _row;
            private int _byteOffset;
            private int _rowsInChunk;
            private int _segmentOffset;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            internal SequentialReader(MemorySegment[] chunks, Cursor cursor)
            {
                _chunks = chunks;
                _chunkBase = ref Unsafe.NullRef<byte>();
                _chunkIndex = 0;
                _row = 0;
                _byteOffset = 0;
                _rowsInChunk = 0;
                _segmentOffset = 0;
                MoveTo(cursor);
            }

            internal readonly Cursor Cursor
            {
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                get => Cursor.From(_chunkIndex, _row);
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            internal readonly DbRow PeekRow()
                => Unsafe.ReadUnaligned<DbRow>(
                    ref Unsafe.Add(ref _chunkBase, _segmentOffset + _byteOffset));

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            internal PropertyMetadata ReadProperty()
            {
                var selectionAndFlags = Unsafe.ReadUnaligned<int>(
                    ref Unsafe.Add(
                        ref _chunkBase,
                        _segmentOffset + _byteOffset + DbRow.SelectionAndFlagsOffset));
                var property = new PropertyMetadata(selectionAndFlags);

                Advance(1);
                return property;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            internal void Advance(int rowCount)
            {
                Debug.Assert(rowCount > 0);
                var nextRow = _row + rowCount;

                if ((uint)nextRow < (uint)_rowsInChunk)
                {
                    _row = nextRow;
                    _byteOffset += rowCount * DbRow.Size;
                    return;
                }

                MoveTo(Cursor.AddRows(rowCount));
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private void MoveTo(Cursor cursor)
            {
                var segment = _chunks[cursor.Chunk];
                Debug.Assert(segment.Buffer is not null);

                _chunkIndex = cursor.Chunk;
                _row = cursor.Row;
                _byteOffset = cursor.ByteOffset;
                _rowsInChunk = segment.Length / DbRow.Size;
                _segmentOffset = segment.Offset;
                _chunkBase = ref MemoryMarshal.GetArrayDataReference(segment.Buffer);
            }
        }

        /// <summary>
        /// Gives access to rows in any order. Successive rows of one chunk share the lookup of
        /// that chunk.
        /// </summary>
        internal ref struct RowReader
        {
            private readonly ref readonly MetaDb _metaDb;
            private ref byte _chunk;
            private int _chunkIndex;
            private int _chunkLength;

            internal RowReader(ref readonly MetaDb metaDb)
            {
                _metaDb = ref metaDb;
                _chunk = ref Unsafe.NullRef<byte>();
                _chunkIndex = -1;
                _chunkLength = 0;
            }

            /// <summary>
            /// Gets a reference to the first byte of the row at <paramref name="cursor"/>.
            /// </summary>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            internal ref byte GetRow(Cursor cursor)
            {
                _metaDb.AssertValidCursor(cursor);

                var chunkIndex = cursor.Chunk;

                if (chunkIndex != _chunkIndex)
                {
                    _chunk = ref _metaDb.GetChunk(chunkIndex, out var chunkLength);
                    _chunkIndex = chunkIndex;
                    _chunkLength = chunkLength;
                }

                return ref Unsafe.Add(ref _chunk, cursor.ByteOffset);
            }

            /// <summary>
            /// Moves <paramref name="cursor"/>, whose row was read last, forward by
            /// <paramref name="rowOffset"/> rows and gets a reference to the row there.
            /// </summary>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            internal ref byte GetRow(scoped ref Cursor cursor, int rowOffset)
            {
                Debug.Assert(cursor.Chunk == _chunkIndex && rowOffset >= 0);

                var byteOffset = cursor.ByteOffset + (rowOffset * DbRow.Size);

                if (byteOffset + DbRow.Size <= _chunkLength)
                {
                    cursor = new Cursor(cursor.Value + rowOffset);
                    return ref Unsafe.Add(ref _chunk, byteOffset);
                }

                cursor += rowOffset;
                return ref GetRow(cursor);
            }

            /// <summary>
            /// Gets a reference to the row of the value at <paramref name="cursor"/>. A reference
            /// is followed and <paramref name="cursor"/> moves to the row it refers to.
            /// </summary>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            internal ref byte GetValueRow(scoped ref Cursor cursor)
            {
                ref var row = ref GetRow(cursor);

                if (DbRow.ReadTokenType(ref row) is ElementTokenType.Reference)
                {
                    cursor = new Cursor(DbRow.ReadLocationOrRows(ref row));
                    row = ref GetRow(cursor);
                }

                return ref row;
            }

            /// <summary>
            /// Gets the number of bytes from the row at <paramref name="cursor"/>, which was read
            /// last, to the end of its chunk.
            /// </summary>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            internal readonly int GetRemainingBytes(Cursor cursor)
            {
                Debug.Assert(cursor.Chunk == _chunkIndex);
                return _chunkLength - cursor.ByteOffset;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal readonly DbRow GetValue(ref Cursor cursor)
        {
            var row = Get(cursor);

            if (row.TokenType is ElementTokenType.Reference)
            {
                cursor = new Cursor(row.Location);
                row = Get(cursor);
            }

            return row;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal readonly (Cursor, ElementTokenType) GetStartCursor(Cursor cursor)
        {
            AssertValidCursor(cursor);

            ref var row = ref RowRef(cursor);
            var sourceAndType = Unsafe.ReadUnaligned<int>(ref Unsafe.Add(ref row, DbRow.SourceAndTypeOffset));
            var tokenType = DbRow.ReadTokenType(sourceAndType);

            if (tokenType is ElementTokenType.Reference)
            {
                var value = Unsafe.ReadUnaligned<int>(ref Unsafe.Add(ref row, DbRow.LocationOrRowsOffset)) & 0x1FFFFFFF;
                cursor = new Cursor(value);
                row = ref RowRef(cursor);
                sourceAndType = Unsafe.ReadUnaligned<int>(ref Unsafe.Add(ref row, DbRow.SourceAndTypeOffset));
                tokenType = DbRow.ReadTokenType(sourceAndType);
            }

            return (cursor, tokenType);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal readonly int GetLocation(Cursor cursor)
        {
            AssertValidCursor(cursor);

            var locationOrRows = Unsafe.ReadUnaligned<int>(ref Unsafe.Add(ref RowRef(cursor), DbRow.LocationOrRowsOffset));
            return locationOrRows & 0x1FFFFFFF;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal readonly Cursor GetLocationCursor(Cursor cursor)
        {
            AssertValidCursor(cursor);

            var locationOrRows = Unsafe.ReadUnaligned<int>(ref Unsafe.Add(ref RowRef(cursor), DbRow.LocationOrRowsOffset));
            return new Cursor(locationOrRows & 0x1FFFFFFF);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal readonly int GetParent(Cursor cursor)
        {
            AssertValidCursor(cursor);

            var parent = Unsafe.ReadUnaligned<int>(ref RowRef(cursor));
            return parent & 0x1FFFFFFF;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal readonly Cursor GetParentCursor(Cursor cursor)
        {
            AssertValidCursor(cursor);

            var parent = Unsafe.ReadUnaligned<int>(ref RowRef(cursor)) & 0x1FFFFFFF;

            return new Cursor(parent);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal readonly void SetParent(Cursor cursor, Cursor parent)
        {
            AssertValidCursor(cursor);
            AssertValidCursor(parent);

            Unsafe.WriteUnaligned(ref RowRef(cursor), parent.Value);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal readonly int GetNumberOfRows(Cursor cursor)
        {
            AssertValidCursor(cursor);

            // NumberOfRows shares storage with Location in int 3.
            var value = Unsafe.ReadUnaligned<int>(ref Unsafe.Add(ref RowRef(cursor), DbRow.LocationOrRowsOffset));
            return value & 0x1FFFFFFF;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal readonly ElementFlags GetFlags(Cursor cursor)
        {
            AssertValidCursor(cursor);

            var selectionAndFlags = Unsafe.ReadUnaligned<int>(ref Unsafe.Add(ref RowRef(cursor), DbRow.SelectionAndFlagsOffset));
            return (ElementFlags)((selectionAndFlags >>> DbRow.FlagsShift) & DbRow.FlagsMask);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal readonly void SetFlags(Cursor cursor, ElementFlags flags)
        {
            AssertValidCursor(cursor);
            Debug.Assert(
                (int)flags is >= 0 and <= DbRow.FlagsMask,
                $"Flags value exceeds {DbRow.FlagsBitCount}-bit limit");
            var fieldSpan = RowSpan(cursor)[DbRow.SelectionAndFlagsOffset..];
            var currentValue = MemoryMarshal.Read<int>(fieldSpan);

            var clearedValue = currentValue & ~(DbRow.FlagsMask << DbRow.FlagsShift);
            var newValue = clearedValue
                | (((int)flags & DbRow.FlagsMask) << DbRow.FlagsShift);

            MemoryMarshal.Write(fieldSpan, newValue);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal readonly int GetSizeOrLength(Cursor cursor)
        {
            AssertValidCursor(cursor);

            var value = Unsafe.ReadUnaligned<int>(ref Unsafe.Add(ref RowRef(cursor), DbRow.SizeOffset));

            return value & int.MaxValue;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal readonly void SetSizeOrLength(Cursor cursor, int sizeOrLength)
        {
            AssertValidCursor(cursor);
            Debug.Assert(sizeOrLength >= 0, "SizeOrLength value exceeds 31-bit limit");

            var fieldSpan = RowSpan(cursor)[DbRow.SizeOffset..];
            var currentValue = MemoryMarshal.Read<int>(fieldSpan);

            // Keep only the sign bit (HasComplexChildren)
            var clearedValue = currentValue & unchecked((int)0x80000000);
            var newValue = clearedValue | (sizeOrLength & int.MaxValue);

            MemoryMarshal.Write(fieldSpan, newValue);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal readonly void SetNumberOfRows(Cursor cursor, int numberOfRows)
        {
            AssertValidCursor(cursor);
            Debug.Assert(numberOfRows >= 0 && numberOfRows <= 0x1FFFFFFF, "NumberOfRows value exceeds 29-bit limit");

            // NumberOfRows shares storage with Location in int 3. Preserve the 3 reserved
            // high bits and write the 29-bit value into the low bits.
            var fieldSpan = RowSpan(cursor)[DbRow.LocationOrRowsOffset..];
            var currentValue = MemoryMarshal.Read<int>(fieldSpan);

            var clearedValue = (int)((uint)currentValue & 0xE0000000u);
            var newValue = clearedValue | (numberOfRows & 0x1FFFFFFF);

            MemoryMarshal.Write(fieldSpan, newValue);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal readonly ElementTokenType GetElementTokenType(Cursor cursor, bool resolveReferences = true)
        {
            AssertValidCursor(cursor);

            var sourceAndType = Unsafe.ReadUnaligned<int>(ref Unsafe.Add(ref RowRef(cursor), DbRow.SourceAndTypeOffset));
            var tokenType = DbRow.ReadTokenType(sourceAndType);

            if (resolveReferences && tokenType == ElementTokenType.Reference)
            {
                var value = GetLocation(cursor);
                var resolved = new Cursor(value);
                sourceAndType = Unsafe.ReadUnaligned<int>(ref Unsafe.Add(ref RowRef(resolved), DbRow.SourceAndTypeOffset));
                tokenType = DbRow.ReadTokenType(sourceAndType);
            }

            return tokenType;
        }

        /// <summary>
        /// Returns a reference to the first byte of the row the cursor points to.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal readonly ref byte RowRef(Cursor cursor)
        {
            var chunk = _chunks[cursor.Chunk];
            ref var data = ref MemoryMarshal.GetArrayDataReference(chunk.Buffer);
            return ref Unsafe.Add(ref data, chunk.Offset + cursor.ByteOffset);
        }

        /// <summary>
        /// Returns the span that begins at the start of the row the cursor points to.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private readonly Span<byte> RowSpan(Cursor cursor)
        {
            var chunk = _chunks[cursor.Chunk];
            return chunk.Buffer.AsSpan(chunk.Offset + cursor.ByteOffset, DbRow.Size);
        }

        [Conditional("DEBUG")]
        private readonly void AssertValidCursor(Cursor cursor)
        {
            Debug.Assert(cursor.Chunk >= 0, "Negative chunk");
            Debug.Assert(cursor.Chunk < _chunks.Length, "Chunk index out of bounds");
            Debug.Assert(_chunks[cursor.Chunk].Buffer is not null, "Accessing unallocated chunk");

            var maxExclusive = _next.Index;
            var absoluteIndex = cursor.Index;

            Debug.Assert(absoluteIndex >= 0 && absoluteIndex < maxExclusive,
                $"Cursor points to row {absoluteIndex}, but only {maxExclusive} rows are valid.");

            var chunkBytes = 1 << (10 + (int)Cursor.ChunkSizeFor(cursor.Chunk));
            Debug.Assert(cursor.ByteOffset + DbRow.Size <= chunkBytes, "Cursor byte offset out of bounds");
        }

        public void Dispose()
        {
            if (!_disposed)
            {
                var cursor = _next;
                var chunksLength = cursor.Chunk + 1;
                Log.MetaDbDisposed(2, chunksLength, cursor.Row);

                _chunks = [];
                _arena = null!;
                _disposed = true;
            }
        }
    }
}
