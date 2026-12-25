using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using HotChocolate.Buffers;
using static HotChocolate.Fusion.Text.Json.CompositeResultDocument;

namespace HotChocolate.Fusion.Text.Json;

public sealed class CompositeResultDocumentMetaDbTests : IDisposable
{
    private MetaDb _metaDb = MetaDb.Create(CommonTestExtensions.CreateArena());

    // 0x800 sets the lowest id bit a reader on a shifted layout would mistake for the token type,
    // 0x8000 is the first id a 15 bit field loses, and the maximum sets the sign bit.
    public static TheoryData<int> SourceDocumentIds()
        => [0x800, 0x8000, DbRow.MaxSourceDocumentId];

    private static Cursor CreateCursor(int index) => Cursor.CreateZero().AddRows(index);

    // The chunk schedule is geometric (chunk i holds 1 << (10 + Min(i, 7)) bytes), so the absolute
    // byte position sums each preceding chunk's capacity plus the byte offset within the cursor's
    // chunk.
    private static int TotalBytes(Cursor cursor)
    {
        var total = cursor.ByteOffset;
        for (var chunk = 0; chunk < cursor.Chunk; chunk++)
        {
            total += 1 << (10 + (int)Cursor.ChunkSizeFor(chunk));
        }

        return total;
    }

    // Appends null rows until exactly the given number of free slots remain in the current chunk.
    private static void FillToFreeSlots(ref MetaDb metaDb, int freeSlots)
    {
        while (metaDb.NextCursor.Row < metaDb.NextCursor.RowsPerChunk - freeSlots)
        {
            metaDb.AppendNull(0);
        }
    }

    // Appends null rows until the next write lands on the start of a fresh chunk.
    private static int FillToChunkBoundary(ref MetaDb metaDb)
    {
        while (metaDb.NextCursor.Row != metaDb.NextCursor.RowsPerChunk - 1)
        {
            metaDb.AppendNull(0);
        }

        metaDb.AppendNull(0);
        return metaDb.NextCursor.Index;
    }

    [Fact]
    public void Create_CreatesValidMetaDb()
    {
        // Arrange & Act
        using var metaDb = MetaDb.Create(CommonTestExtensions.CreateArena());

        // Assert
        Assert.Equal(0, metaDb.NextCursor.Index);
    }

    [Fact]
    public void Append_SingleRow_ReturnsCorrectIndex()
    {
        // Arrange & Act
        var cursor = _metaDb.Append(
            ElementTokenType.String,
            location: 42,
            sizeOrLength: 10,
            sourceDocumentId: 1,
            parentRow: 0,
            operationReferenceId: 5,
            flags: ElementFlags.None);

        // Assert
        Assert.Equal(0, cursor.Index);
        Assert.Equal(20, TotalBytes(_metaDb.NextCursor));
    }

    [Fact]
    public void Append_MultipleRows_ReturnsSequentialIndices()
    {
        // Arrange & Act
        var index1 = _metaDb.Append(ElementTokenType.StartObject);
        var index2 = _metaDb.Append(ElementTokenType.String, location: 10);
        var index3 = _metaDb.Append(ElementTokenType.EndObject);

        // Assert
        Assert.Equal(0, index1.Index);
        Assert.Equal(1, index2.Index);
        Assert.Equal(2, index3.Index);
        Assert.Equal(60, TotalBytes(_metaDb.NextCursor));
    }

    [Fact]
    public void Get_AfterAppend_ReturnsCorrectData()
    {
        // Arrange
        var originalIndex = _metaDb.Append(
            ElementTokenType.Number,
            location: 123,
            sizeOrLength: 456,
            sourceDocumentId: 7,
            parentRow: 89,
            operationReferenceId: 12,
            flags: ElementFlags.IsNullable | ElementFlags.IsExcluded);

        // Act
        var row = _metaDb.Get(originalIndex);

        // Assert
        Assert.Equal(ElementTokenType.Number, row.TokenType);
        Assert.Equal(123, row.Location);
        Assert.Equal(456, row.SizeOrLength);
        Assert.Equal(7, row.SourceDocumentId);
        Assert.Equal(89, row.Parent);
        Assert.Equal(12, row.OperationReferenceId);
        Assert.Equal(ElementFlags.IsNullable | ElementFlags.IsExcluded, row.Flags);
        Assert.False(row.HasComplexChildren);
    }

    [Fact]
    public void PackedFlags_Should_PreserveAllEightBits_WhenRowsAreCreated()
    {
        // Arrange
        const ElementFlags flags = (ElementFlags)DbRow.FlagsMask;
        var replaceCursor = _metaDb.AppendNull(parentRow: 7);

        // Act
        var cursors = new[]
        {
            _metaDb.Append(ElementTokenType.String, flags: flags),
            _metaDb.AppendEmptyProperty(parentRow: 0, selectionId: 1, flags: flags),
            _metaDb.AppendStartObject(
                parentRow: 0,
                selectionSetId: 3,
                propertyCount: 0,
                flags: flags),
            _metaDb.AppendStartArray(parentRow: 0, length: 0, flags: flags),
            replaceCursor
        };
        _metaDb.ReplacePreserveParent(replaceCursor, ElementTokenType.String, flags: flags);

        // Assert
        // The flags sit above the 22-bit id and the 2-bit reference type and fill the int.
        Assert.Equal(24, DbRow.FlagsShift);
        Assert.Equal(8, DbRow.FlagsBitCount);
        Assert.Equal(0xFF, DbRow.FlagsMask);
        Assert.Equal(32, DbRow.FlagsShift + DbRow.FlagsBitCount);
        Assert.All(cursors, cursor => Assert.Equal(flags, _metaDb.Get(cursor).Flags));
    }

    [Fact]
    public void Get_WithComplexChildren_ReturnsCorrectFlag()
    {
        // Arrange
        var index = _metaDb.Append(
            ElementTokenType.String,
            sizeOrLength: -1); // Negative sets HasComplexChildren

        // Act
        var row = _metaDb.Get(index);

        // Assert
        Assert.True(row.HasComplexChildren);
        Assert.Equal(int.MaxValue, row.SizeOrLength); // Should mask off sign bit
    }

    [Fact]
    public void Replace_ExistingRow_UpdatesCorrectly()
    {
        // Arrange
        var index = _metaDb.Append(ElementTokenType.String, location: 10);

        // Act
        _metaDb.Replace(
            index,
            ElementTokenType.Number,
            location: 999,
            sizeOrLength: 888,
            sourceDocumentId: 3);

        // Assert
        var row = _metaDb.Get(index);
        Assert.Equal(ElementTokenType.Number, row.TokenType);
        Assert.Equal(999, row.Location);
        Assert.Equal(888, row.SizeOrLength);
        Assert.Equal(3, row.SourceDocumentId);
    }

    [Fact]
    public void GetElementTokenType_AfterAppend_ReturnsCorrectType()
    {
        // Arrange
        var index = _metaDb.Append(ElementTokenType.StartArray);

        // Act
        var tokenType = _metaDb.GetElementTokenType(index);

        // Assert
        Assert.Equal(ElementTokenType.StartArray, tokenType);
    }

    [Fact]
    public void Append_ManyRows_HandlesChunkBoundaries()
    {
        // Arrange - Calculate how many rows fit in a chunk
        const int chunkSize = 128 * 1024; // 128KB
        const int rowsPerChunk = chunkSize / 20; // DbRow.Size = 20

        // Act - Add more rows than fit in a single chunk
        var indices = new List<Cursor>();
        for (var i = 0; i < rowsPerChunk + 10; i++)
        {
            indices.Add(_metaDb.Append(ElementTokenType.String, location: i));
        }

        // Assert
        Assert.Equal(rowsPerChunk + 10, indices.Count);

        // Verify we can read from both chunks
        var firstRow = _metaDb.Get(CreateCursor(0));
        var lastRow = _metaDb.Get(indices.Last());

        Assert.Equal(0, firstRow.Location);
        Assert.Equal(rowsPerChunk + 9, lastRow.Location);
    }

    [Fact]
    public void Append_WithMaxValues_StoresCorrectly()
    {
        // Arrange - Test boundary values
        const int maxLocation = 0x07FFFFFF; // 27 bits
        const int maxSizeOrLength = int.MaxValue; // 31 bits
        const int maxSourceDocumentId = DbRow.MaxSourceDocumentId; // 28 bits
        const int maxParentRow = 0x0FFFFFFF; // 28 bits
        const int maxSelectionSetId = DbRow.OperationReferenceIdMask; // 22 bits

        // Act
        var index = _metaDb.Append(
            ElementTokenType.Reference,
            location: maxLocation,
            sizeOrLength: maxSizeOrLength,
            sourceDocumentId: maxSourceDocumentId,
            parentRow: maxParentRow,
            operationReferenceId: maxSelectionSetId,
            flags: ElementFlags.IsRoot | ElementFlags.IsNullable | ElementFlags.IsExcluded);

        // Assert
        var row = _metaDb.Get(index);
        Assert.Equal(ElementTokenType.Reference, row.TokenType);
        Assert.Equal(maxLocation, row.Location);
        Assert.Equal(maxSizeOrLength, row.SizeOrLength);
        Assert.Equal(maxSourceDocumentId, row.SourceDocumentId);
        Assert.Equal(maxParentRow, row.Parent);
        Assert.Equal(maxSelectionSetId, row.OperationReferenceId);
    }

    [Theory]
    [MemberData(nameof(SourceDocumentIds))]
    public void Append_Should_RoundTripSourceDocumentIdAndTokenType_When_IdIsLarge(int sourceDocumentId)
    {
        // arrange
        // act
        var cursor = _metaDb.Append(ElementTokenType.String, sourceDocumentId: sourceDocumentId);

        // assert
        var row = _metaDb.Get(cursor);
        Assert.Equal(sourceDocumentId, row.SourceDocumentId);
        Assert.Equal(ElementTokenType.String, row.TokenType);
    }

    [Theory]
    [MemberData(nameof(SourceDocumentIds))]
    public void ReplacePreserveParent_Should_RoundTripSourceDocumentIdAndTokenType_When_IdIsLarge(
        int sourceDocumentId)
    {
        // arrange
        var cursor = _metaDb.Append(ElementTokenType.Null);

        // act
        _metaDb.ReplacePreserveParent(cursor, ElementTokenType.String, sourceDocumentId: sourceDocumentId);

        // assert
        var row = _metaDb.Get(cursor);
        Assert.Equal(sourceDocumentId, row.SourceDocumentId);
        Assert.Equal(ElementTokenType.String, row.TokenType);
    }

    [Theory]
    [MemberData(nameof(SourceDocumentIds))]
    public void GetElementTokenType_Should_ReturnTokenType_When_IdIsLarge(int sourceDocumentId)
    {
        // arrange
        var cursor = _metaDb.Append(ElementTokenType.String, sourceDocumentId: sourceDocumentId);

        // act
        var tokenType = _metaDb.GetElementTokenType(cursor);

        // assert
        Assert.Equal(ElementTokenType.String, tokenType);
    }

    [Theory]
    [MemberData(nameof(SourceDocumentIds))]
    public void GetStartCursor_Should_ReturnTokenType_When_IdIsLarge(int sourceDocumentId)
    {
        // arrange
        var cursor = _metaDb.Append(ElementTokenType.String, sourceDocumentId: sourceDocumentId);

        // act
        var (startCursor, tokenType) = _metaDb.GetStartCursor(cursor);

        // assert
        Assert.Equal(cursor, startCursor);
        Assert.Equal(ElementTokenType.String, tokenType);
    }

    [Theory]
    [MemberData(nameof(SourceDocumentIds))]
    public void GetElementTokenType_Should_ReturnTargetTokenType_When_ReferenceTargetHasLargeId(
        int sourceDocumentId)
    {
        // arrange
        var target = _metaDb.Append(ElementTokenType.StartObject, sourceDocumentId: sourceDocumentId);
        var reference = _metaDb.Append(
            ElementTokenType.Reference,
            location: target.Value,
            sourceDocumentId: sourceDocumentId);

        // act
        var tokenType = _metaDb.GetElementTokenType(reference);

        // assert
        Assert.Equal(ElementTokenType.StartObject, tokenType);
    }

    [Theory]
    [MemberData(nameof(SourceDocumentIds))]
    public void GetStartCursor_Should_ReturnTargetCursorAndTokenType_When_ReferenceTargetHasLargeId(
        int sourceDocumentId)
    {
        // arrange
        var target = _metaDb.Append(ElementTokenType.StartObject, sourceDocumentId: sourceDocumentId);
        var reference = _metaDb.Append(
            ElementTokenType.Reference,
            location: target.Value,
            sourceDocumentId: sourceDocumentId);

        // act
        var (startCursor, tokenType) = _metaDb.GetStartCursor(reference);

        // assert
        Assert.Equal(target, startCursor);
        Assert.Equal(ElementTokenType.StartObject, tokenType);
    }

    [Fact]
    public void OperationReferenceId_Should_NotOverlapTypeAndFlags_When_AllBitsAreSet()
    {
        // Arrange
        // The widest id, a non-zero reference type and every flag share one int; each
        // field must survive the round trip untouched by its neighbors.
        const int maxId = DbRow.OperationReferenceIdMask;
        const ElementFlags allFlags = (ElementFlags)DbRow.FlagsMask;

        // Act
        var index = _metaDb.Append(
            ElementTokenType.StartObject,
            operationReferenceId: maxId,
            operationReferenceType: OperationReferenceType.Selection,
            flags: allFlags);
        var row = _metaDb.Get(index);

        var snapshot =
            $$"""
            Id: {{row.OperationReferenceId}}
            Type: {{row.OperationReferenceType}}
            Flags: {{row.Flags}}
            IdBits: {{DbRow.OperationReferenceIdBitCount}}
            IdMax: {{maxId}}
            """;

        // Assert
        snapshot.MatchInlineSnapshot(
            """
            Id: 4194303
            Type: Selection
            Flags: Invalidated, SourceResult, IsNullable, IsRoot, IsInternal, IsExcluded, IsEnumValue, NullMarker
            IdBits: 22
            IdMax: 4194303
            """);
    }

    [Fact]
    public void InlineAppenders_Should_EncodeSameLayoutAsRowConstructor_When_IdExceedsFifteenBits()
    {
        // Arrange
        // The templated appenders write the selection-and-flags word inline instead of
        // going through the DbRow constructor, so an id above the old 15-bit ceiling
        // must decode identically from every producer.
        const int wideId = 0x8000 + 12345; // needs bit 15 and above
        const ElementFlags flags = ElementFlags.IsNullable | ElementFlags.NullMarker;

        // Act
        var constructed = _metaDb.Append(
            ElementTokenType.None,
            operationReferenceId: wideId,
            operationReferenceType: OperationReferenceType.Selection,
            flags: flags);
        var emptyProperty = _metaDb.AppendEmptyProperty(parentRow: 0, wideId, flags);
        var startObject = _metaDb.AppendStartObject(parentRow: 0, wideId, propertyCount: 1, flags);

        var rows = new[]
        {
            _metaDb.Get(constructed),
            _metaDb.Get(emptyProperty),
            _metaDb.Get(startObject)
        };

        // Assert
        Assert.All(rows, row => Assert.Equal(wideId, row.OperationReferenceId));
        Assert.All(rows, row => Assert.Equal(flags, row.Flags));
        Assert.Equal(OperationReferenceType.Selection, rows[1].OperationReferenceType);
        Assert.Equal(OperationReferenceType.SelectionSet, rows[2].OperationReferenceType);
    }

    [Fact]
    public void IsSimpleValue_ForPrimitiveTypes_ReturnsTrue()
    {
        // Arrange & Act
        var stringIndex = _metaDb.Append(ElementTokenType.String);
        var numberIndex = _metaDb.Append(ElementTokenType.Number);
        var boolIndex = _metaDb.Append(ElementTokenType.True);
        var nullIndex = _metaDb.Append(ElementTokenType.Null);
        var propIndex = _metaDb.Append(ElementTokenType.PropertyName);

        // Assert
        Assert.True(_metaDb.Get(stringIndex).IsSimpleValue);
        Assert.True(_metaDb.Get(numberIndex).IsSimpleValue);
        Assert.True(_metaDb.Get(boolIndex).IsSimpleValue);
        Assert.True(_metaDb.Get(nullIndex).IsSimpleValue);
        Assert.True(_metaDb.Get(propIndex).IsSimpleValue);
    }

    [Fact]
    public void IsSimpleValue_ForComplexTypes_ReturnsFalse()
    {
        // Arrange & Act
        var objectIndex = _metaDb.Append(ElementTokenType.StartObject);
        var arrayIndex = _metaDb.Append(ElementTokenType.StartArray);
        var refIndex = _metaDb.Append(ElementTokenType.Reference);

        // Assert
        Assert.False(_metaDb.Get(objectIndex).IsSimpleValue);
        Assert.False(_metaDb.Get(arrayIndex).IsSimpleValue);
        Assert.False(_metaDb.Get(refIndex).IsSimpleValue);
    }

    [Fact]
    public void IsUnknownSize_WhenSizeIsUnknown_ReturnsTrue()
    {
        // Arrange
        var index = _metaDb.Append(
            ElementTokenType.String,
            sizeOrLength: DbRow.UnknownSize);

        // Act & Assert
        var row = _metaDb.Get(index);
        Assert.True(row.IsUnknownSize);
    }

    [Theory]
    [InlineData((int)ElementTokenType.String, 100, 50)]
    [InlineData((int)ElementTokenType.Number, 200, 25)]
    [InlineData((int)ElementTokenType.True, 0, 0)]
    public void Append_VariousTokenTypes_StoresCorrectly(
        int tokenType,
        int location,
        int sizeOrLength)
    {
        // Arrange & Act
        var index = _metaDb.Append((ElementTokenType)tokenType, location, sizeOrLength);

        // Assert
        var row = _metaDb.Get(index);
        Assert.Equal((ElementTokenType)tokenType, row.TokenType);
        Assert.Equal(location, row.Location);
        Assert.Equal(sizeOrLength, row.SizeOrLength);
    }

    [Fact]
    public void Dispose_WhenCalled_CleansUpResources()
    {
        // Arrange
        var metaDb = MetaDb.Create(CommonTestExtensions.CreateArena());
        metaDb.Append(ElementTokenType.String);

        // Act & Assert - Should not throw
        metaDb.Dispose();
    }

    [Fact]
    public void MultipleDispose_DoesNotThrow()
    {
        // Arrange
        var metaDb = MetaDb.Create(CommonTestExtensions.CreateArena());

        // Act & Assert - Should not throw
        metaDb.Dispose();
        metaDb.Dispose();
    }

    [Fact]
    public void Append_Should_KeepRowsInSpareRoom_When_CurrentPageIsFull()
    {
        // arrange
        // the block keeps 24 KB of room, and the rows take four chunks of 15 KB in total
        const int rowCount = 700;
        using var arena = new MemoryArena();
        arena.Rent(8 * 1024);
        arena.Rent(74 * 1024);
        arena.Rent(54 * 1024);

        // act
        using var metaDb = MetaDb.Create(arena);

        for (var i = 0; i < rowCount; i++)
        {
            metaDb.Append(ElementTokenType.String);
        }

        // assert
        Assert.Equal(rowCount, metaDb.NextCursor.Index);
        Assert.Equal(2, arena.RentedPageCount);
    }

    [Fact]
    public void Append_ExceedsInitialChunkCapacity_ExpandsChunkArray()
    {
        // Arrange
        using var metaDb = MetaDb.Create(CommonTestExtensions.CreateArena());

        const int chunkSize = 128 * 1024;
        const int rowsPerChunk = chunkSize / 20;
        const int totalRowsToAdd = (rowsPerChunk * 4) + 10;

        // Act - Add enough rows to exceed initial capacity and trigger expansion
        var indices = new List<Cursor>();
        for (var i = 0; i < totalRowsToAdd; i++)
        {
            indices.Add(metaDb.Append(ElementTokenType.String, location: i, sizeOrLength: i % 100));
        }

        // Assert
        Assert.Equal(totalRowsToAdd, indices.Count);

        // Every appended row advances the linear index by one, regardless of how many geometric
        // chunks the rows spilled across.
        Assert.Equal(totalRowsToAdd, metaDb.NextCursor.Index);

        // Verify we can read data from all chunks
        var firstRow = metaDb.Get(CreateCursor(0));
        var middleRow = metaDb.Get(CreateCursor(totalRowsToAdd / 2));
        var lastRow = metaDb.Get(CreateCursor(totalRowsToAdd - 1));

        Assert.Equal(0, firstRow.Location);
        Assert.Equal(totalRowsToAdd / 2, middleRow.Location);
        Assert.Equal(totalRowsToAdd - 1, lastRow.Location);

        // Verify size values (using modulo from the loop)
        Assert.Equal(0, firstRow.SizeOrLength);
        Assert.Equal((totalRowsToAdd / 2) % 100, middleRow.SizeOrLength);
        Assert.Equal((totalRowsToAdd - 1) % 100, lastRow.SizeOrLength);
    }

    [Fact]
    public void Append_StoresAndReadsNumberOfRows()
    {
        // Arrange & Act
        var index = _metaDb.Append(
            ElementTokenType.StartObject,
            sizeOrLength: 3,
            parentRow: 10,
            numberOfRows: 7);

        // Assert
        var row = _metaDb.Get(index);
        Assert.Equal(ElementTokenType.StartObject, row.TokenType);
        Assert.Equal(3, row.SizeOrLength);
        Assert.Equal(10, row.Parent);
        Assert.Equal(7, row.NumberOfRows);
    }

    [Fact]
    public void Append_WithMaxNumberOfRows_StoresCorrectly()
    {
        // Arrange
        const int maxNumberOfRows = 0x07FFFFFF; // 27 bits

        // Act
        var index = _metaDb.Append(
            ElementTokenType.StartArray,
            numberOfRows: maxNumberOfRows);

        // Assert
        var row = _metaDb.Get(index);
        Assert.Equal(maxNumberOfRows, row.NumberOfRows);
        Assert.Equal(ElementTokenType.StartArray, row.TokenType);
    }

    [Fact]
    public void SetNumberOfRows_UpdatesValueWithoutAffectingOtherFields()
    {
        // Arrange
        var index = _metaDb.Append(
            ElementTokenType.StartObject,
            sizeOrLength: 5,
            parentRow: 100,
            operationReferenceId: 42,
            flags: ElementFlags.IsRoot);

        // Act
        _metaDb.SetNumberOfRows(index, 11);

        // Assert — NumberOfRows updated, other fields preserved
        var row = _metaDb.Get(index);
        Assert.Equal(11, row.NumberOfRows);
        Assert.Equal(ElementTokenType.StartObject, row.TokenType);
        Assert.Equal(5, row.SizeOrLength);
        Assert.Equal(100, row.Parent);
        Assert.Equal(42, row.OperationReferenceId);
        Assert.Equal(ElementFlags.IsRoot, row.Flags);
    }

    [Fact]
    public void SetFlags_UpdatesValueWithoutAffectingOtherFields()
    {
        // Arrange
        var index = _metaDb.Append(
            ElementTokenType.PropertyName,
            parentRow: 100,
            operationReferenceId: 42,
            operationReferenceType: OperationReferenceType.Selection,
            flags: ElementFlags.None);

        // Act
        _metaDb.SetFlags(
            index,
            ElementFlags.IsNullable | ElementFlags.IsRoot | ElementFlags.NullMarker);

        // Assert — Flags updated, other fields preserved
        var row = _metaDb.Get(index);
        Assert.Equal(
            ElementFlags.IsNullable | ElementFlags.IsRoot | ElementFlags.NullMarker,
            row.Flags);
        Assert.Equal(ElementTokenType.PropertyName, row.TokenType);
        Assert.Equal(100, row.Parent);
        Assert.Equal(42, row.OperationReferenceId);
        Assert.Equal(OperationReferenceType.Selection, row.OperationReferenceType);
    }

    [Fact]
    public void SetSizeOrLength_UpdatesValueWithoutAffectingOtherFields()
    {
        // Arrange
        var index = _metaDb.Append(
            ElementTokenType.StartObject,
            sizeOrLength: 0,
            parentRow: 7,
            numberOfRows: 9);

        // Act
        _metaDb.SetSizeOrLength(index, 15);

        // Assert
        var row = _metaDb.Get(index);
        Assert.Equal(15, row.SizeOrLength);
        Assert.Equal(ElementTokenType.StartObject, row.TokenType);
        Assert.Equal(7, row.Parent);
        Assert.Equal(9, row.NumberOfRows);
    }

    [Fact]
    public void AppendNull_WritesTokenTypeNoneAndParent()
    {
        // Act
        var cursor = _metaDb.AppendNull(parentRow: 42);

        // Assert
        var row = _metaDb.Get(cursor);
        Assert.Equal(ElementTokenType.None, row.TokenType);
        Assert.Equal(42, row.Parent);
        Assert.Equal(0, row.Location);
        Assert.Equal(0, row.SizeOrLength);
        Assert.Equal(0, row.SourceDocumentId);
        Assert.Equal(0, row.OperationReferenceId);
        Assert.Equal(ElementFlags.None, row.Flags);
        Assert.Equal(OperationReferenceType.None, row.OperationReferenceType);
    }

    [Fact]
    public void AppendNull_AdvancesCursor()
    {
        // Act
        var c0 = _metaDb.AppendNull(0);
        var c1 = _metaDb.AppendNull(c0.Index);
        var c2 = _metaDb.AppendNull(c1.Index);

        // Assert
        Assert.Equal(0, c0.Index);
        Assert.Equal(1, c1.Index);
        Assert.Equal(2, c2.Index);
        Assert.Equal(0, _metaDb.Get(c0).Parent);
        Assert.Equal(c0.Index, _metaDb.Get(c1).Parent);
        Assert.Equal(c1.Index, _metaDb.Get(c2).Parent);
    }

    [Fact]
    public void AppendNull_IsEquivalentToGenericAppend()
    {
        // Arrange — compare specialized vs generic path
        using var reference = MetaDb.Create(CommonTestExtensions.CreateArena());
        var refCursor = reference.Append(ElementTokenType.None, parentRow: 123);

        // Act
        var cursor = _metaDb.AppendNull(parentRow: 123);

        // Assert — rows must be byte-for-byte identical
        var refRow = reference.Get(refCursor);
        var row = _metaDb.Get(cursor);

        Assert.Equal(refRow.TokenType, row.TokenType);
        Assert.Equal(refRow.Parent, row.Parent);
        Assert.Equal(refRow.Location, row.Location);
        Assert.Equal(refRow.SizeOrLength, row.SizeOrLength);
        Assert.Equal(refRow.NumberOfRows, row.NumberOfRows);
        Assert.Equal(refRow.SourceDocumentId, row.SourceDocumentId);
        Assert.Equal(refRow.OperationReferenceId, row.OperationReferenceId);
        Assert.Equal(refRow.OperationReferenceType, row.OperationReferenceType);
        Assert.Equal(refRow.Flags, row.Flags);
    }

    [Fact]
    public void AppendEmptyProperty_WritesAllFields()
    {
        // Act
        var cursor = _metaDb.AppendEmptyProperty(
            parentRow: 7,
            selectionId: 99,
            flags: ElementFlags.IsNullable | ElementFlags.IsInternal);

        // Assert
        var row = _metaDb.Get(cursor);
        Assert.Equal(ElementTokenType.None, row.TokenType);
        Assert.Equal(7, row.Parent);
        Assert.Equal(99, row.OperationReferenceId);
        Assert.Equal(OperationReferenceType.Selection, row.OperationReferenceType);
        Assert.Equal(ElementFlags.IsNullable | ElementFlags.IsInternal, row.Flags);
        Assert.Equal(0, row.Location);
        Assert.Equal(0, row.SizeOrLength);
        Assert.Equal(0, row.NumberOfRows);
        Assert.Equal(0, row.SourceDocumentId);
    }

    [Fact]
    public void AppendEmptyProperty_WithNoFlags()
    {
        // Act
        var cursor = _metaDb.AppendEmptyProperty(
            parentRow: 0,
            selectionId: 1,
            flags: ElementFlags.None);

        // Assert
        var row = _metaDb.Get(cursor);
        Assert.Equal(ElementTokenType.None, row.TokenType);
        Assert.Equal(0, row.Parent);
        Assert.Equal(1, row.OperationReferenceId);
        Assert.Equal(ElementFlags.None, row.Flags);
    }

    [Fact]
    public void AppendEmptyProperty_IsEquivalentToGenericAppend()
    {
        // Arrange
        using var reference = MetaDb.Create(CommonTestExtensions.CreateArena());
        var refCursor = reference.Append(
            ElementTokenType.None,
            parentRow: 13,
            operationReferenceId: 77,
            operationReferenceType: OperationReferenceType.Selection,
            flags: ElementFlags.IsExcluded);

        // Act
        var cursor = _metaDb.AppendEmptyProperty(
            parentRow: 13,
            selectionId: 77,
            flags: ElementFlags.IsExcluded);

        // Assert
        var refRow = reference.Get(refCursor);
        var row = _metaDb.Get(cursor);

        Assert.Equal(refRow.TokenType, row.TokenType);
        Assert.Equal(refRow.Parent, row.Parent);
        Assert.Equal(refRow.OperationReferenceId, row.OperationReferenceId);
        Assert.Equal(refRow.OperationReferenceType, row.OperationReferenceType);
        Assert.Equal(refRow.Flags, row.Flags);
        Assert.Equal(refRow.Location, row.Location);
        Assert.Equal(refRow.SizeOrLength, row.SizeOrLength);
        Assert.Equal(refRow.NumberOfRows, row.NumberOfRows);
    }

    [Fact]
    public void ReplaceValue_Should_PreserveSlotMetadataAndReplaceValueFlags()
    {
        // arrange
        var cursor = _metaDb.AppendEmptyProperty(
            parentRow: 5,
            selectionId: 11,
            flags: ElementFlags.IsNullable | ElementFlags.IsInternal | ElementFlags.IsEnumValue);

        // act
        _metaDb.ReplaceValue(
            cursor,
            ElementTokenType.String,
            location: 123,
            sizeOrLength: 45,
            sourceDocumentId: 2,
            flags: ElementFlags.SourceResult | ElementFlags.IsExcluded);

        // assert
        var row = _metaDb.Get(cursor);
        Assert.Equal(ElementTokenType.String, row.TokenType);
        Assert.Equal(5, row.Parent);
        Assert.Equal(11, row.OperationReferenceId);
        Assert.Equal(OperationReferenceType.Selection, row.OperationReferenceType);
        Assert.Equal(
            ElementFlags.IsNullable | ElementFlags.IsInternal | ElementFlags.IsEnumValue | ElementFlags.SourceResult,
            row.Flags);
    }

    [Fact]
    public void ReplaceValue_Should_ClearStaleValueFlags_When_OverwritingSlot()
    {
        // arrange
        var cursor = _metaDb.AppendEmptyProperty(
            parentRow: 5,
            selectionId: 11,
            flags: ElementFlags.IsNullable | ElementFlags.IsExcluded);
        _metaDb.ReplaceValue(
            cursor,
            ElementTokenType.String,
            location: 123,
            sizeOrLength: 45,
            sourceDocumentId: 2,
            flags: ElementFlags.SourceResult | ElementFlags.NullMarker);

        // act
        _metaDb.ReplaceValue(cursor, ElementTokenType.Null);

        // assert
        var row = _metaDb.Get(cursor);
        Assert.Equal(ElementTokenType.Null, row.TokenType);
        Assert.Equal(11, row.OperationReferenceId);
        Assert.Equal(ElementFlags.IsNullable | ElementFlags.IsExcluded, row.Flags);
        Assert.Equal(0, row.Location);
        Assert.Equal(0, row.SourceDocumentId);
    }

    [Fact]
    public void AppendNull_FollowsChunkBoundary()
    {
        // Arrange — fill the first chunk and verify AppendNull keeps advancing into the next chunk.
        var metaDb = MetaDb.Create(CommonTestExtensions.CreateArena());

        try
        {
            var boundaryIndex = FillToChunkBoundary(ref metaDb);
            var totalRows = boundaryIndex + 5;

            // Continue appending past the chunk boundary, stamping the row index as the parent.
            while (metaDb.NextCursor.Index < totalRows)
            {
                metaDb.AppendNull(metaDb.NextCursor.Index);
            }

            // Assert — the rows written past the boundary are readable with the expected parent.
            for (var i = boundaryIndex; i < totalRows; i++)
            {
                var row = metaDb.Get(CreateCursor(i));
                Assert.Equal(ElementTokenType.None, row.TokenType);
                Assert.Equal(i, row.Parent);
            }
        }
        finally
        {
            metaDb.Dispose();
        }
    }

    [Fact]
    public void AppendStartObject_WritesAllFields()
    {
        // Act
        var cursor = _metaDb.AppendStartObject(
            parentRow: 5,
            selectionSetId: 42,
            propertyCount: 3,
            flags: ElementFlags.IsRoot);

        // Assert
        var row = _metaDb.Get(cursor);
        Assert.Equal(ElementTokenType.StartObject, row.TokenType);
        Assert.Equal(5, row.Parent);
        Assert.Equal(42, row.OperationReferenceId);
        Assert.Equal(OperationReferenceType.SelectionSet, row.OperationReferenceType);
        Assert.Equal(ElementFlags.IsRoot, row.Flags);
        Assert.Equal(3, row.SizeOrLength);
        Assert.Equal(4, row.NumberOfRows);
        Assert.Equal(0, row.SourceDocumentId);
    }

    [Fact]
    public void AppendStartObject_IsEquivalentToGenericAppend()
    {
        // Arrange
        using var reference = MetaDb.Create(CommonTestExtensions.CreateArena());
        var refCursor = reference.Append(
            ElementTokenType.StartObject,
            sizeOrLength: 4,
            parentRow: 11,
            operationReferenceId: 7,
            operationReferenceType: OperationReferenceType.SelectionSet,
            numberOfRows: 5,
            flags: ElementFlags.IsInternal);

        // Act
        var cursor = _metaDb.AppendStartObject(
            parentRow: 11,
            selectionSetId: 7,
            propertyCount: 4,
            flags: ElementFlags.IsInternal);

        // Assert
        var refRow = reference.Get(refCursor);
        var row = _metaDb.Get(cursor);
        Assert.Equal(refRow.TokenType, row.TokenType);
        Assert.Equal(refRow.Parent, row.Parent);
        Assert.Equal(refRow.OperationReferenceId, row.OperationReferenceId);
        Assert.Equal(refRow.OperationReferenceType, row.OperationReferenceType);
        Assert.Equal(refRow.Flags, row.Flags);
        Assert.Equal(refRow.SizeOrLength, row.SizeOrLength);
        Assert.Equal(refRow.NumberOfRows, row.NumberOfRows);
    }

    [Fact]
    public void AppendStartArray_WritesAllFields()
    {
        // Act
        var cursor = _metaDb.AppendStartArray(
            parentRow: 3,
            length: 10,
            flags: ElementFlags.IsNullable);

        // Assert
        var row = _metaDb.Get(cursor);
        Assert.Equal(ElementTokenType.StartArray, row.TokenType);
        Assert.Equal(3, row.Parent);
        Assert.Equal(10, row.SizeOrLength);
        Assert.Equal(11, row.NumberOfRows);
        Assert.Equal(ElementFlags.IsNullable, row.Flags);
        Assert.Equal(0, row.OperationReferenceId);
        Assert.Equal(OperationReferenceType.None, row.OperationReferenceType);
    }

    [Fact]
    public void AppendStartArray_IsEquivalentToGenericAppend()
    {
        // Arrange
        using var reference = MetaDb.Create(CommonTestExtensions.CreateArena());
        var refCursor = reference.Append(
            ElementTokenType.StartArray,
            sizeOrLength: 7,
            parentRow: 2,
            numberOfRows: 8,
            flags: ElementFlags.IsRoot);

        // Act
        var cursor = _metaDb.AppendStartArray(
            parentRow: 2,
            length: 7,
            flags: ElementFlags.IsRoot);

        // Assert
        var refRow = reference.Get(refCursor);
        var row = _metaDb.Get(cursor);
        Assert.Equal(refRow.TokenType, row.TokenType);
        Assert.Equal(refRow.Parent, row.Parent);
        Assert.Equal(refRow.SizeOrLength, row.SizeOrLength);
        Assert.Equal(refRow.NumberOfRows, row.NumberOfRows);
        Assert.Equal(refRow.Flags, row.Flags);
    }

    [Fact]
    public void AppendEndObject_WritesOnlyTokenType()
    {
        // Act
        var cursor = _metaDb.AppendEndObject();

        // Assert
        var row = _metaDb.Get(cursor);
        Assert.Equal(ElementTokenType.EndObject, row.TokenType);
        Assert.Equal(0, row.Parent);
        Assert.Equal(0, row.SizeOrLength);
        Assert.Equal(0, row.NumberOfRows);
        Assert.Equal(0, row.Location);
        Assert.Equal(0, row.OperationReferenceId);
        Assert.Equal(ElementFlags.None, row.Flags);
        Assert.Equal(0, row.SourceDocumentId);
    }

    [Fact]
    public void AppendEndArray_WritesOnlyTokenType()
    {
        // Act
        var cursor = _metaDb.AppendEndArray();

        // Assert
        var row = _metaDb.Get(cursor);
        Assert.Equal(ElementTokenType.EndArray, row.TokenType);
        Assert.Equal(0, row.Parent);
        Assert.Equal(0, row.SizeOrLength);
        Assert.Equal(0, row.NumberOfRows);
    }

    [Fact]
    public void AppendNullRange_WithZeroCount_IsNoOp()
    {
        // Act
        _metaDb.AppendNullRange(parentRow: 5, count: 0);

        // Assert
        Assert.Equal(0, _metaDb.NextCursor.Index);
    }

    [Fact]
    public void AppendNullRange_WritesNLinkedRows()
    {
        // Act
        _metaDb.AppendNullRange(parentRow: 9, count: 5);

        // Assert
        Assert.Equal(5, _metaDb.NextCursor.Index);
        for (var i = 0; i < 5; i++)
        {
            var row = _metaDb.Get(CreateCursor(i));
            Assert.Equal(ElementTokenType.None, row.TokenType);
            Assert.Equal(9, row.Parent);
            Assert.Equal(0, row.Location);
            Assert.Equal(0, row.SizeOrLength);
            Assert.Equal(ElementFlags.None, row.Flags);
        }
    }

    [Fact]
    public void AppendNullRange_IsEquivalentToLoopOfAppendNull()
    {
        // Arrange
        using var reference = MetaDb.Create(CommonTestExtensions.CreateArena());
        for (var i = 0; i < 7; i++)
        {
            reference.AppendNull(13);
        }

        // Act
        _metaDb.AppendNullRange(parentRow: 13, count: 7);

        // Assert — rows match index-for-index
        for (var i = 0; i < 7; i++)
        {
            var refRow = reference.Get(CreateCursor(i));
            var row = _metaDb.Get(CreateCursor(i));
            Assert.Equal(refRow.TokenType, row.TokenType);
            Assert.Equal(refRow.Parent, row.Parent);
        }
    }

    [Fact]
    public void AppendNullRange_FallsBackAcrossChunkBoundary()
    {
        // Arrange — leave only 3 free slots in the current chunk so the range crosses the boundary.
        var metaDb = MetaDb.Create(CommonTestExtensions.CreateArena());

        try
        {
            FillToFreeSlots(ref metaDb, 3);
            var firstNullRangeIndex = metaDb.NextCursor.Index;

            // Act — request 10 rows; only 3 fit in the current chunk, so slow path runs.
            metaDb.AppendNullRange(parentRow: 42, count: 10);

            // Assert — all 10 rows written correctly across the boundary.
            for (var i = 0; i < 10; i++)
            {
                var row = metaDb.Get(CreateCursor(firstNullRangeIndex + i));
                Assert.Equal(ElementTokenType.None, row.TokenType);
                Assert.Equal(42, row.Parent);
            }
        }
        finally
        {
            metaDb.Dispose();
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(5)]
    public void AppendArrayBlock_Should_MatchSeparateAppends_When_WithinChunk(int length)
    {
        // arrange
        var reference = MetaDb.Create(CommonTestExtensions.CreateArena());
        var actual = MetaDb.Create(CommonTestExtensions.CreateArena());

        try
        {
            var refCursor = reference.AppendStartArray(parentRow: 7, length, ElementFlags.None);
            reference.AppendNullRange(refCursor.Value, length);
            reference.AppendEndArray();

            // act
            var cursor = actual.AppendArrayBlock(parentRow: 7, length);

            // assert
            Assert.Equal(refCursor, cursor);
            Assert.Equal(reference.NextCursor, actual.NextCursor);
            AssertRowsEqual(ref reference, ref actual, 0, length + 2);
        }
        finally
        {
            reference.Dispose();
            actual.Dispose();
        }
    }

    [Theory]
    [InlineData(7)]
    [InlineData(3)]
    public void AppendArrayBlock_Should_MatchSeparateAppends_When_AtAndAcrossChunkBoundary(int freeSlots)
    {
        // arrange
        var reference = MetaDb.Create(CommonTestExtensions.CreateArena());
        var actual = MetaDb.Create(CommonTestExtensions.CreateArena());

        try
        {
            FillToFreeSlots(ref reference, freeSlots);
            FillToFreeSlots(ref actual, freeSlots);
            var startIndex = actual.NextCursor.Index;

            var refCursor = reference.AppendStartArray(parentRow: 11, length: 5, ElementFlags.None);
            reference.AppendNullRange(refCursor.Value, count: 5);
            reference.AppendEndArray();

            // act
            var cursor = actual.AppendArrayBlock(parentRow: 11, length: 5);

            // assert
            Assert.Equal(refCursor, cursor);
            Assert.Equal(reference.NextCursor, actual.NextCursor);
            AssertRowsEqual(ref reference, ref actual, startIndex, 7);
        }
        finally
        {
            reference.Dispose();
            actual.Dispose();
        }
    }

    [Theory]
    [InlineData(20)]
    [InlineData(5)]
    [InlineData(3)]
    public void AppendObjectBlock_Should_MatchGeneralOverload_When_NoExcludedProperties(int freeSlots)
    {
        // arrange
        const int selectionCount = 3;
        var template = CreateObjectTemplate(selectionCount);
        var reference = MetaDb.Create(CommonTestExtensions.CreateArena());
        var actual = MetaDb.Create(CommonTestExtensions.CreateArena());

        try
        {
            FillToFreeSlots(ref reference, freeSlots);
            FillToFreeSlots(ref actual, freeSlots);
            var startIndex = actual.NextCursor.Index;

            var refCursor = reference.AppendObjectBlock(template, parentRow: 9, excludedRowOffsets: []);

            // act
            var cursor = actual.AppendObjectBlock(template, parentRow: 9, selectionCount);

            // assert
            Assert.Equal(refCursor, cursor);
            Assert.Equal(reference.NextCursor, actual.NextCursor);
            AssertRowsEqual(ref reference, ref actual, startIndex, selectionCount + 2);
        }
        finally
        {
            reference.Dispose();
            actual.Dispose();
        }
    }

    [Fact]
    public void TryAppendArrayBlock_Should_AppendTheBlock_When_ChunkHasRoomForOneMoreRow()
    {
        // arrange
        var reference = MetaDb.Create(CommonTestExtensions.CreateArena());
        var actual = MetaDb.Create(CommonTestExtensions.CreateArena());

        try
        {
            // an array of five elements has seven rows
            FillToFreeSlots(ref reference, freeSlots: 8);
            FillToFreeSlots(ref actual, freeSlots: 8);
            var startIndex = actual.NextCursor.Index;

            var refCursor = reference.AppendStartArray(parentRow: 11, length: 5, ElementFlags.None);
            reference.AppendNullRange(refCursor.Value, count: 5);
            reference.AppendEndArray();

            // act
            ref var blockStart = ref actual.TryAppendArrayBlock(
                parentRow: 11,
                length: 5,
                out var cursor);

            // assert
            Assert.True(Unsafe.AreSame(ref blockStart, ref actual.RowRef(refCursor)));
            Assert.Equal(refCursor, cursor);
            Assert.Equal(reference.NextCursor, actual.NextCursor);
            AssertRowsEqual(ref reference, ref actual, startIndex, 7);
        }
        finally
        {
            reference.Dispose();
            actual.Dispose();
        }
    }

    [Theory]
    [InlineData(7)]
    [InlineData(3)]
    public void TryAppendArrayBlock_Should_AppendNothing_When_ChunkHasNoRoomForOneMoreRow(int freeSlots)
    {
        // arrange
        var metaDb = MetaDb.Create(CommonTestExtensions.CreateArena());

        try
        {
            // an array of five elements has seven rows, so seven free slots leave none after it
            FillToFreeSlots(ref metaDb, freeSlots);
            var next = metaDb.NextCursor;

            // act
            ref var blockStart = ref metaDb.TryAppendArrayBlock(parentRow: 11, length: 5, out _);

            // assert
            Assert.True(Unsafe.IsNullRef(ref blockStart));
            Assert.Equal(next, metaDb.NextCursor);
        }
        finally
        {
            metaDb.Dispose();
        }
    }

    [Fact]
    public void TryAppendObjectBlock_Should_AppendTheBlock_When_ChunkHasRoomForOneMoreRow()
    {
        // arrange
        const int selectionCount = 3;
        var template = CreateObjectTemplate(selectionCount);
        var reference = MetaDb.Create(CommonTestExtensions.CreateArena());
        var actual = MetaDb.Create(CommonTestExtensions.CreateArena());

        try
        {
            // an object of three selections has five rows
            FillToFreeSlots(ref reference, freeSlots: 6);
            FillToFreeSlots(ref actual, freeSlots: 6);
            var startIndex = actual.NextCursor.Index;

            var refCursor = reference.AppendObjectBlock(
                template,
                parentRow: 9,
                excludedRowOffsets: []);

            // act
            ref var blockStart = ref actual.TryAppendObjectBlock(
                template,
                parentRow: 9,
                selectionCount,
                out var cursor);

            // assert
            Assert.True(Unsafe.AreSame(ref blockStart, ref actual.RowRef(refCursor)));
            Assert.Equal(refCursor, cursor);
            Assert.Equal(reference.NextCursor, actual.NextCursor);
            AssertRowsEqual(ref reference, ref actual, startIndex, selectionCount + 2);
        }
        finally
        {
            reference.Dispose();
            actual.Dispose();
        }
    }

    [Theory]
    [InlineData(5)]
    [InlineData(3)]
    public void TryAppendObjectBlock_Should_AppendNothing_When_ChunkHasNoRoomForOneMoreRow(int freeSlots)
    {
        // arrange
        const int selectionCount = 3;
        var template = CreateObjectTemplate(selectionCount);
        var metaDb = MetaDb.Create(CommonTestExtensions.CreateArena());

        try
        {
            // an object of three selections has five rows, so five free slots leave none after it
            FillToFreeSlots(ref metaDb, freeSlots);
            var next = metaDb.NextCursor;

            // act
            ref var blockStart = ref metaDb.TryAppendObjectBlock(
                template,
                parentRow: 9,
                selectionCount,
                out _);

            // assert
            Assert.True(Unsafe.IsNullRef(ref blockStart));
            Assert.Equal(next, metaDb.NextCursor);
        }
        finally
        {
            metaDb.Dispose();
        }
    }

    [Fact]
    public void GetBlockRow_Should_ReturnTheRowAtTheOffset_When_BlockIsContiguous()
    {
        // arrange
        var template = CreateObjectTemplate(selectionCount: 3);
        var startCursor = _metaDb.AppendObjectBlock(template, parentRow: 9, excludedRowOffsets: []);
        ref var blockStart = ref _metaDb.TryGetContiguousObjectBlock(startCursor, numberOfRows: 4);

        // act
        ref var row = ref MetaDb.GetBlockRow(ref blockStart, rowOffset: 2);

        // assert
        Assert.True(Unsafe.AreSame(ref row, ref _metaDb.RowRef(startCursor + 2)));
    }

    [Fact]
    public void WriteReference_Should_PreserveSlotMetadata_When_ValueIsWritten()
    {
        // arrange
        var template = CreateObjectTemplate(selectionCount: 3);
        var startCursor = _metaDb.AppendObjectBlock(
            template,
            parentRow: 9,
            excludedRowOffsets: [1]);
        var value = _metaDb.AppendArrayBlock(parentRow: (startCursor + 1).Value, length: 0);

        // act
        MetaDb.WriteReference(ref _metaDb.RowRef(startCursor + 1), value);

        // assert
        var expected = new DbRow(
            ElementTokenType.Reference,
            location: value.Value,
            parentRow: startCursor.Value,
            operationReferenceId: 11,
            operationReferenceType: OperationReferenceType.Selection,
            flags: ElementFlags.IsNullable | ElementFlags.IsExcluded);
        Assert.Equal(expected, _metaDb.Get(startCursor + 1));
    }

    [Fact]
    public void WriteNewObjectScalarLeaf_Should_PreserveSlotMetadata_When_ValueIsWritten()
    {
        // arrange
        var template = CreateObjectTemplate(selectionCount: 3);
        var startCursor = _metaDb.AppendObjectBlock(
            template,
            parentRow: 9,
            excludedRowOffsets: [1]);
        ref var blockStart = ref _metaDb.TryGetContiguousObjectBlock(startCursor, numberOfRows: 4);

        // act
        MetaDb.WriteNewObjectScalarLeaf(
            ref blockStart,
            rowOffset: 1,
            ElementTokenType.Number,
            location: 123,
            sizeOrLength: 45,
            sourceDocumentId: 2);

        // assert
        var expected = new DbRow(
            ElementTokenType.Number,
            location: 123,
            sizeOrLength: 45,
            sourceDocumentId: 2,
            parentRow: startCursor.Value,
            operationReferenceId: 11,
            operationReferenceType: OperationReferenceType.Selection,
            flags: ElementFlags.IsNullable | ElementFlags.IsExcluded | ElementFlags.SourceResult);
        Assert.Equal(expected, _metaDb.Get(startCursor + 1));
    }

    private static byte[] CreateObjectTemplate(int selectionCount)
    {
        var bytes = new byte[(selectionCount + 2) * DbRow.Size];
        var startRow = new DbRow(
            ElementTokenType.StartObject,
            sizeOrLength: selectionCount,
            operationReferenceId: 10,
            operationReferenceType: OperationReferenceType.SelectionSet,
            numberOfRows: selectionCount + 1);
        MemoryMarshal.Write(bytes, in startRow);
        var offset = DbRow.Size;

        for (var i = 0; i < selectionCount; i++)
        {
            // Slot 0 holds a synthesized __typename string, so a non-zero value is copied too.
            var propRow = new DbRow(
                i == 0 ? ElementTokenType.String : ElementTokenType.None,
                location: i == 0 ? 10 : 0,
                operationReferenceId: 11 + i,
                operationReferenceType: OperationReferenceType.Selection,
                flags: i == 0 ? ElementFlags.IsNullable : ElementFlags.None);
            MemoryMarshal.Write(bytes.AsSpan(offset), in propRow);
            offset += DbRow.Size;
        }

        var endRow = new DbRow(ElementTokenType.EndObject);
        MemoryMarshal.Write(bytes.AsSpan(offset), in endRow);
        return bytes;
    }

    private static void AssertRowsEqual(ref MetaDb expected, ref MetaDb actual, int startIndex, int count)
    {
        var expectedRows = new DbRow[count];
        var actualRows = new DbRow[count];

        for (var i = 0; i < count; i++)
        {
            var cursor = CreateCursor(startIndex + i);
            expectedRows[i] = expected.Get(cursor);
            actualRows[i] = actual.Get(cursor);
        }

        Assert.Equal(expectedRows, actualRows);
    }

    public void Dispose() => _metaDb.Dispose();
}
