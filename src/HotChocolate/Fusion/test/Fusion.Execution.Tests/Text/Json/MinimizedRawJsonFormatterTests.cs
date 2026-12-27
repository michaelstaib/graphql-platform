using System.Buffers;
using System.Text;
using System.Text.Json;
using HotChocolate.Buffers;
using HotChocolate.Fusion.Execution.Nodes;
using HotChocolate.Fusion.Types;
using HotChocolate.Language;
using HotChocolate.Text.Json;
using Microsoft.Extensions.ObjectPool;

namespace HotChocolate.Fusion.Text.Json;

public sealed class MinimizedRawJsonFormatterTests : FusionTestBase
{
    private const string AllValueKindsOperation =
        """
        {
            item {
                id
                name
                description
                count
                price
                active
                tags
                scores
                child {
                    id
                    name
                    active
                    price
                    children {
                        id
                        name
                    }
                }
                children {
                    id
                }
            }
        }
        """;

    private const string AllValueKindsData =
        """
        {"item":{"id":"1","name":"Table","description":"A description that is longer than thirty-two bytes","count":3,"price":12.5,"active":true,"tags":["a","b",null],"scores":[],"child":{"id":"2","name":null,"active":false,"children":[{"id":"3","name":""},{"id":"4","name":"x"}]},"children":null}}
        """;

    private const string AllValueKindsResult =
        """
        {"item":{"id":"1","name":"Table","description":"A description that is longer than thirty-two bytes","count":3,"price":12.5,"active":true,"tags":["a","b",null],"scores":[],"child":{"id":"2","name":null,"active":false,"price":null,"children":[{"id":"3","name":""},{"id":"4","name":"x"}]},"children":null}}
        """;

    private static readonly FusionSchemaDefinition s_schema = ComposeSchema(
        """
        type Query {
          item: Item
          entities: [Entity]
        }

        interface Entity {
          id: ID!
        }

        type Item implements Entity {
          id: ID!
          name: String
          description: String
          count: Int
          price: Float
          active: Boolean
          tags: [String]
          scores: [Int]
          matrix: [[Int]]
          child: Item
          children: [Item]
        }

        type Tag implements Entity {
          id: ID!
          label: String
        }
        """);

    [Fact]
    public void Write_Should_WriteSameBytesAsPropertyRowPath_When_ObjectsHoldValuesOfEveryKind()
    {
        // arrange
        var operation = Compile(AllValueKindsOperation);
        using var document = Materialize(operation, AllValueKindsData);

        // act
        var nameTables = Write(document, WriteMode.NameTables);
        var propertyRows = Write(document, WriteMode.PropertyRows);
        var reference = Write(document, WriteMode.Reference);

        // assert
        Assert.Equal(AllValueKindsResult, Encoding.UTF8.GetString(nameTables));
        Assert.Equal(propertyRows, nameTables);
        Assert.Equal(reference, nameTables);
    }

    [Theory]
    [InlineData(
        2,
        """
        {"item":{"id":"i0","name":"n1","count":10,"price":2.1,"active":true,"child":{"id":"c1","name":"d0"},"children":[{"id":"e1","name":"f0"},{"id":"g1","name":"h0"}]}}
        """)]
    [InlineData(
        3,
        """
        {"item":{"id":"i0","name":"n1","count":12,"price":2.0,"active":true,"child":{"id":"c2","name":"d0"},"children":[{"id":"e1","name":"f2"},{"id":"g0","name":"h1"}]}}
        """)]
    public void Write_Should_WriteSameBytesAsPropertyRowPath_When_LeavesComeFromDifferentSources(
        int sourceCount,
        string expected)
    {
        // arrange
        // every source holds its own index in each value, and the leaves use the sources in turn
        var operation = Compile(
            """
            {
                item {
                    id
                    name
                    count
                    price
                    active
                    child {
                        id
                        name
                    }
                    children {
                        id
                        name
                    }
                }
            }
            """);
        var data = new string[sourceCount];

        for (var i = 0; i < sourceCount; i++)
        {
            data[i] =
                $$$"""
                {"item":{"id":"i{{{i}}}","name":"n{{{i}}}","count":1{{{i}}},"price":2.{{{i}}},"active":true,"child":{"id":"c{{{i}}}","name":"d{{{i}}}"},"children":[{"id":"e{{{i}}}","name":"f{{{i}}}"},{"id":"g{{{i}}}","name":"h{{{i}}}"}]}}
                """;
        }

        using var document = Materialize(operation, data);

        // act
        var nameTables = Write(document, WriteMode.NameTables);
        var propertyRows = Write(document, WriteMode.PropertyRows);
        var reference = Write(document, WriteMode.Reference);

        // assert
        Assert.Equal(expected, Encoding.UTF8.GetString(nameTables));
        Assert.Equal(propertyRows, nameTables);
        Assert.Equal(reference, nameTables);
    }

    [Fact]
    public void Write_Should_WriteSameBytesAsPropertyRowPath_When_NameTokensAreAtTheBlockSizeLimit()
    {
        // arrange
        // a name of 28 bytes is the longest one whose token fits a block
        var operation = Compile(
            """
            {
                item {
                    n: name
                    aliasWithTwentyEightBytes000: name
                    aliasWithTwentyNineBytes00000: name
                    aliasThatIsMuchLongerThanTheBlockSizeOfThirtyTwoBytes: name
                    id
                }
            }
            """);
        using var document = Materialize(
            operation,
            """
            {"item":{"n":"Table","aliasWithTwentyEightBytes000":"Table","aliasWithTwentyNineBytes00000":"Table","aliasThatIsMuchLongerThanTheBlockSizeOfThirtyTwoBytes":"Table","id":"1"}}
            """);

        // act
        var nameTables = Write(document, WriteMode.NameTables);
        var propertyRows = Write(document, WriteMode.PropertyRows);
        var reference = Write(document, WriteMode.Reference);

        // assert
        Assert.Equal(
            """
            {"item":{"n":"Table","aliasWithTwentyEightBytes000":"Table","aliasWithTwentyNineBytes00000":"Table","aliasThatIsMuchLongerThanTheBlockSizeOfThirtyTwoBytes":"Table","id":"1"}}
            """,
            Encoding.UTF8.GetString(nameTables));
        Assert.Equal(propertyRows, nameTables);
        Assert.Equal(reference, nameTables);
    }

    [Fact]
    public void Write_Should_SkipInternalProperties_When_TheyAreFirstLastOrAllPropertiesOfAnObject()
    {
        // arrange
        var operation = Compile(
            """
            {
                item {
                    id @fusion__requirement
                    name
                    count @fusion__requirement
                    active
                    child {
                        id @fusion__requirement
                        name @fusion__requirement
                    }
                    children {
                        id
                        name @fusion__requirement
                    }
                    price @fusion__requirement
                }
            }
            """);
        using var document = Materialize(
            operation,
            """
            {"item":{"id":"1","name":"Table","count":3,"active":true,"child":{"id":"2","name":"a"},"children":[{"id":"3","name":"b"},{"id":"4","name":"c"}],"price":1.5}}
            """);

        // act
        var nameTables = Write(document, WriteMode.NameTables);
        var propertyRows = Write(document, WriteMode.PropertyRows);
        var reference = Write(document, WriteMode.Reference);

        // assert
        Assert.Equal(
            """{"item":{"name":"Table","active":true,"child":{},"children":[{"id":"3"},{"id":"4"}]}}""",
            Encoding.UTF8.GetString(nameTables));
        Assert.Equal(propertyRows, nameTables);
        Assert.Equal(reference, nameTables);
    }

    [Theory]
    [InlineData(0ul, """{"item":{"name":"Table","child":{}}}""")]
    [InlineData(1ul, """{"item":{"name":"Table","child":{"id":"2"},"id":"1","active":true}}""")]
    [InlineData(2ul, """{"item":{"name":"Table","child":{"name":"a"},"count":3}}""")]
    [InlineData(3ul, """{"item":{"name":"Table","child":{"id":"2","name":"a"},"id":"1","active":true,"count":3}}""")]
    public void Write_Should_SkipExcludedProperties_When_SelectionsAreConditional(
        ulong includeFlags,
        string expected)
    {
        // arrange
        // the first flag stands for $a and the second one for $b
        var operation = Compile(
            """
            query($a: Boolean!, $b: Boolean!) {
                item {
                    id @include(if: $a)
                    name
                    count @include(if: $b)
                    child {
                        id @include(if: $a)
                        name @include(if: $b)
                    }
                    active @include(if: $a)
                }
            }
            """);
        using var document = Materialize(
            operation,
            """{"item":{"id":"1","name":"Table","count":3,"child":{"id":"2","name":"a"},"active":true}}""",
            includeFlags);

        // act
        var nameTables = Write(document, WriteMode.NameTables);
        var propertyRows = Write(document, WriteMode.PropertyRows);
        var reference = Write(document, WriteMode.Reference);

        // assert
        Assert.Equal(expected, Encoding.UTF8.GetString(nameTables));
        Assert.Equal(propertyRows, nameTables);
        Assert.Equal(reference, nameTables);
    }

    [Theory]
    [InlineData(0ul, """{"item":{"id":"1","active":true,"name":"Table","count":3}}""")]
    [InlineData(ulong.MaxValue, """{"item":{"id":"1","active":true}}""")]
    public void Write_Should_SkipExcludedProperties_When_FragmentIsDeferred(ulong deferFlags, string expected)
    {
        // arrange
        var operation = Compile(
            """
            {
                item {
                    id
                    ... @defer {
                        name
                        count
                    }
                    active
                }
            }
            """);
        using var document = Materialize(
            operation,
            """{"item":{"id":"1","name":"Table","count":3,"active":true}}""",
            deferFlags: deferFlags);

        // act
        var nameTables = Write(document, WriteMode.NameTables);
        var propertyRows = Write(document, WriteMode.PropertyRows);
        var reference = Write(document, WriteMode.Reference);

        // assert
        Assert.Equal(expected, Encoding.UTF8.GetString(nameTables));
        Assert.Equal(propertyRows, nameTables);
        Assert.Equal(reference, nameTables);
    }

    [Fact]
    public void Write_Should_WriteSameBytesAsPropertyRowPath_When_ListElementsHaveDifferentTypes()
    {
        // arrange
        // __typename is written from the selection set, every other leaf from the source data
        var operation = Compile(
            """
            {
                entities {
                    __typename
                    id
                    ... on Item {
                        name
                        count
                    }
                    ... on Tag {
                        label
                    }
                }
            }
            """);
        using var document = Materialize(
            operation,
            """
            {"entities":[{"__typename":"Item","id":"1","name":"a","count":1},{"__typename":"Tag","id":"2","label":"b"},null,{"__typename":"Item","id":"3","name":null,"count":2}]}
            """);

        // act
        var nameTables = Write(document, WriteMode.NameTables);
        var propertyRows = Write(document, WriteMode.PropertyRows);
        var reference = Write(document, WriteMode.Reference);

        // assert
        Assert.Equal(
            """
            {"entities":[{"__typename":"Item","id":"1","name":"a","count":1},{"__typename":"Tag","id":"2","label":"b"},null,{"__typename":"Item","id":"3","name":null,"count":2}]}
            """,
            Encoding.UTF8.GetString(nameTables));
        Assert.Equal(propertyRows, nameTables);
        Assert.Equal(reference, nameTables);
    }

    [Fact]
    public void Write_Should_WriteSameBytesAsPropertyRowPath_When_RowsAndSourceDataSpanChunks()
    {
        // arrange
        // 400 objects and source segments of 1000 bytes make rows and values cross chunks
        var operation = Compile(
            """
            {
                item {
                    children {
                        id
                        name
                        count
                        active
                    }
                }
            }
            """);

        // ids and counts come from the first source, names and booleans from the second one
        var first = new StringBuilder("""{"item":{"children":[""");
        var second = new StringBuilder("""{"item":{"children":[""");
        var result = new StringBuilder("""{"item":{"children":[""");

        for (var i = 0; i < 400; i++)
        {
            if (i > 0)
            {
                first.Append(',');
                second.Append(',');
                result.Append(',');
            }

            var name = new string('n', i % 70);
            var active = i % 2 == 0 ? "true" : "false";
            first.Append($$"""{"id":"a{{i}}","name":"a{{name}}","count":1{{i}},"active":{{active}}}""");
            second.Append($$"""{"id":"b{{i}}","name":"b{{name}}","count":2{{i}},"active":{{active}}}""");
            result.Append($$"""{"id":"a{{i}}","name":"b{{name}}","count":1{{i}},"active":{{active}}}""");
        }

        var expected = result.Append("]}}").ToString();
        using var document = Materialize(
            operation,
            [first.Append("]}}").ToString(), second.Append("]}}").ToString()],
            sourceSegmentSize: 1000);

        // act
        var nameTables = Write(document, WriteMode.NameTables);
        var propertyRows = Write(document, WriteMode.PropertyRows);
        var reference = Write(document, WriteMode.Reference);

        // assert
        Assert.Equal(expected, Encoding.UTF8.GetString(nameTables));
        Assert.Equal(propertyRows, nameTables);
        Assert.Equal(reference, nameTables);
    }

    [Fact]
    public void Write_Should_WriteSameBytesAsPropertyRowPath_When_NestingReachesTheDepthLimit()
    {
        // arrange
        // the data object, the item and 62 children are the 64 objects the writer allows
        const int children = 62;
        var operation = Compile(CreateNestedOperation(children));
        using var document = MaterializeNested(operation, children);
        var expected = new StringBuilder("""{"item":""");

        for (var i = 0; i < children; i++)
        {
            expected.Append("""{"id":"1","child":""");
        }

        expected.Append("""{"id":"1","child":null}""").Append('}', children + 1);

        // act
        var nameTables = Write(document, WriteMode.NameTables);
        var propertyRows = Write(document, WriteMode.PropertyRows);

        // assert
        Assert.Equal(expected.ToString(), Encoding.UTF8.GetString(nameTables));
        Assert.Equal(propertyRows, nameTables);
    }

    [Theory]
    [InlineData(WriteMode.NameTables)]
    [InlineData(WriteMode.PropertyRows)]
    public void Write_Should_Throw_When_NestingExceedsTheDepthLimit(WriteMode mode)
    {
        // arrange
        const int children = 63;
        var operation = Compile(CreateNestedOperation(children));
        using var document = MaterializeNested(operation, children);

        // act
        void Act() => Write(document, mode);

        // assert
        Assert.Equal(
            "The JSON depth is exceeds the max allowed depth.",
            Assert.Throws<InvalidOperationException>(Act).Message);
    }

    [Fact]
    public void Write_Should_ReadPropertyRows_When_RowsDifferFromTheObjectTemplate()
    {
        // arrange
        // property rows: name, id, count marked as excluded, and active as the template has it
        var operation = Compile(
            """
            {
                item {
                    id
                    name
                    count
                    active
                }
            }
            """);
        using var document = new CompositeResultDocument(CommonTestExtensions.CreateArena(), operation, 0);
        var item = document.Data.GetProperty("item");
        var selectionSet = operation.GetSelectionSet(item.AssertSelection());
        var selections = selectionSet.Selections;
        ref var metaDb = ref document._metaDb;

        var start = metaDb.AppendStartObject(
            item.Cursor.Value,
            selectionSet.Id,
            selections.Length,
            CompositeResultDocument.ElementFlags.None);

        int[] order = [1, 0, 2, 3];

        foreach (var index in order)
        {
            metaDb.AppendEmptyProperty(
                start.Value,
                selections[index].Id,
                index == 2
                    ? CompositeResultDocument.ElementFlags.IsExcluded
                    : CompositeResultDocument.ElementFlags.IsNullable);
        }

        metaDb.AppendEndObject();
        metaDb.ReplaceValue(
            item.Cursor,
            ElementTokenType.Reference,
            location: start.Value);

        // act
        var nameTables = Write(document, WriteMode.NameTables);
        var propertyRows = Write(document, WriteMode.PropertyRows);
        var reference = Write(document, WriteMode.Reference);

        // assert
        Assert.Equal(
            """{"item":{"name":null,"id":null,"active":null}}""",
            Encoding.UTF8.GetString(nameTables));
        Assert.Equal(propertyRows, nameTables);
        Assert.Equal(reference, nameTables);
    }

    [Fact]
    public void Write_Should_ReadPropertyRows_When_RowCountDiffersFromTheObjectTemplate()
    {
        // arrange
        // three property rows name the only selection of the selection set
        var operation = Compile(
            """
            {
                item {
                    id
                }
            }
            """);
        using var document = new CompositeResultDocument(CommonTestExtensions.CreateArena(), operation, 0);
        var item = document.Data.GetProperty("item");
        var selectionSet = operation.GetSelectionSet(item.AssertSelection());
        ref var metaDb = ref document._metaDb;

        var start = metaDb.AppendStartObject(
            item.Cursor.Value,
            selectionSet.Id,
            propertyCount: 3,
            CompositeResultDocument.ElementFlags.None);

        for (var i = 0; i < 3; i++)
        {
            metaDb.AppendEmptyProperty(
                start.Value,
                selectionSet.Selections[0].Id,
                CompositeResultDocument.ElementFlags.None);
        }

        metaDb.AppendEndObject();
        metaDb.ReplaceValue(
            item.Cursor,
            ElementTokenType.Reference,
            location: start.Value);

        // act
        var nameTables = Write(document, WriteMode.NameTables);
        var propertyRows = Write(document, WriteMode.PropertyRows);
        var reference = Write(document, WriteMode.Reference);

        // assert
        Assert.Equal(
            """{"item":{"id":null,"id":null,"id":null}}""",
            Encoding.UTF8.GetString(nameTables));
        Assert.Equal(propertyRows, nameTables);
        Assert.Equal(reference, nameTables);
    }

    [Fact]
    public void Write_Should_AddQuotes_When_SourceStringDoesNotStartWithAQuote()
    {
        // arrange
        // the value row of name becomes a string row that holds the location of a number
        var operation = Compile(
            """
            {
                item {
                    id
                    name
                    count
                }
            }
            """);
        using var document = Materialize(
            operation,
            """
            {"item":{"id":"1","name":12345,"count":7,"padding":"keeps the values away from the end of the data"}}
            """);
        var name = document.Data.GetProperty("item").GetProperty("name");
        var row = document._metaDb.Get(name.Cursor);
        document._metaDb.ReplaceValue(
            name.Cursor,
            ElementTokenType.String,
            location: row.Location,
            sizeOrLength: row.SizeOrLength,
            sourceDocumentId: row.SourceDocumentId,
            flags: row.Flags);

        // act
        var nameTables = Write(document, WriteMode.NameTables);
        var propertyRows = Write(document, WriteMode.PropertyRows);
        var reference = Write(document, WriteMode.Reference);

        // assert
        Assert.Equal(
            """{"item":{"id":"1","name":"12345","count":7}}""",
            Encoding.UTF8.GetString(nameTables));
        Assert.Equal(propertyRows, nameTables);
        Assert.Equal(reference, nameTables);
    }

    [Fact]
    public void Write_Should_WriteLongSourceStrings_When_StringExceedsBlockSize()
    {
        // arrange
        var operation = Compile(
            """
            {
                item {
                    children {
                        id
                        name
                        count
                    }
                }
            }
            """);
        var medium = new string('m', 48);
        var large = new string('L', 2500);
        var payload =
            $$$"""{"item":{"children":[{"id":"1","name":"{{{medium}}}","count":1}"""
            + $$$""",{"id":"2","name":"{{{large}}}","count":2}]}}""";
        using var document = Materialize(operation, [payload], sourceSegmentSize: 1024);

        // act
        var nameTables = Write(document, WriteMode.NameTables);
        var propertyRows = Write(document, WriteMode.PropertyRows);
        var reference = Write(document, WriteMode.Reference);

        // assert
        Assert.Equal(payload, Encoding.UTF8.GetString(nameTables));
        Assert.Equal(propertyRows, nameTables);
        Assert.Equal(reference, nameTables);
    }

    [Fact]
    public void Write_Should_WriteValuesFromAllSources_When_SourceCountExceedsChunkCache()
    {
        // arrange
        // 20 source documents take turns in the 16 slots of the cache of source chunks
        const int sourceCount = 20;
        var operation = Compile(
            """
            {
                item {
                    children {
                        id
                        name
                        count
                    }
                }
            }
            """);
        var sources = new string[sourceCount];
        var expected = new StringBuilder("""{"item":{"children":[""");

        for (var s = 0; s < sourceCount; s++)
        {
            var sb = new StringBuilder("""{"item":{"children":[""");

            for (var i = 0; i < sourceCount; i++)
            {
                if (i > 0)
                {
                    sb.Append(',');
                }

                sb.Append(
                    $$"""{"id":"s{{s}}_i{{i}}","name":"long_name_value_exceeding_block_size"""
                    + $$"""_{{s}}_{{i}}","count":{{(s * 100) + i}}}""");
            }

            sources[s] = sb.Append("]}}").ToString();
        }

        // FillValue rotates source index per leaf (3 leaves per child).
        var leaf = 0;
        for (var i = 0; i < sourceCount; i++)
        {
            if (i > 0)
            {
                expected.Append(',');
            }

            var sId = leaf++ % sourceCount;
            var sName = leaf++ % sourceCount;
            var sCount = leaf++ % sourceCount;
            expected.Append(
                $$"""{"id":"s{{sId}}_i{{i}}","name":"long_name_value_exceeding_block_size"""
                + $$"""_{{sName}}_{{i}}","count":{{(sCount * 100) + i}}}""");
        }

        expected.Append("]}}");
        using var document = Materialize(operation, sources);

        // act
        var nameTables = Write(document, WriteMode.NameTables);
        var propertyRows = Write(document, WriteMode.PropertyRows);
        var reference = Write(document, WriteMode.Reference);

        // assert
        Assert.Equal(expected.ToString(), Encoding.UTF8.GetString(nameTables));
        Assert.Equal(propertyRows, nameTables);
        Assert.Equal(reference, nameTables);
    }

    [Fact]
    public void Write_Should_WriteSharedObjectInFull_When_BufferWriterReusesItsSpan()
    {
        // arrange
        var operation = Compile(
            """
            {
                item {
                    children {
                        name
                    }
                }
            }
            """);

        // The first child moves the start of the shared object to position 1100 of the 2048 byte
        // span, so its 1098 byte value does not fit into the rest of that span.
        var first = new string('f', 1067);
        var shared = new string('s', 1096);
        var payload =
            $$$"""{"item":{"children":[{"name":"{{{first}}}"},{"name":"{{{shared}}}"},{"name":"{{{shared}}}"}]}}""";
        using var document = Materialize(operation, payload);
        var children = document.Data.GetProperty("item").GetProperty("children");
        var rows = document.CreateRowReader();
        var canonicalRows = document.CreateRowReader();
        var isShared = document.TryShareLeafEntity(
            ref rows,
            ref canonicalRows,
            children[2].Cursor,
            document.GetStartCursor(children[2].Cursor),
            document.GetStartCursor(children[1].Cursor),
            otherLeafRowOffsets: []);
        var buffer = new ReusedSpanBufferWriter();
        var writer = new JsonWriter(
            buffer,
            new JsonWriterOptions { Indented = false, SkipValidation = true });

        // act
        new CompositeResultDocument.MinimizedRawJsonFormatter(document, useNameTables: true)
            .Write(writer);

        // assert
        Assert.True(isShared);
        Assert.Equal(payload, Encoding.UTF8.GetString(buffer.ToArray()));
    }

    [Theory]
    [InlineData(900)]
    [InlineData(2007)]
    public void Write_Should_WriteSharedObjectInFull_When_CachedJsonDoesNotFitIntoSpan(int nameLength)
    {
        // arrange
        // the shorter object fits twice into a span of 2048 bytes, the longer one only without padding
        var operation = Compile(
            """
            {
                item {
                    children {
                        name
                    }
                }
            }
            """);
        var shared = $$$"""{"name":"{{{new string('s', nameLength)}}}"}""";
        var data = $$$"""{"item":{"children":[{{{shared}}},{{{shared}}},{{{shared}}}]}}""";
        using var document = Materialize(operation, data);
        var children = document.Data.GetProperty("item").GetProperty("children");
        var isShared =
            Share(document, children[1], canonical: children[0])
            && Share(document, children[2], canonical: children[0]);
        var buffer = new ReusedSpanBufferWriter();

        // act
        Write(document, buffer);
        var nameTables = buffer.ToArray();
        var reference = Write(document, WriteMode.Reference);

        // assert
        Assert.True(isShared);
        Assert.Equal(data, Encoding.UTF8.GetString(nameTables));
        Assert.Equal(reference, nameTables);
    }

    [Theory]
    [InlineData(0, """{"item":{"children":[{"name":"new"},{"name":"old"},{"name":"new"}]}}""")]
    [InlineData(1, """{"item":{"children":[{"name":"old"},{"name":"new"},{"name":"new"}]}}""")]
    public void Write_Should_KeepObjectsApart_When_LeafValuesReplaceValueOfSharedObject(
        int replacedIndex,
        string expected)
    {
        // arrange
        var operation = Compile(
            """
            {
                item {
                    children {
                        name
                    }
                }
            }
            """);
        using var document = Materialize(
            operation,
            """{"item":{"children":[{"name":"old"},{"name":"old"},{"name":"new"}]}}""");
        var children = document.Data.GetProperty("item").GetProperty("children");
        var rows = document.CreateRowReader();
        var canonicalRows = document.CreateRowReader();
        var isShared = document.TryShareLeafEntity(
            ref rows,
            ref canonicalRows,
            children[1].Cursor,
            document.GetStartCursor(children[1].Cursor),
            document.GetStartCursor(children[0].Cursor),
            otherLeafRowOffsets: []);
        var newName = new CompositeResultDocument.LeafValuePayload(
            document._metaDb.Get(children[2].GetProperty("name").Cursor));

        // act
        document.AssignLeafValues(
            ref rows,
            document.GetStartCursor(children[replacedIndex].Cursor),
            fieldRowOffsets: [1],
            fieldValues: [newName],
            requiredRows: 2);

        // assert
        Assert.True(isShared);
        Assert.Equal(expected, Encoding.UTF8.GetString(Write(document, WriteMode.NameTables)));
        Assert.Equal(expected, Encoding.UTF8.GetString(Write(document, WriteMode.PropertyRows)));
        Assert.Equal(expected, Encoding.UTF8.GetString(Write(document, WriteMode.Reference)));
    }

    [Fact]
    public void Write_Should_WriteSameBytesAsPropertyRowPath_When_ListsHoldLists()
    {
        // arrange
        var operation = Compile(
            """
            {
                item {
                    id
                    matrix
                    name
                }
            }
            """);
        using var document = Materialize(
            operation,
            """{"item":{"id":"1","matrix":[[1,2],[],null,[3,null]],"name":"Table"}}""");

        // act
        var nameTables = Write(document, WriteMode.NameTables);
        var propertyRows = Write(document, WriteMode.PropertyRows);
        var reference = Write(document, WriteMode.Reference);

        // assert
        Encoding.UTF8.GetString(nameTables).MatchInlineSnapshot(
            """
            {"item":{"id":"1","matrix":[[1,2],[],null,[3,null]],"name":"Table"}}
            """);
        Assert.Equal(propertyRows, nameTables);
        Assert.Equal(reference, nameTables);
    }

    [Fact]
    public void Write_Should_FollowReferencesToReferences_When_UpgradedObjectHoldsObjectsAndLists()
    {
        // arrange
        // a slot of the upgraded item refers to a slot of the first item, which refers to its value
        var operation = Compile(
            """
            {
                item {
                    id
                    child {
                        name
                    }
                    tags
                    children {
                        id
                    }
                }
            }
            """);
        using var document = Materialize(
            operation,
            """{"item":{"id":"1","child":{"name":"a"},"tags":["x",null],"children":[{"id":"2"}]}}""");
        var item = document.Data.GetProperty("item");
        document.UpgradeObject(item, operation.GetSelectionSet(item.AssertSelection()));

        // act
        var nameTables = Write(document, WriteMode.NameTables);
        var propertyRows = Write(document, WriteMode.PropertyRows);

        // assert
        Encoding.UTF8.GetString(nameTables).MatchInlineSnapshot(
            """
            {"item":{"id":"1","child":{"name":"a"},"tags":["x",null],"children":[{"id":"2"}]}}
            """);
        Assert.Equal(propertyRows, nameTables);
    }

    [Fact]
    public void Write_Should_WriteSourceObjectsAndArrays_When_SourceValuesAreNotLeaves()
    {
        // arrange
        // scores and both elements of tags hold an object or an array of a second source
        var operation = Compile(
            """
            {
                item {
                    id
                    tags
                    scores
                    name
                }
            }
            """);
        using var document = Materialize(
            operation,
            """{"item":{"id":"1","tags":[null,null],"name":"Table"}}""");
        var payload = """{"a":{"b":[1,{}]},"d":[{"e":null},[]]}"""u8.ToArray();
        var source = SourceResultDocument.Parse(CommonTestExtensions.CreateArena(), payload, payload.Length).Root;
        var item = document.Data.GetProperty("item");
        var tags = item.GetProperty("tags");
        tags[0].SetLeafValue(source.GetProperty("a"));
        tags[1].SetLeafValue(source.GetProperty("d"));
        item.GetProperty("scores").SetLeafValue(source.GetProperty("a"));

        // act
        var nameTables = Write(document, WriteMode.NameTables);
        var propertyRows = Write(document, WriteMode.PropertyRows);
        var reference = Write(document, WriteMode.Reference);

        // assert
        Encoding.UTF8.GetString(nameTables).MatchInlineSnapshot(
            """
            {"item":{"id":"1","tags":[{"b":[1,{}]},[{"e":null},[]]],"scores":{"b":[1,{}]},"name":"Table"}}
            """);
        Assert.Equal(propertyRows, nameTables);
        Assert.Equal(reference, nameTables);
    }

    [Fact]
    public void Write_Should_ReadPropertyRows_When_SelectionSetHasNoNameTable()
    {
        // arrange
        // the start row names a selection, and only a selection set has a name table
        var operation = Compile(
            """
            {
                item {
                    id
                    name
                }
            }
            """);
        using var document = new CompositeResultDocument(CommonTestExtensions.CreateArena(), operation, 0);
        var item = document.Data.GetProperty("item");
        var selections = operation.GetSelectionSet(item.AssertSelection()).Selections;
        ref var metaDb = ref document._metaDb;

        var start = metaDb.AppendStartObject(
            item.Cursor.Value,
            selections[0].Id,
            selections.Length,
            CompositeResultDocument.ElementFlags.None);

        foreach (var selection in selections)
        {
            metaDb.AppendEmptyProperty(
                start.Value,
                selection.Id,
                CompositeResultDocument.ElementFlags.None);
        }

        metaDb.AppendEndObject();
        metaDb.ReplaceValue(
            item.Cursor,
            ElementTokenType.Reference,
            location: start.Value);

        // act
        var nameTables = Write(document, WriteMode.NameTables);
        var propertyRows = Write(document, WriteMode.PropertyRows);
        var reference = Write(document, WriteMode.Reference);

        // assert
        Encoding.UTF8.GetString(nameTables).MatchInlineSnapshot(
            """
            {"item":{"id":null,"name":null}}
            """);
        Assert.Equal(propertyRows, nameTables);
        Assert.Equal(reference, nameTables);
    }

    [Fact]
    public void Write_Should_WriteEmptyString_When_SourceStringHasNoBytes()
    {
        // arrange
        // the value row of name becomes a string row without a length
        var operation = Compile(
            """
            {
                item {
                    id
                    name
                    count
                }
            }
            """);
        using var document = Materialize(
            operation,
            """
            {"item":{"id":"1","name":"Table","count":7,"padding":"keeps the values away from the end of the data"}}
            """);
        var name = document.Data.GetProperty("item").GetProperty("name");
        var row = document._metaDb.Get(name.Cursor);
        document._metaDb.ReplaceValue(
            name.Cursor,
            ElementTokenType.String,
            location: row.Location,
            sizeOrLength: 0,
            sourceDocumentId: row.SourceDocumentId,
            flags: row.Flags);

        // act
        var nameTables = Write(document, WriteMode.NameTables);
        var propertyRows = Write(document, WriteMode.PropertyRows);
        var reference = Write(document, WriteMode.Reference);

        // assert
        Encoding.UTF8.GetString(nameTables).MatchInlineSnapshot(
            """
            {"item":{"id":"1","name":"","count":7}}
            """);
        Assert.Equal(propertyRows, nameTables);
        Assert.Equal(reference, nameTables);
    }

    [Theory]
    [InlineData(2046)]
    [InlineData(2047)]
    [InlineData(5000)]
    public void Write_Should_WriteSameBytesAsPropertyRowPath_When_StringLengthIsAroundTheInlineLimit(
        int length)
    {
        // arrange
        // only the single span has room for the blocks of the longest inline value, 2046 characters
        var operation = Compile(
            """
            {
                item {
                    id
                    name
                    count
                }
            }
            """);
        var name = new string('n', length);
        using var document = Materialize(
            operation,
            $$$"""{"item":{"id":"1","name":"{{{name}}}","count":7,"padding":"{{{name}}}"}}""");

        // act
        var singleSpan = WriteIntoSingleSpan(document);
        var nameTables = Write(document, WriteMode.NameTables);
        var propertyRows = Write(document, WriteMode.PropertyRows);
        var reference = Write(document, WriteMode.Reference);

        // assert
        Assert.Equal(
            $$$"""{"item":{"id":"1","name":"{{{name}}}","count":7}}""",
            Encoding.UTF8.GetString(singleSpan));
        Assert.Equal(nameTables, singleSpan);
        Assert.Equal(propertyRows, singleSpan);
        Assert.Equal(reference, singleSpan);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(15)]
    [InlineData(16)]
    [InlineData(40)]
    public void Write_Should_WriteSameBytesAsPropertyRowPath_When_ValuesAreCloseToTheEndOfSourceData(
        int paddingLength)
    {
        // arrange
        // a padding of 16 characters is the shortest one that leaves a readable block at the count
        var operation = Compile(
            """
            {
                item {
                    id
                    name
                    count
                }
            }
            """);
        var padding = new string('p', paddingLength);
        using var document = Materialize(
            operation,
            $$$"""{"item":{"id":"1","name":"Table","count":7,"padding":"{{{padding}}}"}}""");

        // act
        var nameTables = Write(document, WriteMode.NameTables);
        var propertyRows = Write(document, WriteMode.PropertyRows);
        var reference = Write(document, WriteMode.Reference);

        // assert
        Encoding.UTF8.GetString(nameTables).MatchInlineSnapshot(
            """
            {"item":{"id":"1","name":"Table","count":7}}
            """);
        Assert.Equal(propertyRows, nameTables);
        Assert.Equal(reference, nameTables);
    }

    [Fact]
    public void Write_Should_WriteEscapesAsTheyAre_When_SourceStringsHoldEscapes()
    {
        // arrange
        var operation = Compile(
            """
            {
                item {
                    id
                    name
                    count
                }
            }
            """);
        using var document = Materialize(
            operation,
            """
            {"item":{"id":"1","name":"a\"b\\c\u00e9\n\t\/","count":7,"padding":"keeps the values away from the end"}}
            """);

        // act
        var nameTables = Write(document, WriteMode.NameTables);
        var propertyRows = Write(document, WriteMode.PropertyRows);
        var reference = Write(document, WriteMode.Reference);

        // assert
        Encoding.UTF8.GetString(nameTables).MatchInlineSnapshot(
            """
            {"item":{"id":"1","name":"a\"b\\c\u00e9\n\t\/","count":7}}
            """);
        Assert.Equal(propertyRows, nameTables);
        Assert.Equal(reference, nameTables);
    }

    [Fact]
    public void Write_Should_WriteSameBytesAsPropertyRowPath_When_SourceDataFillsChunksOfEverySize()
    {
        // arrange
        // the data of 7000 objects fills a source chunk of every size up to the largest, 128 KB
        var operation = Compile(
            """
            {
                item {
                    children {
                        id
                        name
                        count
                        active
                    }
                }
            }
            """);
        var data = CreateChildren(7000);
        using var document = Materialize(operation, data);

        // act
        var nameTables = Write(document, WriteMode.NameTables);
        var propertyRows = Write(document, WriteMode.PropertyRows);
        var reference = Write(document, WriteMode.Reference);

        // assert
        Assert.Equal(data, Encoding.UTF8.GetString(nameTables));
        Assert.Equal(propertyRows, nameTables);
        Assert.Equal(reference, nameTables);
    }

    [Fact]
    public void Write_Should_WriteSameBytesAsPropertyRowPath_When_ValueLiesInFrontOfCachedChunk()
    {
        // arrange
        // `id` is written first, and `count` starts one byte in front of the chunk that holds it
        var operation = Compile(
            """
            {
                item {
                    id
                    count
                }
            }
            """);
        const string dataStart = "{\"item\":{\"padding\":\"";
        const string countName = "\",\"count\":";
        var idChunk = SourceResultDocument.EncodeDataLocation(ChunkSchedule.RampLength + 1, 0);
        var countStart = (int)SourceResultDocument.PackedToLinear(idChunk) - 1;
        var padding = new string('p', countStart - dataStart.Length - countName.Length);
        var data = dataStart + padding + countName + "123,\"id\":\"1\"}}";
        using var document = Materialize(operation, data);

        // act
        var nameTables = Write(document, WriteMode.NameTables);
        var propertyRows = Write(document, WriteMode.PropertyRows);
        var reference = Write(document, WriteMode.Reference);

        // assert
        Assert.Equal(
            idChunk - 1,
            SourceResultDocument.LinearToPacked(data.IndexOf("123", StringComparison.Ordinal)));
        Encoding.UTF8.GetString(nameTables).MatchInlineSnapshot(
            """
            {"item":{"id":"1","count":123}}
            """);
        Assert.Equal(reference, nameTables);
        Assert.Equal(reference, propertyRows);
    }

    [Fact]
    public void Write_Should_WriteSameBytesAsReference_When_OutputSpansFillUp()
    {
        // arrange
        // the 300 objects fill several output spans of 2048 bytes at different properties
        var operation = Compile(
            """
            {
                item {
                    children {
                        id
                        name
                        count
                        active
                    }
                }
            }
            """);
        var data = CreateChildren(300);
        using var document = Materialize(operation, data);
        var buffer = new ReusedSpanBufferWriter();

        // act
        Write(document, buffer);
        var nameTables = buffer.ToArray();
        var reference = Write(document, WriteMode.Reference);

        // assert
        Assert.Equal(data, Encoding.UTF8.GetString(nameTables));
        Assert.Equal(reference, nameTables);
    }

    [Fact]
    public void Write_Should_WriteSharedObjectsFromCache_When_ObjectsFollowTheirCanonicalObject()
    {
        // arrange
        // the second list starts with a shared object, which is written without a list separator
        var operation = Compile(
            """
            {
                item {
                    children {
                        children {
                            name
                        }
                    }
                }
            }
            """);
        using var document = Materialize(
            operation,
            """
            {"item":{"children":[{"children":[{"name":"a"},{"name":"b"}]},{"children":[{"name":"a"},{"name":"b"}]}]}}
            """);
        var lists = document.Data.GetProperty("item").GetProperty("children");
        var first = lists[0].GetProperty("children");
        var second = lists[1].GetProperty("children");
        var isShared =
            Share(document, second[0], canonical: first[0])
            && Share(document, second[1], canonical: first[1]);

        // act
        var nameTables = WriteIntoSingleSpan(document);
        var reference = Write(document, WriteMode.Reference);

        // assert
        Assert.True(isShared);
        Encoding.UTF8.GetString(nameTables).MatchInlineSnapshot(
            """
            {"item":{"children":[{"children":[{"name":"a"},{"name":"b"}]},{"children":[{"name":"a"},{"name":"b"}]}]}}
            """);
        Assert.Equal(reference, nameTables);
    }

    [Fact]
    public void Write_Should_WriteSharedObjectInFull_When_CacheHoldsSixteenObjects()
    {
        // arrange
        // each of the first 18 objects is the canonical object of the one 18 places after it
        const int canonicalCount = 18;
        var operation = Compile(
            """
            {
                item {
                    children {
                        name
                    }
                }
            }
            """);
        var names = new StringBuilder();

        for (var i = 0; i < 2 * canonicalCount; i++)
        {
            if (i > 0)
            {
                names.Append(',');
            }

            names.Append($$"""{"name":"n{{i % canonicalCount}}"}""");
        }

        var data = $$$"""{"item":{"children":[{{{names}}}]}}""";
        using var document = Materialize(operation, data);
        var children = document.Data.GetProperty("item").GetProperty("children");
        var sharedCount = 0;

        for (var i = 0; i < canonicalCount; i++)
        {
            if (Share(document, children[canonicalCount + i], canonical: children[i]))
            {
                sharedCount++;
            }
        }

        // act
        var nameTables = WriteIntoSingleSpan(document);
        var reference = Write(document, WriteMode.Reference);

        // assert
        Assert.Equal(canonicalCount, sharedCount);
        Assert.Equal(data, Encoding.UTF8.GetString(nameTables));
        Assert.Equal(reference, nameTables);
    }

    [Theory]
    [InlineData(2037, 2029)]
    [InlineData(2049, 2019)]
    [InlineData(2049, 2030)]
    public void Write_Should_WriteSharedObjectInFull_When_CacheHasFewCompleteBlocksLeft(
        int firstLength,
        int secondLength)
    {
        // arrange
        // the 4096 byte cache has complete blocks left for the second object, only bytes, or neither
        var operation = Compile(
            """
            {
                item {
                    children {
                        name
                    }
                }
            }
            """);
        var first = $$$"""{"name":"{{{new string('f', firstLength)}}}"}""";
        var second = $$$"""{"name":"{{{new string('s', secondLength)}}}"}""";
        var data = $$$"""{"item":{"children":[{{{first}}},{{{second}}},{{{first}}},{{{second}}}]}}""";
        using var document = Materialize(operation, data);
        var children = document.Data.GetProperty("item").GetProperty("children");
        var isShared =
            Share(document, children[2], canonical: children[0])
            && Share(document, children[3], canonical: children[1]);

        // act
        var nameTables = WriteIntoSingleSpan(document);
        var reference = Write(document, WriteMode.Reference);

        // assert
        Assert.True(isShared);
        Assert.Equal(data, Encoding.UTF8.GetString(nameTables));
        Assert.Equal(reference, nameTables);
    }

    private static Operation Compile(string operationText)
    {
        var document = Utf8GraphQLParser.Parse(operationText);
        var operationDefinition = document.Definitions.OfType<OperationDefinitionNode>().First();
        var compiler = new OperationCompiler(
            s_schema,
            new DefaultObjectPool<OrderedDictionary<string, List<FieldSelectionNode>>>(
                new DefaultPooledObjectPolicy<OrderedDictionary<string, List<FieldSelectionNode>>>()));

        return compiler.Compile("1", "1", "1", operationDefinition);
    }

    private static string CreateNestedOperation(int children)
    {
        var operation = new StringBuilder("{ item { id ");

        for (var i = 0; i < children; i++)
        {
            operation.Append("child { id ");
        }

        return operation.Append("child { id } ").Append('}', children + 2).ToString();
    }

    private static CompositeResultDocument MaterializeNested(Operation operation, int children)
    {
        var document = new CompositeResultDocument(CommonTestExtensions.CreateArena(), operation, 0);
        var payload = """{"id":"1","padding":"a value that keeps the id away from the end of the data"}"""u8.ToArray();
        var source = SourceResultDocument.Parse(CommonTestExtensions.CreateArena(), payload, payload.Length);
        var current = document.Data.GetProperty("item");

        for (var i = 0; i <= children; i++)
        {
            current.SetObjectValue(operation.GetSelectionSet(current.AssertSelection()));
            current.GetProperty("id").SetLeafValue(source.Root.GetProperty("id"));
            current = current.GetProperty("child");
        }

        current.SetNullValue();
        return document;
    }

    private static CompositeResultDocument Materialize(
        Operation operation,
        string data,
        ulong includeFlags = 0,
        ulong deferFlags = 0)
        => Materialize(operation, [data], includeFlags, deferFlags);

    /// <summary>
    /// Builds the result document of <paramref name="operation"/> from the JSON data objects in
    /// <paramref name="data"/>, one per source document, taking the leaf values from the source
    /// documents in turn. A selection that the first source document has no value for stays unset.
    /// </summary>
    private static CompositeResultDocument Materialize(
        Operation operation,
        string[] data,
        ulong includeFlags = 0,
        ulong deferFlags = 0,
        int sourceSegmentSize = 0)
    {
        var document = new CompositeResultDocument(
            CommonTestExtensions.CreateArena(),
            operation,
            includeFlags,
            deferFlags);
        var sources = new SourceResultElement[data.Length];

        for (var i = 0; i < data.Length; i++)
        {
            var payload = Encoding.UTF8.GetBytes(data[i]);
            sources[i] = sourceSegmentSize == 0
                ? SourceResultDocument.Parse(CommonTestExtensions.CreateArena(), payload, payload.Length).Root
                : SourceResultDocument.Parse(CommonTestExtensions.CreateArena(), Split(payload, sourceSegmentSize)).Root;
        }

        var leafCount = 0;
        FillObject(operation, document.Data, sources, ref leafCount);
        return document;
    }

    private static void FillObject(
        Operation operation,
        CompositeResultElement target,
        SourceResultElement[] sources,
        ref int leafCount)
    {
        foreach (var property in target.EnumerateObject())
        {
            var selection = property.AssertSelection();

            if (selection.ResponseName != "__typename"
                && sources[0].TryGetProperty(selection.ResponseName, out _))
            {
                var values = Array.ConvertAll(sources, source => source.GetProperty(selection.ResponseName));
                FillValue(operation, property.Value, selection, values, ref leafCount);
            }
        }
    }

    private static void FillValue(
        Operation operation,
        CompositeResultElement target,
        Selection selection,
        SourceResultElement[] values,
        ref int leafCount)
    {
        switch (values[0].ValueKind)
        {
            case JsonValueKind.Null:
                target.SetNullValue();
                break;

            case JsonValueKind.Object:
                var typeName = values[0].TryGetProperty("__typename", out var typeNameValue)
                    ? typeNameValue.GetString()!
                    : selection.NamedType.Name;
                var type = s_schema.Types.GetType<FusionObjectTypeDefinition>(typeName);
                target.SetObjectValue(operation.GetSelectionSet(selection, type));
                FillObject(operation, target, values, ref leafCount);
                break;

            case JsonValueKind.Array:
                target.SetArrayValue(values[0].GetArrayLength());
                var index = 0;

                foreach (var element in target.EnumerateArray())
                {
                    var elementIndex = index++;
                    var elementValues = Array.ConvertAll(values, value => value[elementIndex]);
                    FillValue(operation, element, selection, elementValues, ref leafCount);
                }

                break;

            default:
                target.SetLeafValue(values[leafCount++ % values.Length]);
                break;
        }
    }

    private static ReadOnlySequence<byte> Split(byte[] data, int segmentSize)
    {
        Segment? first = null;
        Segment? last = null;

        for (var offset = 0; offset < data.Length; offset += segmentSize)
        {
            var memory = data.AsMemory(offset, Math.Min(segmentSize, data.Length - offset));
            last = last is null ? first = new Segment(memory, 0) : last.Append(memory);
        }

        return new ReadOnlySequence<byte>(first!, 0, last!, last!.Memory.Length);
    }

    private static byte[] Write(CompositeResultDocument document, WriteMode mode)
    {
        using var buffer = new PooledArrayWriter();
        var writer = new JsonWriter(buffer, new JsonWriterOptions { Indented = false, SkipValidation = true });

        switch (mode)
        {
            case WriteMode.NameTables:
                new CompositeResultDocument.MinimizedRawJsonFormatter(document, useNameTables: true).Write(writer);
                break;

            case WriteMode.PropertyRows:
                new CompositeResultDocument.MinimizedRawJsonFormatter(document, useNameTables: false).Write(writer);
                break;

            default:
                new CompositeResultDocument.RawJsonFormatter(document, writer).Write();
                break;
        }

        return buffer.WrittenSpan.ToArray();
    }

    private static void Write(CompositeResultDocument document, IBufferWriter<byte> buffer)
    {
        var writer = new JsonWriter(buffer, new JsonWriterOptions { Indented = false, SkipValidation = true });
        new CompositeResultDocument.MinimizedRawJsonFormatter(document, useNameTables: true).Write(writer);
    }

    /// <summary>
    /// Writes a document whose result is smaller than 128 KB with name tables into one output
    /// span that has room for the whole result.
    /// </summary>
    private static byte[] WriteIntoSingleSpan(CompositeResultDocument document)
    {
        using var buffer = new ChunkedArrayWriter();
        Write(document, buffer);
        return buffer.GetSequence(0, buffer.Length).ToArray();
    }

    /// <summary>
    /// Lets the object that the list element <paramref name="copy"/> refers to share the
    /// formatted JSON of the object that <paramref name="canonical"/> refers to.
    /// </summary>
    private static bool Share(
        CompositeResultDocument document,
        CompositeResultElement copy,
        CompositeResultElement canonical)
    {
        var rows = document.CreateRowReader();
        var canonicalRows = document.CreateRowReader();

        return document.TryShareLeafEntity(
            ref rows,
            ref canonicalRows,
            copy.Cursor,
            document.GetStartCursor(copy.Cursor),
            document.GetStartCursor(canonical.Cursor),
            otherLeafRowOffsets: []);
    }

    /// <summary>
    /// Creates the JSON data of an item with <paramref name="count"/> children whose names have
    /// different lengths.
    /// </summary>
    private static string CreateChildren(int count)
    {
        var data = new StringBuilder("""{"item":{"children":[""");

        for (var i = 0; i < count; i++)
        {
            if (i > 0)
            {
                data.Append(',');
            }

            var name = new string('n', i % 70);
            var active = i % 2 == 0 ? "true" : "false";
            data.Append($$"""{"id":"a{{i}}","name":"b{{name}}","count":1{{i}},"active":{{active}}}""");
        }

        return data.Append("]}}").ToString();
    }

    public enum WriteMode
    {
        NameTables,
        PropertyRows,
        Reference
    }

    /// <summary>
    /// A buffer writer that copies the committed bytes and returns the same memory every time.
    /// </summary>
    private sealed class ReusedSpanBufferWriter : IBufferWriter<byte>
    {
        private readonly byte[] _scratch = new byte[2048];
        private readonly List<byte> _written = [];

        public void Advance(int count) => _written.AddRange(_scratch.AsSpan(0, count));

        public Memory<byte> GetMemory(int sizeHint = 0)
        {
            Assert.InRange(sizeHint, 0, _scratch.Length);
            return _scratch;
        }

        public Span<byte> GetSpan(int sizeHint = 0) => GetMemory(sizeHint).Span;

        public byte[] ToArray() => [.. _written];
    }

    private sealed class Segment : ReadOnlySequenceSegment<byte>
    {
        public Segment(ReadOnlyMemory<byte> memory, long runningIndex)
        {
            Memory = memory;
            RunningIndex = runningIndex;
        }

        public Segment Append(ReadOnlyMemory<byte> memory)
        {
            var next = new Segment(memory, RunningIndex + Memory.Length);
            Next = next;
            return next;
        }
    }
}
