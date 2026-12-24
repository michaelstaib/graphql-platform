using System.Text;
using System.Text.Json;
using HotChocolate.Buffers;
using HotChocolate.Language;
using HotChocolate.Text.Json;
using static HotChocolate.Fusion.Execution.Clients.AliasBatching.AliasBatchTestData;

namespace HotChocolate.Fusion.Execution.Clients.AliasBatching;

public sealed class AliasBatchVariableWriterTests
{
    [Fact]
    public void Write_Should_PrefixEveryName_When_NoVariableIsShared()
    {
        // arrange
        using var memory = new ChunkedArrayWriter();
        using var document = ParseLookup("query($__fusion_1_id: ID!){productById(id: $__fusion_1_id){name}}");
        var items = new[]
        {
            CreateItem(memory, document, """{"__fusion_1_id":"1"}"""),
            CreateItem(memory, document, """{"__fusion_1_id":"2"}""")
        };

        // act
        var json = Write(items, []);

        // assert
        json.MatchInlineSnapshot("""{"_0___fusion_1_id":"1","_1___fusion_1_id":"2"}""");
    }

    [Fact]
    public void Write_Should_WriteSharedValueOnce_When_VariableIsShared()
    {
        // arrange
        using var memory = new ChunkedArrayWriter();
        using var document = ParseLookup(
            "query($search: String, $__fusion_1_id: ID!){productById(id: $__fusion_1_id){name(q: $search)}}");
        var shared = GetVariableDefinition(document, "search");
        var items = new[]
        {
            CreateItem(memory, document, """{"search":"abc","__fusion_1_id":"1"}"""),
            CreateItem(memory, document, """{"search":"abc","__fusion_1_id":"2"}""")
        };

        // act
        var json = Write(items, [shared]);

        // assert
        json.MatchInlineSnapshot(
            """{"search":"abc","_0___fusion_1_id":"1","_1___fusion_1_id":"2"}""");
    }

    [Fact]
    public void Write_Should_CopyValuesVerbatim_When_ValuesAreNested()
    {
        // arrange
        using var memory = new ChunkedArrayWriter();
        using var document = ParseLookup("query($__fusion_1_key: KeyInput!){byKey(key: $__fusion_1_key){name}}");
        var items = new[]
        {
            CreateItem(memory, document, """{"__fusion_1_key":{"a":[1,2,{"b":null}],"c":"x\"y"}}"""),
            CreateItem(memory, document, """{"__fusion_1_key":{"a":[],"c":true}}""")
        };

        // act
        var json = Write(items, []);

        // assert
        json.MatchInlineSnapshot(
            """{"_0___fusion_1_key":{"a":[1,2,{"b":null}],"c":"x\"y"},"_1___fusion_1_key":{"a":[],"c":true}}""");
    }

    [Fact]
    public void Write_Should_CopyValuesVerbatim_When_AValueCrossesAChunkBoundary()
    {
        // arrange
        using var memory = new ChunkedArrayWriter();
        using var document = ParseLookup("query($__fusion_1_key: KeyInput!){byKey(key: $__fusion_1_key){name}}");
        // The values start shortly before the boundary, so the value of the variable is stored in
        // two chunks while its name is not.
        PadToBoundary(memory, bytesBeforeBoundary: 22);
        var items = new[]
        {
            CreateItem(memory, document, """{"__fusion_1_key":{"a":[1,2,{"b":null}],"c":"x\"y"}}""")
        };

        // act
        var json = Write(items, []);

        // assert
        json.MatchInlineSnapshot("""{"_0___fusion_1_key":{"a":[1,2,{"b":null}],"c":"x\"y"}}""");
    }

    [Fact]
    public void Write_Should_PrefixTheName_When_ANameCrossesAChunkBoundary()
    {
        // arrange
        using var memory = new ChunkedArrayWriter();
        using var document = ParseLookup("query($__fusion_1_id: ID!){productById(id: $__fusion_1_id){name}}");
        // The values start six bytes before the boundary, so the name of the variable is stored in
        // two chunks.
        PadToBoundary(memory, bytesBeforeBoundary: 6);
        var items = new[] { CreateItem(memory, document, """{"__fusion_1_id":"1"}""") };

        // act
        var json = Write(items, []);

        // assert
        json.MatchInlineSnapshot("""{"_0___fusion_1_id":"1"}""");
    }

    [Fact]
    public void Write_Should_PrefixTheName_When_ANameExceedingTheScratchBufferCrossesAChunkBoundary()
    {
        // arrange
        // 257 bytes, one more than the stack buffer a name is gathered into, so the gathered name
        // is held by pooled memory while the prefixed name is composed from it.
        var name = "__fusion_1_" + new string('x', 246);
        using var memory = new ChunkedArrayWriter();
        using var document = ParseLookup($"query(${name}: ID!){{productById(id: ${name}){{name}}}}");
        // The values start six bytes before the boundary, so the name of the variable is stored in
        // two chunks.
        PadToBoundary(memory, bytesBeforeBoundary: 6);
        var items = new[] { CreateItem(memory, document, $$"""{"{{name}}":"1"}""") };

        // act
        var json = Write(items, []);

        // assert
        Assert.Equal($$"""{"_0_{{name}}":"1"}""", json);
    }

    [Fact]
    public void Write_Should_WriteSharedValueOnce_When_ASharedNameCrossesAChunkBoundary()
    {
        // arrange
        using var memory = new ChunkedArrayWriter();
        using var document = ParseLookup(
            "query($search: String, $__fusion_1_id: ID!){productById(id: $__fusion_1_id){name(q: $search)}}");
        var shared = GetVariableDefinition(document, "search");
        PadToBoundary(memory, bytesBeforeBoundary: 6);
        var items = new[]
        {
            CreateItem(memory, document, """{"search":"abc","__fusion_1_id":"1"}"""),
            CreateItem(memory, document, """{"search":"abc","__fusion_1_id":"2"}""")
        };

        // act
        var json = Write(items, [shared]);

        // assert
        json.MatchInlineSnapshot(
            """{"search":"abc","_0___fusion_1_id":"1","_1___fusion_1_id":"2"}""");
    }

    [Fact]
    public void Write_Should_HandleAllScalarKindsAndEscapedStrings_When_SingleSegmentScalarObject()
    {
        // arrange
        using var memory = new ChunkedArrayWriter();
        using var document = ParseLookup(
            "query($shared: String, $__fusion_1_s: String, $__fusion_1_n: Float, "
            + "$__fusion_1_b: Boolean, $__fusion_1_x: String)"
            + "{f(s:$__fusion_1_s,n:$__fusion_1_n,b:$__fusion_1_b,x:$__fusion_1_x){name(q:$shared)}}");
        var shared = GetVariableDefinition(document, "shared");
        var items = new[]
        {
            CreateItem(
                memory,
                document,
                """{"shared":"ok","__fusion_1_s":"a\"b\\c","__fusion_1_n":-12.5e+2"""
                + ""","__fusion_1_b":true,"__fusion_1_x":null}"""),
            CreateItem(
                memory,
                document,
                """{"shared":"ok","__fusion_1_s":"","__fusion_1_n":0"""
                + ""","__fusion_1_b":false,"__fusion_1_x":"z"}""")
        };

        // act
        var json = Write(items, [shared]);

        // assert
        json.MatchInlineSnapshot(
            """{"shared":"ok","_0___fusion_1_s":"a\"b\\c","_0___fusion_1_n":-12.5e+2"""
            + ""","_0___fusion_1_b":true,"_0___fusion_1_x":null,"_1___fusion_1_s":"","_1___fusion_1_n":0"""
            + ""","_1___fusion_1_b":false,"_1___fusion_1_x":"z"}""");
    }

    [Fact]
    public void Write_Should_PrefixEveryName_When_ValuesAreRepresentations()
    {
        // arrange
        using var memory = new ChunkedArrayWriter();
        using var document = ParseLookup(
            "query($representations: [_Any!]!){_entities(representations: $representations){id}}");
        var items = new[]
        {
            CreateItem(
                memory,
                document,
                """{"representations":[{"__typename":"User","id":"1"},{"__typename":"User"}]}"""),
            CreateItem(
                memory,
                document,
                """{"representations":[{"__typename":"Product","upc":"1"}]}""")
        };

        // act
        var json = Write(items, []);

        // assert
        json.MatchInlineSnapshot(
            """{"_0_representations":[{"__typename":"User","id":"1"},{"__typename":"User"}]"""
            + ""","_1_representations":[{"__typename":"Product","upc":"1"}]}""");
    }

    [Fact]
    public void Write_Should_CopyEveryValue_When_AnEscapedStringFollowsAContainer()
    {
        // arrange
        using var memory = new ChunkedArrayWriter();
        using var document = ParseLookup(
            "query($keys: [_Any!]!, $search: String){_entities(keys: $keys){name(q: $search)}}");
        var shared = GetVariableDefinition(document, "search");
        var items = new[]
        {
            CreateItem(memory, document, """{"keys":[{"id":"1"},{}],"search":"M\u00FCnchen"}"""),
            CreateItem(memory, document, """{"keys":[{"id":"3"}],"search":"M\u00FCnchen"}""")
        };

        // act
        var json = Write(items, [shared]);

        // assert
        json.MatchInlineSnapshot(
            """{"_0_keys":[{"id":"1"},{}],"search":"M\u00FCnchen","_1_keys":[{"id":"3"}]}""");
    }

    [Theory]
    [InlineData(
        """{"a":{},"b":[],"c":[{},[]]}""",
        """{"_0_a":{},"_0_b":[],"_0_c":[{},[]]}""")]
    [InlineData(
        """{"a":{"b":[[1,-2.5e3],{"c":null}],"d":{"e":[true,false]}}}""",
        """{"_0_a":{"b":[[1,-2.5e3],{"c":null}],"d":{"e":[true,false]}}}""")]
    [InlineData(
        """{"a":{"b":"]}[{","c":"\"}\"","d":"]\\"},"e":["\u007d\\\""]}""",
        """{"_0_a":{"b":"]}[{","c":"\"}\"","d":"]\\"},"_0_e":["\u007d\\\""]}""")]
    [InlineData(
        """{"a":[{"b":"more than 64 bytes with ]}]} and \"]}\" and a last \\"},{"b":"]"}]}""",
        """{"_0_a":[{"b":"more than 64 bytes with ]}]} and \"]}\" and a last \\"},{"b":"]"}]}""")]
    [InlineData(
        """ { "a" : { "b" : [ 1 , 2 ] } , "c" : [ ] } """,
        """{"_0_a":{ "b" : [ 1 , 2 ] },"_0_c":[ ]}""")]
    [InlineData(
        """{"a":1,"b":[2],"c":"3","d":{"e":4},"f":null}""",
        """{"_0_a":1,"_0_b":[2],"_0_c":"3","_0_d":{"e":4},"_0_f":null}""")]
    [InlineData(
        """{"a":[1],"b":"M\u00FCnchen","c":"\",\"d\":\\","e":"\\\"","f":2}""",
        """{"_0_a":[1],"_0_b":"M\u00FCnchen","_0_c":"\",\"d\":\\","_0_e":"\\\"","_0_f":2}""")]
    public void Write_Should_CopyValuesVerbatim_When_AnItemIsStoredInOneOrTwoChunks(
        string values,
        string expected)
    {
        // arrange
        using var memory = new ChunkedArrayWriter();
        using var document = ParseLookup("query($a: ID!){productById(id: $a){name}}");
        var itemInOneChunk = CreateItem(memory, document, values);
        // The values start six bytes before the boundary, so the second item is stored in two
        // chunks.
        PadToBoundary(memory, bytesBeforeBoundary: 6);
        var itemInTwoChunks = CreateItem(memory, document, values);

        // act
        var jsonOfOneChunk = Write([itemInOneChunk], []);
        var jsonOfTwoChunks = Write([itemInTwoChunks], []);

        // assert
        jsonOfOneChunk.MatchInlineSnapshot(expected);
        jsonOfTwoChunks.MatchInlineSnapshot(expected);
    }

    [Fact]
    public void Write_Should_WriteSharedValueOnce_When_TheSharedValueIsNested()
    {
        // arrange
        using var memory = new ChunkedArrayWriter();
        using var document = ParseLookup(
            "query($filter: Filter, $id: ID!){productById(id: $id){name(f: $filter)}}");
        var shared = GetVariableDefinition(document, "filter");
        var items = new[]
        {
            CreateItem(memory, document, """{"filter":{"in":["a","b"]},"id":"1"}"""),
            CreateItem(memory, document, """{"filter":{"in":["a","b"]},"id":"2"}""")
        };

        // act
        var json = Write(items, [shared]);

        // assert
        json.MatchInlineSnapshot(
            """{"filter":{"in":["a","b"]},"_0_id":"1","_1_id":"2"}""");
    }

    [Fact]
    public void Write_Should_CopyValuesVerbatim_When_NestingExceedsTheReaderLimit()
    {
        // arrange
        using var memory = new ChunkedArrayWriter();
        using var document = ParseLookup("query($key: KeyInput!){byKey(key: $key){name}}");
        // The variables object and 64 arrays are one level more than Utf8JsonReader accepts.
        var value = new string('[', 64) + new string(']', 64);
        var items = new[] { CreateItem(memory, document, $$"""{"key":{{value}}}""") };

        // act
        var json = Write(items, []);

        // assert
        json.MatchInlineSnapshot($$"""{"_0_key":{{value}}}""");
    }

    [Fact]
    public void Write_Should_NotRestartWithTheReader_When_AnEscapedStringFollowsAContainer()
    {
        // arrange
        using var memory = new ChunkedArrayWriter();
        using var document = ParseLookup("query($key: KeyInput!){byKey(key: $key){name}}");
        // Utf8JsonReader rejects the nesting, so the item is only written without it.
        var value = new string('[', 64) + new string(']', 64);
        var items = new[]
        {
            CreateItem(memory, document, $$"""{"key":{{value}},"search":"M\u00FCnchen"}""")
        };

        // act
        var json = Write(items, []);

        // assert
        json.MatchInlineSnapshot($$"""{"_0_key":{{value}},"_0_search":"M\u00FCnchen"}""");
    }

    [Theory]
    [InlineData("""{"key":{"a":[1,2]""")]
    [InlineData("""{"key":[1],"search":"a\""")]
    [InlineData("""{"key":[1],"search":"a\"b""")]
    public void Write_Should_Throw_When_AValueIsTruncated(string values)
    {
        // arrange
        using var memory = new ChunkedArrayWriter();
        using var document = ParseLookup("query($key: KeyInput!){byKey(key: $key){name}}");
        var items = new[] { CreateItem(memory, document, values) };

        // act
        void Act() => Write(items, []);

        // assert
        Assert.ThrowsAny<JsonException>(Act);
    }

    private static string Write(
        AliasBatchItem[] items,
        List<Utf8VariableDefinitionNode> sharedVariables)
    {
        using var buffer = new PooledArrayWriter();
        var writer = new JsonWriter(buffer, default);
        AliasBatchVariableWriter.Write(writer, items, sharedVariables);
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    /// <summary>
    /// Fills the memory so that the next write starts the given number of bytes before the
    /// boundary of the next chunk.
    /// </summary>
    private static void PadToBoundary(ChunkedArrayWriter memory, int bytesBeforeBoundary)
    {
        var padding = JsonMemory.BufferSize - memory.Position - bytesBeforeBoundary;
        memory.GetSpan(padding)[..padding].Fill((byte)' ');
        memory.Advance(padding);
    }
}
