using System.Text;
using System.Text.Json;
using HotChocolate.Buffers;
using HotChocolate.Execution;
using HotChocolate.Execution.Errors;
using HotChocolate.Fusion.Execution.Clients;
using HotChocolate.Fusion.Execution.Nodes;
using HotChocolate.Fusion.Text.Json;
using HotChocolate.Fusion.Types;
using HotChocolate.Language;

namespace HotChocolate.Fusion.Execution.Results;

public sealed class FetchResultStoreShapeTests : FusionTestBase
{
    private const string Operation = "{ item { a b c { x y } d { x y } e } }";

    private static readonly FusionSchemaDefinition s_schema = ComposeSchema(
        """
        # name: test
        type Query {
          item: Item
          items: [Item]
          pet: Pet
        }
        type Item {
          a: String
          b: Int
          c: Child
          d: [Child]
          e: String
          r: [Child!]
        }
        type Child {
          x: String
          y: Int
          color: Color
        }
        enum Color {
          RED
          GREEN
        }
        interface Pet {
          name: String
        }
        type Dog implements Pet {
          name: String
          barks: Boolean
        }
        type Cat implements Pet {
          name: String
          lives: Int
        }
        """);

    [Theory]
    [InlineData(
        """
        {"data":{"item":{"a":"first","b":5,"c":{"x":"c","y":1},"d":[{"x":"d1","y":2},{"x":"d2","y":3}],"e":"last"}}}
        """)]
    [InlineData(
        """
        {"data":{"item":{"e":"last","d":[{"y":2,"x":"d1"},{"x":"d2","y":3}],"c":{"y":1,"x":"c"},"b":5,"a":"first"}}}
        """)]
    [InlineData(
        """
        {"data":{"item":{"c":{"x":"c","y":1},"unknown":true,"a":"first","e":"last","d":[{"x":"d1","y":2},{"y":3,"x":"d2"}],"b":5}}}
        """)]
    [InlineData(
        """
        { "data" : { "item" : { "a" : "first", "b" : 5, "c" : { "x" : "c", "y" : 1 }, "d" : [ { "x" : "d1", "y" : 2 }, { "x" : "d2", "y" : 3 } ], "e" : "last" } } }
        """)]
    public void AddPartialResults_Should_CompleteEveryField_When_TheResultIsParsedWithItsExpectedShape(string payload)
    {
        // arrange
        var plan = PlanOperation(s_schema, Operation);
        using var resultArena = new MemoryArena();
        using var sourceArena = new MemoryArena();

        // act
        using var store = CreateStore(plan, GetShape(plan), payload, resultArena, sourceArena);

        // assert
        RenderData(store).MatchInlineSnapshot(
            """
            {"item":{"a":"first","b":5,"c":{"x":"c","y":1},"d":[{"x":"d1","y":2},{"x":"d2","y":3}],"e":"last"}}
            """);
        Assert.Null(store.Errors);
    }

    [Theory]
    [InlineData(Operation, """{"data":{"item":{"a":null,"b":5,"c":null,"d":[null,{"x":"d2","y":null}],"e":"last"}}}""")]
    [InlineData(Operation, """{"data":{"item":{"a":"first","b":5,"c":{"x":"c"},"d":[],"e":"last"}}}""")]
    [InlineData(Operation, """{"data":{"item":{"a":"first","b":5}}}""")]
    [InlineData(Operation, """{"data":{"item":null}}""")]
    [InlineData(
        Operation,
        """{"data":{"item":{"a":"first","b":5,"c":{"y":1,"x":"c","x":"again"},"d":[{"x":"d1","y":2}],"e":"last"}}}""")]
    [InlineData(
        Operation,
        """{"errors":[{"message":"boom","path":["item","c","x"]}],"data":{"item":{"a":"first","b":5,"c":{"x":null,"y":1},"d":[],"e":"last"}}}""")]
    [InlineData(
        Operation,
        """{"data":{"item":{"a":"first","b":5,"c":null,"d":[{"x":"d1","y":2}],"e":"last"}},"errors":[{"message":"boom","path":["item","c"]},{"message":"root"}]}""")]
    [InlineData(
        "{ pet { name ... on Dog { barks } ... on Cat { lives } } }",
        """{"data":{"pet":{"__typename":"Dog","name":"Rex","barks":true}}}""")]
    [InlineData(
        "{ pet { name ... on Dog { barks } ... on Cat { lives } } }",
        """{"data":{"pet":{"name":"Tom","lives":9,"__typename":"Cat"}}}""")]
    [InlineData(
        "{ pet { name } }",
        """{"errors":[{"message":"boom","path":["pet","name"]}],"data":{"pet":{"__typename":"Cat","name":null}}}""")]
    public void AddPartialResults_Should_CreateTheSameResult_When_TheResultIsParsedWithAndWithoutItsExpectedShape(
        string operation,
        string payload)
    {
        // arrange
        var plan = PlanOperation(s_schema, operation);
        using var resultArena = new MemoryArena();
        using var sourceArena = new MemoryArena();
        using var expectedResultArena = new MemoryArena();
        using var expectedSourceArena = new MemoryArena();
        using var expected = CreateStore(plan, shape: null, payload, expectedResultArena, expectedSourceArena);

        // act
        using var store = CreateStore(plan, GetShape(plan), payload, resultArena, sourceArena);

        // assert
        Assert.Equal(RenderData(expected), RenderData(store));
        Assert.Equal(
            expected.Errors?.Select(t => $"{t.Message} {t.Path}").ToArray(),
            store.Errors?.Select(t => $"{t.Message} {t.Path}").ToArray());
    }

    [Fact]
    public void AddPartialResults_Should_SkipUnselectedSourceFields_When_TheResultHasItsExpectedShape()
    {
        // arrange
        // the source schema operation selects more fields than the operation of the client
        var plan = PlanOperation(s_schema, "{ item { e c { y } } }");
        var shape = OperationResultShape.Create(ParseOperation(Operation)).Single;
        const string payload =
            """
            {"data":{"item":{"a":"first","b":5,"c":{"x":"c","y":1},"d":[{"x":"d1","y":2}],"e":"last"}}}
            """;
        using var resultArena = new MemoryArena();
        using var sourceArena = new MemoryArena();

        // act
        using var store = CreateStore(plan, shape, payload, resultArena, sourceArena);

        // assert
        RenderData(store).MatchInlineSnapshot(
            """
            {"item":{"e":"last","c":{"y":1}}}
            """);
        Assert.Null(store.Errors);
    }

    [Fact]
    public void AddPartialResults_Should_CompleteByName_When_TheShapeKeepsSelectionsForEightOtherSelectionSets()
    {
        // arrange
        const string payload =
            """
            {"data":{"item":{"a":"first","b":5,"c":{"x":"c","y":1},"d":[{"x":"d1","y":2}],"e":"last"}}}
            """;
        var shape = OperationResultShape.Create(ParseOperation(Operation)).Single;
        var completed = new List<string>();

        // act
        // every plan has its own selection sets, the ninth plan finds the lists of the shape full
        for (var i = 0; i < 9; i++)
        {
            using var resultArena = new MemoryArena();
            using var sourceArena = new MemoryArena();
            using var store = CreateStore(PlanOperation(s_schema, Operation), shape, payload, resultArena, sourceArena);

            completed.Add(RenderData(store));
        }

        // assert
        Assert.Equal(
            Enumerable
                .Repeat("""{"item":{"a":"first","b":5,"c":{"x":"c","y":1},"d":[{"x":"d1","y":2}],"e":"last"}}""", 9)
                .ToArray(),
            completed.ToArray());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AddPartialResults_Should_CompleteEveryField_When_RowsLieAtEveryOffsetToTheChunkEnds(bool withShape)
    {
        // arrange
        var plan = PlanOperation(s_schema, "{ items { a b c { x y } d { x y } e } }");
        var shape = withShape ? GetShape(plan) : null;
        var expected = new List<string>();
        var completed = new List<string>();

        // act
        // every leading null moves the items by one row, in the source and in the result
        for (var leadingNulls = 0; leadingNulls <= 64; leadingNulls++)
        {
            var data = CreateItemsData(leadingNulls);
            using var resultArena = new MemoryArena();
            using var sourceArena = new MemoryArena();
            using var store = CreateStore(
                plan,
                shape,
                "{\"data\":" + data + "}",
                resultArena,
                sourceArena);

            expected.Add(data);
            completed.Add(RenderData(store));
        }

        // assert
        Assert.Equal(expected, completed);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AddPartialResults_Should_SetTheListToNull_When_AnElementOfANonNullObjectListIsNull(bool withShape)
    {
        // arrange
        var plan = PlanOperation(s_schema, "{ item { a r { x y } e } }");
        var shape = withShape ? GetShape(plan) : null;
        const string payload =
            """
            {"data":{"item":{"a":"first","r":[{"x":"r1","y":1},null,{"x":"r3","y":3}],"e":"last"}}}
            """;
        using var resultArena = new MemoryArena();
        using var sourceArena = new MemoryArena();

        // act
        using var store = CreateStore(plan, shape, payload, resultArena, sourceArena);

        // assert
        RenderData(store).MatchInlineSnapshot(
            """
            {"item":{"a":"first","r":null,"e":"last"}}
            """);
        Assert.Equal(
            new[] { "Cannot return null for non-nullable field. item.r[1]" },
            store.Errors?.Select(t => $"{t.Message} {t.Path}").ToArray());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AddPartialResults_Should_LeaveOutExcludedFields_When_SelectionsAreConditional(bool withShape)
    {
        // arrange
        // the store has no include flags, which excludes both conditional selections
        var plan = PlanOperation(
            s_schema,
            """
            query($flag: Boolean!) {
              item { a b @include(if: $flag) c { x y @include(if: $flag) } e }
            }
            """);
        var shape = withShape ? GetShape(plan) : null;
        const string payload =
            """
            {"data":{"item":{"a":"first","b":5,"c":{"x":"c","y":1},"e":"last"}}}
            """;
        using var resultArena = new MemoryArena();
        using var sourceArena = new MemoryArena();

        // act
        using var store = CreateStore(plan, shape, payload, resultArena, sourceArena);

        // assert
        RenderData(store).MatchInlineSnapshot(
            """
            {"item":{"a":"first","c":{"x":"c"},"e":"last"}}
            """);
        Assert.Null(store.Errors);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AddPartialResults_Should_CompleteEveryElement_When_TheListSpansSeveralResultChunks(bool withShape)
    {
        // arrange
        // 400 elements need more rows than the first three chunks of the result have
        var plan = PlanOperation(s_schema, "{ items { a } }");
        var shape = withShape ? GetShape(plan) : null;
        var data = new StringBuilder("{\"items\":[");

        for (var i = 0; i < 400; i++)
        {
            if (i > 0)
            {
                data.Append(',');
            }

            data.Append(i % 3 == 0 ? "null" : $"{{\"a\":\"a{i}\"}}");
        }

        var expected = data.Append("]}").ToString();
        var payload = "{\"data\":" + expected + "}";
        using var resultArena = new MemoryArena();
        using var sourceArena = new MemoryArena();

        // act
        using var store = CreateStore(plan, shape, payload, resultArena, sourceArena);

        // assert
        Assert.Equal(expected, RenderData(store));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AddPartialResults_Should_CreateTheElementAndThrow_When_AnObjectListElementIsAString(bool withShape)
    {
        // arrange
        var plan = PlanOperation(s_schema, "{ item { d { x y } } }");
        var shape = withShape ? GetShape(plan) : null;
        const string payload =
            """
            {"data":{"item":{"d":["text"]}}}
            """;
        using var resultArena = new MemoryArena();
        using var sourceArena = new MemoryArena();
        using var store = CreateStore(plan, resultArena);

        // act
        void Act() => AddResult(store, plan, shape, payload, sourceArena);

        // assert
        Assert.Throws<InvalidOperationException>(Act);
        Assert.Equal(
            JsonValueKind.Object,
            store.Result.Data.GetProperty("item").GetProperty("d")[0].ValueKind);
    }

    [Fact]
    public void AddPartialResults_Should_CreateTheElementAndThrow_When_AShapedListElementIsALongEscapedString()
    {
        // arrange
        // the shape has no node for the length of the string
        var plan = PlanOperation(s_schema, "{ item { d { x y } } }");
        const string payload =
            """
            {"data":{"item":{"d":["a \n string with more bytes than the shape has nodes"]}}}
            """;
        using var resultArena = new MemoryArena();
        using var sourceArena = new MemoryArena();
        using var store = CreateStore(plan, resultArena);

        // act
        void Act() => AddResult(store, plan, GetShape(plan), payload, sourceArena);

        // assert
        Assert.Throws<InvalidOperationException>(Act);
        Assert.Equal(
            JsonValueKind.Object,
            store.Result.Data.GetProperty("item").GetProperty("d")[0].ValueKind);
    }

    [Fact]
    public void AddPartialResults_Should_CreateTheElementAndThrow_When_AnotherElementOfTheListHasAnError()
    {
        // arrange
        var plan = PlanOperation(s_schema, "{ item { d { x y } } }");
        const string payload =
            """
            {
              "errors": [{ "message": "boom", "path": ["item", "d", 1, "x"] }],
              "data": {
                "item": {
                  "d": ["a \n string with more bytes than the shape has nodes", { "x": null, "y": 1 }]
                }
              }
            }
            """;
        using var resultArena = new MemoryArena();
        using var shapedResultArena = new MemoryArena();
        using var sourceArena = new MemoryArena();
        using var store = CreateStore(plan, resultArena);
        using var shapedStore = CreateStore(plan, shapedResultArena);

        // act
        void Act() => AddResult(store, plan, shape: null, payload, sourceArena);
        void ActShaped() => AddResult(shapedStore, plan, GetShape(plan), payload, sourceArena);

        // assert
        Assert.Throws<InvalidOperationException>(Act);
        Assert.Throws<InvalidOperationException>(ActShaped);
        Assert.Equal(JsonValueKind.Object, GetFirstElement(store).ValueKind);
        Assert.Equal(JsonValueKind.Object, GetFirstElement(shapedStore).ValueKind);

        static CompositeResultElement GetFirstElement(FetchResultStore store)
            => store.Result.Data.GetProperty("item").GetProperty("d")[0];
    }

    [Fact]
    public void AddPartialResults_Should_CreateTheObjectAndThrow_When_AnObjectIsAnEmptyArray()
    {
        // arrange
        var plan = PlanOperation(s_schema, "{ item { a b } }");
        const string payload = """{"data":{"item":[]}}""";
        using var resultArena = new MemoryArena();
        using var shapedResultArena = new MemoryArena();
        using var sourceArena = new MemoryArena();
        using var store = CreateStore(plan, resultArena);
        using var shapedStore = CreateStore(plan, shapedResultArena);

        // act
        void Act() => AddResult(store, plan, shape: null, payload, sourceArena);
        void ActShaped() => AddResult(shapedStore, plan, GetShape(plan), payload, sourceArena);

        // assert
        Assert.Throws<InvalidOperationException>(Act);
        Assert.Throws<InvalidOperationException>(ActShaped);
        Assert.Equal(JsonValueKind.Object, store.Result.Data.GetProperty("item").ValueKind);
        Assert.Equal(JsonValueKind.Object, shapedStore.Result.Data.GetProperty("item").ValueKind);
    }

    [Fact]
    public void AddPartialResults_Should_CreateTheElementAndThrow_When_AnEscapedStringIsReadAsAValidShapeNode()
    {
        // arrange
        // d is node 4 of the shape and has four fields, and the escaped string has four bytes with
        // its quotes, so only its token type tells it from an object with the expected fields
        const string operation =
            """
            {
              item {
                a1: c { x }
                a2: c { x }
                a3: c { x }
                a4: c { x }
                d { x y z: x t: y }
              }
            }
            """;
        const string payload =
            """
            {"data":{"item":{"d":["\n",null,null,null,null,null,null,null,null]}}}
            """;
        var plan = PlanOperation(s_schema, operation);
        var shape = OperationResultShape.Create(ParseOperation(operation)).Single;
        using var resultArena = new MemoryArena();
        using var sourceArena = new MemoryArena();
        using var store = CreateStore(plan, resultArena);

        // act
        void Act() => AddResult(store, plan, shape, payload, sourceArena);

        // assert
        Assert.Equal(4, shape.Nodes[4].FieldCount);
        Assert.Throws<InvalidOperationException>(Act);
        Assert.Equal(
            JsonValueKind.Object,
            store.Result.Data.GetProperty("item").GetProperty("d")[0].ValueKind);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AddPartialResults_Should_MaskUnknownAndEscapedEnumValues_When_TheyLieInNestedObjects(
        bool withShape)
    {
        // arrange
        const string operation =
            """
            {
              item {
                valid: c { color x }
                unknown: c { color x }
                escaped: c { color x }
              }
            }
            """;
        const string payload =
            """
            {
              "data": {
                "item": {
                  "valid": { "color": "RED", "x": "a" },
                  "unknown": { "color": "YELLOW", "x": "b" },
                  "escaped": { "color": "R\u0045D", "x": "c" }
                }
              }
            }
            """;
        var plan = PlanOperation(s_schema, operation);
        var shape = withShape
            ? OperationResultShape.Create(ParseOperation(operation)).Single
            : null;
        using var resultArena = new MemoryArena();
        using var sourceArena = new MemoryArena();

        // act
        using var store = CreateStore(plan, shape, payload, resultArena, sourceArena);

        // assert
        RenderData(store).MatchInlineSnapshot(
            """
            {"item":{"valid":{"color":"RED","x":"a"},"unknown":{"color":null,"x":"b"},"escaped":{"color":null,"x":"c"}}}
            """);
        Assert.Null(store.Errors);
    }

    /// <summary>
    /// Creates the data of a result with six items that follow <paramref name="leadingNulls"/>
    /// null elements. The third item has enough children to span three chunks of source rows.
    /// </summary>
    private static string CreateItemsData(int leadingNulls)
    {
        var data = new StringBuilder("{\"items\":[");

        for (var i = 0; i < leadingNulls; i++)
        {
            data.Append("null,");
        }

        for (var item = 0; item < 6; item++)
        {
            var childCount = item == 2 ? 40 : 3;

            data.Append(item == 0 ? "{" : ",{");
            data.Append($"\"a\":\"a{item}\",\"b\":{item},");
            data.Append($"\"c\":{{\"x\":\"c{item}\",\"y\":{item}}},\"d\":[");

            for (var child = 0; child < childCount; child++)
            {
                data.Append(child == 0 ? "{" : ",{");
                data.Append($"\"x\":\"d{item}-{child}\",\"y\":{child}}}");
            }

            data.Append($"],\"e\":\"e{item}\"}}");
        }

        return data.Append("]}").ToString();
    }

    /// <summary>
    /// Gets the expected shape of the results of the single source schema operation of
    /// <paramref name="plan"/>.
    /// </summary>
    private static SourceResultShape GetShape(OperationPlan plan)
    {
        var node = Assert.IsType<OperationExecutionNode>(Assert.Single(plan.RootNodes));

        return OperationResultShape.Create(
            Utf8GraphQLOperationParser.Parse(node.Operation.Value, ParserOptions.Trusted)).Single;
    }

    private static Utf8OperationDocument ParseOperation(string operation)
        => Utf8GraphQLOperationParser.Parse(Encoding.UTF8.GetBytes(operation), ParserOptions.Trusted);

    /// <summary>
    /// Creates a store for <paramref name="plan"/> and adds the result <paramref name="payloadJson"/>,
    /// parsed with <paramref name="shape"/> when one is given.
    /// </summary>
    private static FetchResultStore CreateStore(
        OperationPlan plan,
        SourceResultShape? shape,
        string payloadJson,
        MemoryArena resultArena,
        MemoryArena sourceArena)
    {
        var store = CreateStore(plan, resultArena);

        try
        {
            AddResult(store, plan, shape, payloadJson, sourceArena);
        }
        catch
        {
            store.Dispose();
            throw;
        }

        return store;
    }

    /// <summary>
    /// Creates a store for <paramref name="plan"/> that has no result yet.
    /// </summary>
    private static FetchResultStore CreateStore(OperationPlan plan, MemoryArena resultArena)
    {
        var store = new FetchResultStore();
        store.Initialize(
            resultArena,
            s_schema,
            DefaultErrorHandler.Default,
            plan.Operation,
            ErrorHandlingMode.Propagate,
            includeFlags: default,
            deferFlags: default,
            pathSegmentLocalPoolCapacity: 16);

        return store;
    }

    /// <summary>
    /// Adds the result <paramref name="payloadJson"/> to <paramref name="store"/>, parsed with
    /// <paramref name="shape"/> when one is given.
    /// </summary>
    private static void AddResult(
        FetchResultStore store,
        OperationPlan plan,
        SourceResultShape? shape,
        string payloadJson,
        MemoryArena sourceArena)
    {
        var node = Assert.IsType<OperationExecutionNode>(Assert.Single(plan.RootNodes));
        using var writer = new ArenaBufferWriter(sourceArena);
        var payload = Encoding.UTF8.GetBytes(payloadJson.Trim());

        payload.CopyTo(writer.GetSpan(payload.Length));
        writer.Advance(payload.Length);

        var document = SourceResultDocument.ParseFilled(
            sourceArena,
            writer.Segments,
            writer.UsedChunks,
            writer.LastLength,
            shape);
        var result = new SourceSchemaResult(CompactPath.Root, document);

        store.AddPartialResults(
            SelectionPath.Root,
            [result],
            node.ResultSelectionSet,
            containsErrors: result.HasErrors);
    }

    private static string RenderData(FetchResultStore store)
    {
        using var buffer = new PooledArrayWriter();
        store.Result.Data.WriteTo(buffer);
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }
}
