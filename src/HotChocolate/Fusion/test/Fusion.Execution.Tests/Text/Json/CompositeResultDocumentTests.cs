using System.IO.Pipelines;
using System.Text;
using System.Text.Json;
using HotChocolate.Buffers;
using HotChocolate.Execution;
using HotChocolate.Fusion.Execution.Nodes;
using HotChocolate.Language;
using HotChocolate.Text.Json;
using HotChocolate.Transport.Formatters;
using HotChocolate.Types;
using Microsoft.Extensions.ObjectPool;

namespace HotChocolate.Fusion.Text.Json;

public sealed class CompositeResultDocumentTests : FusionTestBase
{
    [Fact]
    public void Initialize_Basic_Result()
    {
        // arrange
        var schema = CreateCompositeSchema();

        var plan = PlanOperation(
            schema,
            """
            {
                productBySlug(slug: "1") {
                    ... Product
                }
            }

            fragment Product on Product {
                id
                name
            }
            """);

        // act
        var compositeResult = new CompositeResultDocument(CommonTestExtensions.CreateArena(), plan.Operation, 0);

        // assert
        Assert.Equal(1, compositeResult.Data.GetPropertyCount());
        Assert.NotNull(compositeResult.Data.SelectionSet);

        var propertyValue = compositeResult.Data.GetProperty("productBySlug");
        Assert.Equal("productBySlug", propertyValue.GetPropertyName());
        Assert.Equal(JsonValueKind.Undefined, propertyValue.ValueKind);
    }

    [Fact]
    public void Add_Object_From_SelectionSet()
    {
        // arrange
        var schema = CreateCompositeSchema();

        var plan = PlanOperation(
            schema,
            """
            {
                productBySlug(slug: "1") {
                    ... Product
                }
            }

            fragment Product on Product {
                id
                name
            }
            """);

        var compositeResult = new CompositeResultDocument(CommonTestExtensions.CreateArena(), plan.Operation, 0);
        var operation = compositeResult.Data.Operation;

        var productBySlug = compositeResult.Data.GetProperty("productBySlug");
        var productBySlugSelection = productBySlug.AssertSelection();
        Assert.Equal("productBySlug", productBySlug.GetPropertyName());
        Assert.Equal(JsonValueKind.Undefined, productBySlug.ValueKind);
        Assert.False(productBySlugSelection.IsLeaf);

        // act
        var selectionSet = operation.GetSelectionSet(productBySlugSelection);
        productBySlug.SetObjectValue(selectionSet);

        // assert
        Assert.Equal(JsonValueKind.Object, productBySlug.ValueKind);
    }

    [Fact]
    public void TryGetObjectContext_Should_ReturnFalse_When_TargetIsUndefined()
    {
        // arrange
        var schema = CreateCompositeSchema();
        var plan = PlanOperation(schema, "{ productBySlug(slug: \"1\") { id name } }");
        var document = new CompositeResultDocument(CommonTestExtensions.CreateArena(), plan.Operation, 0);
        var productBySlug = document.Data.GetProperty("productBySlug");

        // act
        var initialized = productBySlug.TryGetObjectContext(out _);

        // assert
        Assert.False(initialized);
    }

    [Fact]
    public void TryGetObjectContext_Should_ReturnContext_When_TargetIsObject()
    {
        // arrange
        var schema = CreateCompositeSchema();
        var plan = PlanOperation(schema, "{ productBySlug(slug: \"1\") { id name } }");
        var document = new CompositeResultDocument(CommonTestExtensions.CreateArena(), plan.Operation, 0);
        var productBySlug = document.Data.GetProperty("productBySlug");
        var selectionSet = plan.Operation.GetSelectionSet(productBySlug.AssertSelection());
        productBySlug.SetObjectValue(selectionSet);

        // act
        var initialized = productBySlug.TryGetObjectContext(out var objectContext);

        // assert
        Assert.True(initialized);
        Assert.Same(selectionSet, objectContext.SelectionSet);
        Assert.True(objectContext.TryGetProperty("id"u8, out var id, out var idSelection));
        Assert.Equal(productBySlug.GetProperty("id").Cursor, id.Cursor);
        Assert.Same(productBySlug.GetProperty("id").AssertSelection(), idSelection);
    }

    [Fact]
    public void TryGetObjectContext_Should_ThrowLikeGetObjectContext_When_TargetIsNeitherUndefinedNorObject()
    {
        // arrange
        var schema = CreateCompositeSchema();
        var plan = PlanOperation(schema, "{ productBySlug(slug: \"1\") { id name } }");
        var document = new CompositeResultDocument(CommonTestExtensions.CreateArena(), plan.Operation, 0);
        var productBySlug = document.Data.GetProperty("productBySlug");
        productBySlug.SetNullValue();

        // act
        var fusedError = Record.Exception(() => productBySlug.TryGetObjectContext(out _));
        var directError = Record.Exception(() => productBySlug.GetObjectContext());

        // assert
        Assert.IsType<ArgumentOutOfRangeException>(fusedError);
        Assert.IsType<ArgumentOutOfRangeException>(directError);
        Assert.Equal(directError.Message, fusedError.Message);
    }

    [Fact]
    public void TryGetObjectContext_Should_ReturnUpgradedContext_When_TargetWasUpgraded()
    {
        // arrange
        // Two aliases of the same field compile to two distinct selection sets that both
        // select the id field, mirroring the shape of an @interfaceObject upgrade.
        var schema = CreateCompositeSchema();
        var plan = PlanOperation(
            schema,
            """
            {
                first: productBySlug(slug: "1") { id name }
                second: productBySlug(slug: "2") { id }
            }
            """);
        var document = new CompositeResultDocument(CommonTestExtensions.CreateArena(), plan.Operation, 0);
        var operation = document.Data.Operation;

        var first = document.Data.GetProperty("first");
        var firstSelectionSet = operation.GetSelectionSet(first.AssertSelection());
        var secondSelectionSet = operation.GetSelectionSet(
            document.Data.GetProperty("second").AssertSelection());
        first.SetObjectValue(firstSelectionSet);

        var payload = """{"id":1}"""u8.ToArray();
        var source = SourceResultDocument.Parse(
            CommonTestExtensions.CreateArena(),
            payload,
            payload.Length);
        first.GetProperty("id").SetLeafValue(source.Root.GetProperty("id"));

        // act
        document.UpgradeObject(first, secondSelectionSet);
        var initialized = first.TryGetObjectContext(out var objectContext);

        // assert
        Assert.True(initialized);
        Assert.Same(secondSelectionSet, objectContext.SelectionSet);
        Assert.True(objectContext.TryGetProperty("id"u8, out var id, out _));
        Assert.Equal(JsonValueKind.Number, id.ValueKind);
        Assert.Equal(first.GetProperty("id").Cursor, id.Cursor);
    }

    [Fact]
    public void GetProperty_Should_ReturnCarriedObjectAndList_When_TargetWasUpgraded()
    {
        // arrange
        using var document = CreateUpgradedDocument(dimensionFields: "width");
        var first = document.Data.GetProperty("first");

        // act
        var dimension = first.GetProperty("dimension");
        var reviews = first.GetProperty("reviews");

        // assert
        Assert.Equal(JsonValueKind.Object, dimension.ValueKind);
        Assert.Equal(JsonValueKind.Array, reviews.ValueKind);
        Assert.Equal("first.dimension.width", dimension.GetProperty("width").Path.ToString());
        Assert.Equal("first.reviews[0].body", reviews[0].GetProperty("body").Path.ToString());
        Assert.Equal(reviews.Cursor, reviews[0].Parent.Cursor);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WriteDataTo_Should_WriteCarriedValues_When_TargetWasUpgraded(bool hasNullMarkers)
    {
        // arrange
        using var document = CreateUpgradedDocument(dimensionFields: "width");

        if (hasNullMarkers)
        {
            document.Data.GetProperty("second").SetNullMarker();
        }

        // act
        var json = WriteData(document, indented: false);

        // assert
        json.MatchInlineSnapshot(
            """
            {"first":{"dimension":{"width":3},"reviews":[{"body":"Great"}]},"second":null}
            """);
    }

    [Fact]
    public void UpgradeObject_Should_KeepNullMarker_When_CarriedObjectIsMarked()
    {
        // arrange
        using var document = CreateCompletedDocument(dimensionFields: "width");
        var first = document.Data.GetProperty("first");
        first.GetProperty("dimension").SetNullMarker();

        // act
        UpgradeFirst(document);

        // assert
        Assert.True(first.GetProperty("dimension").IsNullMarker);
        WriteData(document, indented: false).MatchInlineSnapshot(
            """
            {"first":{"dimension":null,"reviews":[{"body":"Great"}]},"second":null}
            """);
    }

    [Fact]
    public void UpgradeObject_Should_ReuseListRows_When_CarriedListHoldsLeafValues()
    {
        // arrange
        var schema = ComposeSchema(
            """
            type Query {
              product: Product
            }

            type Product {
              tags: [String!]
            }
            """);
        var plan = PlanOperation(
            schema,
            "{ first: product { tags } second: product { tags } }");
        var operation = plan.Operation;
        using var document = new CompositeResultDocument(
            CommonTestExtensions.CreateArena(),
            operation,
            includeFlags: 0);
        var payload = """{"tag":"new"}"""u8.ToArray();
        var source = SourceResultDocument.Parse(
            CommonTestExtensions.CreateArena(),
            payload,
            payload.Length);
        var first = document.Data.GetProperty("first");
        first.SetObjectValue(operation.GetSelectionSet(first.AssertSelection()));
        var tags = first.GetProperty("tags");
        tags.SetArrayValue(1);
        tags[0].SetLeafValue(source.Root.GetProperty("tag"));
        var item = tags[0].Cursor;

        // act
        UpgradeFirst(document);

        // assert
        var carriedTags = first.GetProperty("tags");
        Assert.NotEqual(tags.Cursor, carriedTags.Cursor);
        Assert.Equal(item, carriedTags[0].Cursor);
        Assert.Equal(carriedTags.Cursor, carriedTags[0].Parent.Cursor);
        WriteData(document, indented: true).MatchInlineSnapshot(
            """
            {
              "first": {
                "tags": [
                  "new"
                ]
              },
              "second": null
            }
            """);
    }

    [Fact]
    public void WriteDataTo_Should_WriteCarriedValues_When_OutputIsIndented()
    {
        // arrange
        using var document = CreateUpgradedDocument(dimensionFields: "width");

        // act
        var json = WriteData(document, indented: true);

        // assert
        json.MatchInlineSnapshot(
            """
            {
              "first": {
                "dimension": {
                  "width": 3
                },
                "reviews": [
                  {
                    "body": "Great"
                  }
                ]
              },
              "second": null
            }
            """);
    }

    [Fact]
    public void WriteDataTo_Should_WritePendingField_When_UpgradeSelectsMoreOfCarriedObject()
    {
        // arrange
        using var document = CreateUpgradedDocument(dimensionFields: "width height");

        // act
        var json = WriteData(document, indented: true);

        // assert
        json.MatchInlineSnapshot(
            """
            {
              "first": {
                "dimension": {
                  "width": 3,
                  "height": null
                },
                "reviews": [
                  {
                    "body": "Great"
                  }
                ]
              },
              "second": null
            }
            """);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(0, true)]
    [InlineData(1, false)]
    [InlineData(1, true)]
    public void WriteDataTo_Should_WriteLaterValues_When_ReplacedObjectSharedFormattedJson(
        int upgradedIndex,
        bool upgradesParent)
    {
        // arrange
        // the details of all products share the formatted JSON of the first one
        var schema = ComposeSchema(
            """
            type Query {
              products: [Product]
            }

            type Product {
              detail: Detail
            }

            type Detail {
              name: String
              code: Int
            }
            """);
        var plan = PlanOperation(
            schema,
            "{ products { detail { name code } } other: products { detail { name code } } }");
        var operation = plan.Operation;
        using var document = new CompositeResultDocument(
            CommonTestExtensions.CreateArena(),
            operation,
            includeFlags: 0);
        var payload = """{"name":"a","code":1,"first":10,"second":20}"""u8.ToArray();
        var source = SourceResultDocument.Parse(
            CommonTestExtensions.CreateArena(),
            payload,
            payload.Length);
        var products = document.Data.GetProperty("products");
        products.SetArrayValue(4);

        for (var i = 0; i < 4; i++)
        {
            products[i].SetObjectValue(operation.GetSelectionSet(products.AssertSelection()));
            var detail = products[i].GetProperty("detail");
            detail.SetObjectValue(operation.GetSelectionSet(detail.AssertSelection()));
            detail.GetProperty("name").SetLeafValue(source.Root.GetProperty("name"));
            detail.GetProperty("code").SetLeafValue(source.Root.GetProperty("code"));

            if (i > 0)
            {
                ShareFormattedJson(document, products[0].GetProperty("detail"), detail);
            }
        }

        var productSelectionSet = operation.GetSelectionSet(
            document.Data.GetProperty("other").AssertSelection());
        Assert.True(productSelectionSet.TryGetSelection("detail", out var detailSelection));

        // act
        if (upgradesParent)
        {
            document.UpgradeObject(products[upgradedIndex], productSelectionSet);
        }
        else
        {
            document.UpgradeObject(
                products[upgradedIndex].GetProperty("detail"),
                operation.GetSelectionSet(detailSelection));
        }

        products[0].GetProperty("detail").GetProperty("code")
            .SetLeafValue(source.Root.GetProperty("first"));
        products[1].GetProperty("detail").GetProperty("code")
            .SetLeafValue(source.Root.GetProperty("second"));

        // assert
        var upgraded = products[upgradedIndex].GetProperty("detail");
        Assert.Equal(0, document._metaDb.Get(upgraded.Cursor).SizeOrLength);
        using var response = JsonDocument.Parse(WriteData(document, indented: false));
        JsonSerializer.Serialize(
            response.RootElement,
            new JsonSerializerOptions { WriteIndented = true }).MatchInlineSnapshot(
            """
            {
              "products": [
                {
                  "detail": {
                    "name": "a",
                    "code": 10
                  }
                },
                {
                  "detail": {
                    "name": "a",
                    "code": 20
                  }
                },
                {
                  "detail": {
                    "name": "a",
                    "code": 1
                  }
                },
                {
                  "detail": {
                    "name": "a",
                    "code": 1
                  }
                }
              ],
              "other": null
            }
            """);
    }

    [Fact]
    public void Add_SourceResult_Leaf_Value()
    {
        // arrange
        var schema = CreateCompositeSchema();

        var plan = PlanOperation(
            schema,
            """
            {
                productBySlug(slug: "1") {
                    ... Product
                }
            }

            fragment Product on Product {
                id
                name
            }
            """);

        var compositeResult = new CompositeResultDocument(CommonTestExtensions.CreateArena(), plan.Operation, 0);
        var operation = compositeResult.Data.Operation;

        var productBySlug = compositeResult.Data.GetProperty("productBySlug");
        var productBySlugSelection = productBySlug.AssertSelection();
        var selectionSet = operation.GetSelectionSet(productBySlugSelection);
        productBySlug.SetObjectValue(selectionSet);

        var result =
            """
            {
              "id": 1,
              "name": "Abc"
            }
            """u8.ToArray();
        var sourceResult = SourceResultDocument.Parse(CommonTestExtensions.CreateArena(), result, result.Length);

        // act
        productBySlug.GetProperty("id").SetLeafValue(sourceResult.Root.GetProperty("id"));
        productBySlug.GetProperty("name").SetLeafValue(sourceResult.Root.GetProperty("name"));

        // assert
        Assert.Equal(JsonValueKind.Number, productBySlug.GetProperty("id").ValueKind);
        Assert.Equal(JsonValueKind.String, productBySlug.GetProperty("name").ValueKind);
    }

    [Theory]
    [InlineData("{ item { json name } }", 300, 2)]
    [InlineData("{ item { json name } }", 700, 3)]
    [InlineData("{ item { name json } }", 300, 2)]
    [InlineData("{ item { name json } }", 700, 3)]
    public void TryGetProperty_Should_ReturnFalse_When_LeafValueIsAnObject(
        string operation,
        int leadingNumbers,
        int sourceChunk)
    {
        // arrange
        var schema = ComposeSchema(
            """
            # name: test
            type Query {
              item: Item
            }

            type Item {
              json: JSON
              name: String
            }

            scalar JSON
            """);
        var plan = PlanOperation(schema, operation);
        var numbers = string.Join(",", Enumerable.Range(0, leadingNumbers));
        var payload = Encoding.UTF8.GetBytes(
            $$$"""{"numbers":[{{{numbers}}}],"json":{"name":"a"}}""");
        var source = SourceResultDocument.Parse(
            CommonTestExtensions.CreateArena(),
            payload,
            payload.Length);
        var sourceValue = source.Root.GetProperty("json");

        var document = new CompositeResultDocument(
            CommonTestExtensions.CreateArena(),
            plan.Operation,
            0);
        var item = document.Data.GetProperty("item");
        item.SetObjectValue(plan.Operation.GetSelectionSet(item.AssertSelection()));
        var json = item.GetProperty("json");
        json.SetLeafValue(sourceValue);

        // act
        var foundByString = json.TryGetProperty("name", out _);
        var foundByUtf8Name = json.TryGetProperty("name"u8, out _);

        // assert
        Assert.Equal(sourceChunk, sourceValue._cursor.Chunk);
        Assert.False(foundByString);
        Assert.False(foundByUtf8Name);
    }

    [Fact]
    public void Invalidate_Object()
    {
        // arrange
        var schema = CreateCompositeSchema();

        var plan = PlanOperation(
            schema,
            """
            {
                productBySlug(slug: "1") {
                    ... Product
                }
            }

            fragment Product on Product {
                id
                name
            }
            """);

        var compositeResult = new CompositeResultDocument(CommonTestExtensions.CreateArena(), plan.Operation, 0);
        var operation = compositeResult.Data.Operation;

        var productBySlug = compositeResult.Data.GetProperty("productBySlug");
        var productBySlugSelection = productBySlug.AssertSelection();
        var selectionSet = operation.GetSelectionSet(productBySlugSelection);
        productBySlug.SetObjectValue(selectionSet);

        // act
        productBySlug.Invalidate();

        // assert
        Assert.True(productBySlug.IsInvalidated);
    }

    [Fact]
    public void Invalidate_Data()
    {
        // arrange
        var schema = CreateCompositeSchema();

        var plan = PlanOperation(
            schema,
            """
            {
                productBySlug(slug: "1") {
                    ... Product
                }
            }

            fragment Product on Product {
                id
                name
            }
            """);

        var compositeResult = new CompositeResultDocument(CommonTestExtensions.CreateArena(), plan.Operation, 0);

        // act
        compositeResult.Data.Invalidate();

        // assert
        Assert.True(compositeResult.Data.IsInvalidated);
    }

    [Fact]
    public void WriteTo_Should_MaskOnlyMarkedLogicalReference_When_ValueIsShared()
    {
        // arrange
        var schema = CreateCompositeSchema();
        var plan = PlanOperation(
            schema,
            """
            {
              first: productBySlug(slug: "1") { id name }
              second: productBySlug(slug: "1") { id name }
            }
            """);
        var document = new CompositeResultDocument(CommonTestExtensions.CreateArena(), plan.Operation, 0);
        var first = document.Data.GetProperty("first");
        var second = document.Data.GetProperty("second");
        var selectionSet = plan.Operation.GetSelectionSet(first.AssertSelection());
        var shared = document.CreateObject(first.Cursor, selectionSet);
        document.AssignCompositeValue(first, shared);
        document.AssignCompositeValue(second, shared);

        var payload = """{"id":1,"name":"shared"}"""u8.ToArray();
        var source = SourceResultDocument.Parse(
            CommonTestExtensions.CreateArena(),
            payload,
            payload.Length);
        shared.GetProperty("id").SetLeafValue(source.Root.GetProperty("id"));
        shared.GetProperty("name").SetLeafValue(source.Root.GetProperty("name"));

        // act
        first.SetNullMarker();

        // assert
        using var buffer = new PooledArrayWriter();
        document.Data.WriteTo(buffer);
        Encoding.UTF8.GetString(buffer.WrittenSpan).MatchInlineSnapshot(
            """
            {"first":null,"second":{"id":1,"name":"shared"}}
            """);
        Assert.Equal("shared", first.GetProperty("name").AssertString());
        Assert.Equal("shared", second.GetProperty("name").AssertString());
    }

    [Fact]
    public void NullMarkerState_Should_PreserveMarkers_AcrossFinalizationTransitions()
    {
        // arrange
        var schema = CreateCompositeSchema();
        var plan = PlanOperation(schema, "{ productBySlug(slug: \"1\") { id } }");
        var document = new CompositeResultDocument(
            CommonTestExtensions.CreateArena(),
            plan.Operation,
            0);
        var states = new List<string>();

        // act
        RecordState("none");

        document.RequireNullMarkerFinalization();
        RecordState("requires");

        document.CompleteNullMarkerFinalization();
        RecordState("complete without marker");

        document.Data.SetNullMarker();
        RecordState("has marker");

        document.RequireNullMarkerFinalization();
        RecordState("both after later require");

        document.CompleteNullMarkerFinalization();
        RecordState("complete preserves marker");

        // assert
        string.Join(Environment.NewLine, states).MatchInlineSnapshot(
            """
            none: requires=False, markers=False
            requires: requires=True, markers=False
            complete without marker: requires=False, markers=False
            has marker: requires=False, markers=True
            both after later require: requires=True, markers=True
            complete preserves marker: requires=False, markers=True
            """);

        void RecordState(string name)
            => states.Add(
                $"{name}: requires={document.RequiresNullMarkerFinalization}, "
                + $"markers={document.HasNullMarkers}");
    }

    [Fact]
    public void Enumerate_Object()
    {
        // arrange
        var schema = CreateCompositeSchema();

        var plan = PlanOperation(
            schema,
            """
            {
                productBySlug(slug: "1") {
                    ... Product
                }
            }

            fragment Product on Product {
                id
                name
            }
            """);

        var compositeResult = new CompositeResultDocument(CommonTestExtensions.CreateArena(), plan.Operation, 0);
        var operation = compositeResult.Data.Operation;

        var productBySlug = compositeResult.Data.GetProperty("productBySlug");
        var productBySlugSelection = productBySlug.AssertSelection();
        var selectionSet = operation.GetSelectionSet(productBySlugSelection);
        productBySlug.SetObjectValue(selectionSet);

        var result =
            """
                {
                  "id": 1,
                  "name": "Abc"
                }
                """u8.ToArray();

        var sourceResult = SourceResultDocument.Parse(CommonTestExtensions.CreateArena(), result, result.Length);
        productBySlug.GetProperty("id").SetLeafValue(sourceResult.Root.GetProperty("id"));
        productBySlug.GetProperty("name").SetLeafValue(sourceResult.Root.GetProperty("name"));

        // act
        var enumerator = productBySlug.EnumerateObject();

        // assert
        Assert.True(enumerator.MoveNext());
        Assert.Equal("id", enumerator.Current.Name);
        Assert.Equal(1, enumerator.Current.Value.GetInt32());

        Assert.True(enumerator.MoveNext());
        Assert.Equal("name", enumerator.Current.Name);
        Assert.Equal("Abc", enumerator.Current.Value.AssertString());

        Assert.False(enumerator.MoveNext());
    }

    [Fact]
    public void Enumerate_Array()
    {
        // arrange
        var schema = ComposeShoppingSchema();

        var plan = PlanOperation(
            schema,
            """
            {
                users {
                    nodes {
                        name
                    }
                }
            }
            """);

        var compositeResult = new CompositeResultDocument(CommonTestExtensions.CreateArena(), plan.Operation, 0);
        var operation = compositeResult.Data.Operation;

        var users = compositeResult.Data.GetProperty("users");
        var usersSelection = users.AssertSelection();
        var usersSelectionSet = operation.GetSelectionSet(usersSelection);
        users.SetObjectValue(usersSelectionSet);

        var nodes = users.GetProperty("nodes");
        var nodesSelection = nodes.AssertSelection();
        var nodesSelectionSet = operation.GetSelectionSet(nodesSelection);
        nodes.SetArrayValue(3);

        var result =
            """
                {
                  "name1": "Abc",
                  "name2": "Def",
                  "name3": "Ghi"
                }
                """u8.ToArray();

        var sourceResult = SourceResultDocument.Parse(CommonTestExtensions.CreateArena(), result, result.Length);
        var i = 0;

        // act
        foreach (var element in nodes.EnumerateArray())
        {
            element.SetObjectValue(nodesSelectionSet);
            var name = element.GetProperty("name");
            name.SetLeafValue(sourceResult.Root.GetProperty("name" + ++i));
        }

        // assert
        using var enumerator = nodes.EnumerateArray().GetEnumerator();

        Assert.True(enumerator.MoveNext());
        Assert.Equal("Abc", enumerator.Current.GetProperty("name").AssertString());

        Assert.True(enumerator.MoveNext());
        Assert.Equal("Def", enumerator.Current.GetProperty("name").AssertString());

        Assert.True(enumerator.MoveNext());
        Assert.Equal("Ghi", enumerator.Current.GetProperty("name").AssertString());

        Assert.False(enumerator.MoveNext());
    }

    [Fact]
    public void Path_Fields_Only()
    {
        // arrange
        var schema = CreateCompositeSchema();

        var plan = PlanOperation(
            schema,
            """
            {
                productBySlug(slug: "1") {
                    ... Product
                }
            }

            fragment Product on Product {
                id
                name
            }
            """);

        var compositeResult = new CompositeResultDocument(CommonTestExtensions.CreateArena(), plan.Operation, 0);
        var operation = compositeResult.Data.Operation;

        var productBySlug = compositeResult.Data.GetProperty("productBySlug");
        var productBySlugSelection = productBySlug.AssertSelection();
        var selectionSet = operation.GetSelectionSet(productBySlugSelection);
        productBySlug.SetObjectValue(selectionSet);

        var result =
            """
                {
                  "id": 1,
                  "name": "Abc"
                }
                """u8.ToArray();

        var sourceResult = SourceResultDocument.Parse(CommonTestExtensions.CreateArena(), result, result.Length);
        productBySlug.GetProperty("id").SetLeafValue(sourceResult.Root.GetProperty("id"));
        productBySlug.GetProperty("name").SetLeafValue(sourceResult.Root.GetProperty("name"));

        // act
        var path = productBySlug.GetProperty("name").Path;

        // assert
        Assert.Equal("productBySlug.name", path.ToString());
    }

    [Fact]
    public void Path_Array_Index()
    {
        // arrange
        var schema = ComposeShoppingSchema();

        var plan = PlanOperation(
            schema,
            """
            {
                users {
                    nodes {
                        name
                    }
                }
            }
            """);

        var compositeResult = new CompositeResultDocument(CommonTestExtensions.CreateArena(), plan.Operation, 0);
        var operation = compositeResult.Data.Operation;

        var users = compositeResult.Data.GetProperty("users");
        var usersSelection = users.AssertSelection();
        var usersSelectionSet = operation.GetSelectionSet(usersSelection);
        users.SetObjectValue(usersSelectionSet);

        var nodes = users.GetProperty("nodes");
        var nodesSelection = nodes.AssertSelection();
        var nodesSelectionSet = operation.GetSelectionSet(nodesSelection);
        nodes.SetArrayValue(1);

        var element = nodes[0];
        element.SetObjectValue(nodesSelectionSet);

        var name = element.GetProperty("name");

        var result =
            """
                {
                  "name": "Abc"
                }
                """u8.ToArray();

        var sourceResult = SourceResultDocument.Parse(CommonTestExtensions.CreateArena(), result, result.Length);
        name.SetLeafValue(sourceResult.Root.GetProperty("name"));

        // act
        var path = name.Path;

        // assert
        Assert.Equal("users.nodes[0].name", path.ToString());
    }

    [Fact]
    public void Write_Document_To_BufferWriter()
    {
        // arrange
        using var buffer = new PooledArrayWriter();

        var schema = ComposeShoppingSchema();

        var plan = PlanOperation(
            schema,
            """
            {
                users {
                    nodes {
                        name
                    }
                }
            }
            """);

        var compositeResult = new CompositeResultDocument(CommonTestExtensions.CreateArena(), plan.Operation, 0);
        var operation = compositeResult.Data.Operation;

        var users = compositeResult.Data.GetProperty("users");
        var usersSelection = users.AssertSelection();
        var usersSelectionSet = operation.GetSelectionSet(usersSelection);
        users.SetObjectValue(usersSelectionSet);

        var nodes = users.GetProperty("nodes");
        var nodesSelection = nodes.AssertSelection();
        var nodesSelectionSet = operation.GetSelectionSet(nodesSelection);
        nodes.SetArrayValue(3);

        var result =
            """
                {
                  "name1": "Abc",
                  "name2": "Def",
                  "name3": "Ghi"
                }
                """u8.ToArray();

        var sourceResult = SourceResultDocument.Parse(CommonTestExtensions.CreateArena(), result, result.Length);
        var i = 0;

        foreach (var element in nodes.EnumerateArray())
        {
            element.SetObjectValue(nodesSelectionSet);
            var name = element.GetProperty("name");
            var propertyRow = compositeResult._metaDb.Get(name.Cursor);
            Assert.Equal(name.AssertSelection().Id, propertyRow.OperationReferenceId);

            name.SetLeafValue(sourceResult.Root.GetProperty("name" + ++i));

            var valueRow = compositeResult._metaDb.Get(name.Cursor);
            Assert.Equal(name.AssertSelection().Id, valueRow.OperationReferenceId);
            Assert.Equal(ElementTokenType.String, valueRow.TokenType);
        }

        // act
        var operationResultData = new OperationResultData(
            compositeResult,
            compositeResult.Data.IsNullOrInvalidated,
            compositeResult,
            compositeResult);
        var operationResult = new OperationResult(
            operationResultData);

        new JsonResultFormatter(indented: true).Format(operationResult, buffer);

        // assert
        var json = Encoding.UTF8.GetString(buffer.WrittenSpan);
        json.MatchSnapshot();
    }

    [Fact]
    public void WriteTo_Should_WriteEverySourceValue_When_SourceDocumentsExceedInitialCapacity()
    {
        // arrange
        const int count = 40;
        var schema = ComposeShoppingSchema();

        var plan = PlanOperation(
            schema,
            """
            {
                users {
                    nodes {
                        name
                    }
                }
            }
            """);

        using var compositeResult = new CompositeResultDocument(CommonTestExtensions.CreateArena(), plan.Operation, 0);
        var operation = compositeResult.Data.Operation;

        var users = compositeResult.Data.GetProperty("users");
        users.SetObjectValue(operation.GetSelectionSet(users.AssertSelection()));

        var nodes = users.GetProperty("nodes");
        var nodesSelectionSet = operation.GetSelectionSet(nodes.AssertSelection());
        nodes.SetArrayValue(count);

        // every name comes from its own source document
        var index = 0;

        foreach (var element in nodes.EnumerateArray())
        {
            var payload = Encoding.UTF8.GetBytes($$"""{"name":"name-{{index++}}"}""");
            var source = SourceResultDocument.Parse(CommonTestExtensions.CreateArena(), payload, payload.Length);
            element.SetObjectValue(nodesSelectionSet);
            element.GetProperty("name").SetLeafValue(source.Root.GetProperty("name"));
        }

        using var buffer = new PooledArrayWriter();

        // act
        compositeResult.Data.WriteTo(buffer);

        // assert
        var names = Enumerable.Range(0, count).Select(static i => $$"""{"name":"name-{{i}}"}""");
        Assert.Equal(
            $$$"""{"users":{"nodes":[{{{string.Join(",", names)}}}]}}""",
            Encoding.UTF8.GetString(buffer.WrittenSpan));
    }

    [Fact]
    public void GetString_Should_ReturnValueOfOwnSourceDocument_When_SourceDocumentCountExceeds32768()
    {
        // arrange
        const int count = 32_769;
        using var document = CreateUsersResultWithSourceDocumentPerNode(count, static i => $"item-{i:D5}");
        var nodes = document.Data.GetProperty("users").GetProperty("nodes");

        // act
        var lastWithinLimit = nodes[count - 2].GetProperty("name").GetString();
        var firstBeyondLimit = nodes[count - 1].GetProperty("name").GetString();

        // assert
        Assert.Equal("item-32767", lastWithinLimit);
        Assert.Equal("item-32768", firstBeyondLimit);
    }

    [Fact]
    public void WriteDataTo_Should_WriteValueOfOwnSourceDocument_When_SourceDocumentCountExceeds32768()
    {
        // arrange
        const int count = 32_769;
        using var document = CreateUsersResultWithSourceDocumentPerNode(count, static i => $"item-{i:D5}");
        using var buffer = new PooledArrayWriter();
        var writer = new JsonWriter(buffer, new JsonWriterOptions { SkipValidation = true });

        // act
        document.WriteDataTo(writer);

        // assert
        SampleUsersNodes(buffer).MatchInlineSnapshots(
        [
            "32769",
            """{"name":"item-00000"}""",
            """{"name":"item-32767"}""",
            """{"name":"item-32768"}"""
        ]);
    }

    [Fact]
    public void WriteDataTo_Should_WriteValueLongerThanFirstSourceDocument_When_SourceDocumentCountExceeds32768()
    {
        // arrange
        const int count = 32_769;
        const string longName = "a value that is longer than the first source document";
        using var document = CreateUsersResultWithSourceDocumentPerNode(
            count,
            static i => i < count - 1 ? "a" : longName);
        using var buffer = new PooledArrayWriter();
        var writer = new JsonWriter(buffer, new JsonWriterOptions { SkipValidation = true });

        // act
        document.WriteDataTo(writer);

        // assert
        SampleUsersNodes(buffer).MatchInlineSnapshots(
        [
            "32769",
            """{"name":"a"}""",
            """{"name":"a"}""",
            """{"name":"a value that is longer than the first source document"}"""
        ]);
    }

    [Fact]
    public void WriteDataTo_Should_WriteSourceObjectOfLastSourceDocument_When_SourceDocumentCountExceeds32768()
    {
        // arrange
        const int count = 32_769;
        using var document = CreateUsersResultWithSourcePayloadPerNode(
            count,
            static i => i < count - 1 ? """{"name":"a"}""" : """{"name":{"first":"b"}}""");
        using var buffer = new PooledArrayWriter();
        var writer = new JsonWriter(buffer, new JsonWriterOptions { SkipValidation = true });

        // act
        document.WriteDataTo(writer);

        // assert
        SampleUsersNodes(buffer).MatchInlineSnapshots(
        [
            "32769",
            """{"name":"a"}""",
            """{"name":"a"}""",
            """{"name":{"first":"b"}}"""
        ]);
    }

    [Fact]
    public void WriteDataTo_Should_WriteMinimizedJson_When_NamesAndValuesHaveMixedLengths()
    {
        // arrange
        var schema = ComposeShoppingSchema();

        var plan = PlanOperation(
            schema,
            """
            {
                users {
                    nodes {
                        short: name
                        aliasThatIsLongerThanThirtyTwoBytes: name
                        name
                    }
                }
            }
            """);

        using var document = new CompositeResultDocument(CommonTestExtensions.CreateArena(), plan.Operation, 0);
        var operation = document.Data.Operation;

        var users = document.Data.GetProperty("users");
        users.SetObjectValue(operation.GetSelectionSet(users.AssertSelection()));

        var nodes = users.GetProperty("nodes");
        var nodesSelectionSet = operation.GetSelectionSet(nodes.AssertSelection());
        nodes.SetArrayValue(2);

        // the value of c ends where the source data ends
        var payload = """{"a":"short","b":"a value that is longer than thirty-two bytes","c":"end"}"""u8.ToArray();
        var source = SourceResultDocument.Parse(CommonTestExtensions.CreateArena(), payload, payload.Length);

        foreach (var element in nodes.EnumerateArray())
        {
            element.SetObjectValue(nodesSelectionSet);
            element.GetProperty("short").SetLeafValue(source.Root.GetProperty("a"));
            element.GetProperty("aliasThatIsLongerThanThirtyTwoBytes").SetLeafValue(source.Root.GetProperty("b"));
            element.GetProperty("name").SetLeafValue(source.Root.GetProperty("c"));
        }

        using var buffer = new PooledArrayWriter();
        var writer = new JsonWriter(buffer, new JsonWriterOptions { SkipValidation = true });

        // act
        document.WriteDataTo(writer);

        // assert
        Encoding.UTF8.GetString(buffer.WrittenSpan).MatchInlineSnapshot(
            """
            {"users":{"nodes":[{"short":"short","aliasThatIsLongerThanThirtyTwoBytes":"a value that is longer than thirty-two bytes","name":"end"},{"short":"short","aliasThatIsLongerThanThirtyTwoBytes":"a value that is longer than thirty-two bytes","name":"end"}]}}
            """);
    }

    [Theory]
    [InlineData(false, "{\"productBySlug\":{\"id\":[null,true,false]}}")]
    [InlineData(
        true,
        "{\n  \"productBySlug\": {\n    \"id\": [\n      null,\n      true,\n      false\n    ]\n  }\n}")]
    public void WriteDataTo_Should_PreserveNestedValues_When_RowsCrossChunkBoundaries(
        bool indented,
        string expected)
    {
        var schema = CreateCompositeSchema();
        var plan = PlanOperation(
            schema,
            """
            {
                productBySlug(slug: "1") {
                    id
                }
            }
            """);
        var document = new CompositeResultDocument(CommonTestExtensions.CreateArena(), plan.Operation, 0);
        var rootValue = document.Data.GetProperty("productBySlug");
        var rootSelection = rootValue.AssertSelection();
        var childSelectionSet = plan.Operation.GetSelectionSet(rootSelection);
        Assert.Equal(1, childSelectionSet.Selections.Length);
        var childSelection = childSelectionSet.Selections[0];
        ref var metaDb = ref document._metaDb;

        var firstChunkBoundary = CompositeResultDocument.Cursor.RowsPerChunkFor(0) - 2;

        while (metaDb.NextCursor.Index < firstChunkBoundary)
        {
            metaDb.AppendNull(parentRow: 0);
        }

        var objectStart = metaDb.AppendStartObject(
            rootValue.Cursor.Value,
            childSelectionSet.Id,
            propertyCount: 1,
            flags: CompositeResultDocument.ElementFlags.None);
        var childValue = metaDb.AppendEmptyProperty(
            objectStart.Value,
            childSelection.Id,
            flags: CompositeResultDocument.ElementFlags.None);
        metaDb.AppendEndObject();

        var arrayBoundaryChunk = metaDb.NextCursor.Chunk;
        var arrayBoundary = CompositeResultDocument.Cursor.From(
            arrayBoundaryChunk,
            CompositeResultDocument.Cursor.RowsPerChunkFor(arrayBoundaryChunk) - 1);

        while (metaDb.NextCursor.Index < arrayBoundary.Index)
        {
            metaDb.AppendNull(parentRow: 0);
        }

        var arrayStart = metaDb.AppendStartArray(
            childValue.Value,
            length: 3,
            flags: CompositeResultDocument.ElementFlags.None);
        Assert.Equal(arrayBoundary, arrayStart);
        metaDb.AppendNull(arrayStart.Value);
        metaDb.Append(ElementTokenType.True, parentRow: arrayStart.Value);
        metaDb.Append(ElementTokenType.False, parentRow: arrayStart.Value);
        metaDb.AppendEndArray();

        metaDb.ReplaceValue(
            childValue,
            ElementTokenType.Reference,
            location: arrayStart.Value);
        metaDb.ReplaceValue(
            rootValue.Cursor,
            ElementTokenType.Reference,
            location: objectStart.Value);

        using var buffer = new PooledArrayWriter();
        var writer = new JsonWriter(
            buffer,
            new JsonWriterOptions { Indented = indented, SkipValidation = true });

        document.WriteDataTo(writer);

        Assert.Equal(expected, Encoding.UTF8.GetString(buffer.WrittenSpan));
    }

    [Fact]
    public void WriteDataTo_Should_SkipInternalAndExcludedProperties_When_SkippedPairCrossesChunkBoundary()
    {
        // arrange
        const int propertyCount = 30;
        var schema = CreateCompositeSchema();
        var plan = PlanOperation(
            schema,
            """
            {
                productBySlug(slug: "1") {
                    id
                }
            }
            """);
        var document = new CompositeResultDocument(CommonTestExtensions.CreateArena(), plan.Operation, 0);
        var rootValue = document.Data.GetProperty("productBySlug");
        var childSelectionSet = plan.Operation.GetSelectionSet(rootValue.AssertSelection());
        Assert.Equal(1, childSelectionSet.Selections.Length);
        var childSelection = childSelectionSet.Selections[0];
        ref var metaDb = ref document._metaDb;

        // Property 22 takes the last row of the first chunk, property 23 the first row of the next.
        while (metaDb.NextCursor.Index < CompositeResultDocument.Cursor.RowsPerChunkFor(0) - 24)
        {
            metaDb.AppendNull(parentRow: 0);
        }

        var objectStart = metaDb.AppendStartObject(
            rootValue.Cursor.Value,
            childSelectionSet.Id,
            propertyCount,
            CompositeResultDocument.ElementFlags.None);

        var propertyRows = new CompositeResultDocument.Cursor[propertyCount];

        for (var i = 0; i < propertyCount; i++)
        {
            var flags = i switch
            {
                22 => CompositeResultDocument.ElementFlags.IsInternal,
                23 => CompositeResultDocument.ElementFlags.IsExcluded,
                _ => CompositeResultDocument.ElementFlags.None
            };

            propertyRows[i] = metaDb.AppendEmptyProperty(
                objectStart.Value,
                childSelection.Id,
                flags);
        }

        metaDb.AppendEndObject();
        metaDb.ReplaceValue(
            rootValue.Cursor,
            ElementTokenType.Reference,
            location: objectStart.Value);

        using var buffer = new PooledArrayWriter();
        var writer = new JsonWriter(
            buffer,
            new JsonWriterOptions { Indented = false, SkipValidation = true });

        // act
        document.WriteDataTo(writer);

        // assert
        var expected = new StringBuilder("{\"productBySlug\":{");

        for (var i = 0; i < propertyCount - 2; i++)
        {
            if (i > 0)
            {
                expected.Append(',');
            }

            expected.Append("\"id\":null");
        }

        expected.Append("}}");
        Assert.Equal(
            CompositeResultDocument.Cursor.From(
                0,
                CompositeResultDocument.Cursor.RowsPerChunkFor(0) - 1),
            propertyRows[22]);
        Assert.Equal(CompositeResultDocument.Cursor.From(1, 0), propertyRows[23]);
        Assert.Equal(expected.ToString(), Encoding.UTF8.GetString(buffer.WrittenSpan));
    }

    [Fact]
    public void SetObjectValue_Should_MaterializeIdenticalSiblings_When_ManyObjectsShareSelectionSet()
    {
        // arrange
        // Each sibling object appends a 3-row template block (StartObject, name property row,
        // EndObject) while the early MetaDb chunks hold far fewer rows than the 303 rows the
        // siblings need, so some blocks must be applied through the chunk-spanning copy.
        // The act loop records the first block that spans a chunk boundary.
        const int nodeCount = 101;
        var schema = ComposeShoppingSchema();

        var plan = PlanOperation(
            schema,
            """
            {
                users {
                    nodes {
                        name
                    }
                }
            }
            """);

        var document = new CompositeResultDocument(CommonTestExtensions.CreateArena(), plan.Operation, 0);
        var operation = document.Data.Operation;

        var users = document.Data.GetProperty("users");
        users.SetObjectValue(operation.GetSelectionSet(users.AssertSelection()));

        var nodes = users.GetProperty("nodes");
        var nodesSelectionSet = operation.GetSelectionSet(nodes.AssertSelection());
        nodes.SetArrayValue(nodeCount);

        var sourceJson = new StringBuilder("{");

        for (var i = 0; i < nodeCount; i++)
        {
            if (i > 0)
            {
                sourceJson.Append(',');
            }

            sourceJson.Append($"\"name{i}\":\"User {i}\"");
        }

        sourceJson.Append('}');
        var sourceBytes = Encoding.UTF8.GetBytes(sourceJson.ToString());
        var sourceResult = SourceResultDocument.Parse(
            CommonTestExtensions.CreateArena(),
            sourceBytes,
            sourceBytes.Length);

        // act
        var index = 0;
        var firstSplitIndex = -1;

        foreach (var element in nodes.EnumerateArray())
        {
            var blockStart = document._metaDb.NextCursor;
            element.SetObjectValue(nodesSelectionSet);
            var blockEnd = document._metaDb.NextCursor - 1;

            if (firstSplitIndex < 0 && blockStart.Chunk != blockEnd.Chunk)
            {
                firstSplitIndex = index;
            }

            element.GetProperty("name").SetLeafValue(sourceResult.Root.GetProperty("name" + index));
            index++;
        }

        // assert
        using var buffer = new PooledArrayWriter();
        var writer = new JsonWriter(
            buffer,
            new JsonWriterOptions { Indented = false, SkipValidation = true });
        document.WriteDataTo(writer);

        var expected = new StringBuilder("{\"users\":{\"nodes\":[");

        for (var i = 0; i < nodeCount; i++)
        {
            if (i > 0)
            {
                expected.Append(',');
            }

            expected.Append($"{{\"name\":\"User {i}\"}}");
        }

        expected.Append("]}}");
        Assert.Equal(expected.ToString(), Encoding.UTF8.GetString(buffer.WrittenSpan));
        Assert.True(
            firstSplitIndex >= 0,
            $"With {CompositeResultDocument.Cursor.RowsPerChunkFor(0)} rows in the first chunk "
            + $"and 3 rows per sibling, at least one of the {nodeCount} sibling blocks must "
            + "span a chunk boundary.");
        Assert.Equal(
            $"users.nodes[{firstSplitIndex}].name",
            nodes[firstSplitIndex].GetProperty("name").Path.ToString());
        Assert.Equal(
            $"users.nodes[{nodeCount - 1}].name",
            nodes[nodeCount - 1].GetProperty("name").Path.ToString());
    }

    [Fact]
    public void CreateObject_Should_NotLeakInclusionIntoSharedTemplate_When_IncludedDocumentBuildsTemplateFirst()
    {
        // arrange
        var schema = CreateCompositeSchema();

        var plan = PlanOperation(
            schema,
            """
            query($flag: Boolean!) {
                productBySlug(slug: "1") {
                    id
                    name @include(if: $flag)
                }
            }
            """);

        // act
        // The first document builds the operation-shared template while the conditional
        // selection is included; the second document reuses that template with the opposite
        // include outcome.
        var includedJson = MaterializeProductResult(plan.Operation, ulong.MaxValue, 0);
        var excludedJson = MaterializeProductResult(plan.Operation, 0, 0);

        // assert
        Assert.Equal("""{"productBySlug":{"id":1,"name":"Abc"}}""", includedJson);
        Assert.Equal("""{"productBySlug":{"id":1}}""", excludedJson);
    }

    [Fact]
    public void CreateObject_Should_NotLeakExclusionIntoSharedTemplate_When_ExcludedDocumentBuildsTemplateFirst()
    {
        // arrange
        var schema = CreateCompositeSchema();

        var plan = PlanOperation(
            schema,
            """
            query($flag: Boolean!) {
                productBySlug(slug: "1") {
                    id
                    name @include(if: $flag)
                }
            }
            """);

        // act
        // The first document builds the operation-shared template while the conditional
        // selection is excluded; the second document reuses that template with the opposite
        // include outcome.
        var excludedJson = MaterializeProductResult(plan.Operation, 0, 0);
        var includedJson = MaterializeProductResult(plan.Operation, ulong.MaxValue, 0);

        // assert
        Assert.Equal("""{"productBySlug":{"id":1}}""", excludedJson);
        Assert.Equal("""{"productBySlug":{"id":1,"name":"Abc"}}""", includedJson);
    }

    [Fact]
    public void CreateObject_Should_NotLeakDeferralIntoSharedTemplate_When_DeferredDocumentBuildsTemplateFirst()
    {
        // arrange
        // The planner splits statically deferred fragments into incremental plans, so a
        // deferred selection only shares a selection set (carrying its defer mask) in a
        // directly compiled operation, as is the case for the operation of an incremental
        // plan.
        var schema = CreateCompositeSchema();
        var document = Utf8GraphQLParser.Parse(
            """
            {
                productBySlug(slug: "1") {
                    id
                    ... @defer {
                        name
                    }
                }
            }
            """);
        var operationDefinition = document.Definitions.OfType<OperationDefinitionNode>().First();
        var compiler = new OperationCompiler(
            schema,
            new DefaultObjectPool<OrderedDictionary<string, List<FieldSelectionNode>>>(
                new DefaultPooledObjectPolicy<OrderedDictionary<string, List<FieldSelectionNode>>>()));
        var operation = compiler.Compile("1", "1", "1", operationDefinition);

        // act
        // The first document builds the operation-shared template while the deferred selection
        // is excluded from the initial payload; the second document reuses that template with
        // the deferral inactive.
        var deferredJson = MaterializeProductResult(operation, 0, ulong.MaxValue);
        var inlineJson = MaterializeProductResult(operation, 0, 0);

        // assert
        Assert.Equal("""{"productBySlug":{"id":1}}""", deferredJson);
        Assert.Equal("""{"productBySlug":{"id":1,"name":"Abc"}}""", inlineJson);
    }

    [Fact]
    public void CreateObject_Should_EmitRowsIdenticalToPerRowAppends_When_TemplateIsApplied()
    {
        // arrange
        var schema = CreateCompositeSchema();

        var plan = PlanOperation(
            schema,
            """
            {
                productBySlug(slug: "1") {
                    __typename
                    id
                    name
                }
            }
            """);

        var document = new CompositeResultDocument(CommonTestExtensions.CreateArena(), plan.Operation, 0);
        var productBySlug = document.Data.GetProperty("productBySlug");
        var selectionSet = plan.Operation.GetSelectionSet(productBySlug.AssertSelection());
        ref var metaDb = ref document._metaDb;

        // act
        // Materialize the same object twice with the same parent: once through the template
        // block copy and once through the per-row appenders the template rendering must stay
        // byte-identical to.
        var templateStart = document.CreateObject(productBySlug.Cursor, selectionSet).Cursor;

        var manualStart = metaDb.AppendStartObject(
            productBySlug.Cursor.Value,
            selectionSet.Id,
            selectionSet.Selections.Length,
            CompositeResultDocument.ElementFlags.None);

        foreach (var selection in selectionSet.Selections)
        {
            var flags = CompositeResultDocument.ElementFlags.None;

            if (selection.IsInternal)
            {
                flags |= CompositeResultDocument.ElementFlags.IsInternal;
            }

            if (selection.Type.Kind is not TypeKind.NonNull)
            {
                flags |= CompositeResultDocument.ElementFlags.IsNullable;
            }

            if (selection.IsEnumValue)
            {
                flags |= CompositeResultDocument.ElementFlags.IsEnumValue;
            }

            if (selection.Field.Name == "__typename")
            {
                metaDb.Append(
                    ElementTokenType.String,
                    location: selectionSet.Id,
                    parentRow: manualStart.Value,
                    operationReferenceId: selection.Id,
                    operationReferenceType: CompositeResultDocument.OperationReferenceType.Selection,
                    flags: flags);
            }
            else
            {
                metaDb.AppendEmptyProperty(manualStart.Value, selection.Id, flags);
            }
        }

        metaDb.AppendEndObject();

        // assert
        var rowCount = selectionSet.Selections.Length + 2;
        var templateRows = new List<string>();
        var manualRows = new List<string>();

        for (var i = 0; i < rowCount; i++)
        {
            templateRows.Add(Describe(document._metaDb.Get(templateStart + i), i, templateStart.Value));
            manualRows.Add(Describe(document._metaDb.Get(manualStart + i), i, manualStart.Value));
        }

        Assert.Equal(manualRows, templateRows);

        static string Describe(CompositeResultDocument.DbRow row, int index, int startValue)
        {
            // Parent pointers are per-instance: row 0 points at the shared caller parent and
            // the remaining rows point into their own block, so those compare block-relative.
            var parent = index == 0
                ? row.Parent
                : row.Parent == 0
                    ? 0
                    : row.Parent - startValue;

            return $"{row.TokenType} parent={parent} "
                + $"opRef={row.OperationReferenceType}:{row.OperationReferenceId} "
                + $"flags={row.Flags} size={row.SizeOrLength} locOrRows={row.NumberOfRows} "
                + $"source={row.SourceDocumentId}";
        }
    }

    [Fact]
    public void CreateObject_Should_StampExclusionAcrossChunkSplit_When_SpanningSegmentBeginsWithValueRow()
    {
        // arrange
        // The 4 selections produce a 10-row block that is steered so exactly 4 rows land
        // before the chunk edge. The spanning segment then begins with the value row of the
        // second selection (its PropertyName row closed the previous chunk), and the
        // conditional selection's property row lies past the split, so the per-document
        // exclusion stamp must cross the chunk boundary.
        var schema = CreateCompositeSchema();

        var plan = PlanOperation(
            schema,
            """
            query($flag: Boolean!) {
                productBySlug(slug: "1") {
                    id
                    name
                    c: name @include(if: $flag)
                    d: name
                }
            }
            """);

        // act
        var (includedJson, includedGeometry) =
            MaterializeSteeredProductResult(plan.Operation, ulong.MaxValue, 3);
        var (excludedJson, excludedGeometry) =
            MaterializeSteeredProductResult(plan.Operation, 0, 3);

        // assert
        // The document rewriter orders the conditional selection last, so its property row is
        // block row 4 of 6, in the spanning segment past the split.
        Assert.Equal(
            "start=chunk0 end=chunk1 splitRows=3 "
            + "conditionalPropertyRow=4 pastSplit=True namePath=productBySlug.name",
            includedGeometry);
        Assert.Equal(includedGeometry, excludedGeometry);
        Assert.Equal("""{"productBySlug":{"id":1,"name":"Abc","d":"Abc","c":"Abc"}}""", includedJson);
        Assert.Equal("""{"productBySlug":{"id":1,"name":"Abc","d":"Abc"}}""", excludedJson);
    }

    [Fact]
    public void CreateObject_Should_MaterializeBlockAcrossThreeChunks_When_SelectionSetOutgrowsEarlyChunks()
    {
        // arrange
        // 200 selections produce a 402-row block. Started in chunk 0, the block outgrows the
        // capacities of the first chunks, so the spanning apply must roll several chunk edges.
        // The conditional selection sits at the block tail, past the last split.
        const int fieldCount = 199;
        var fields = new StringBuilder();

        for (var i = 0; i < fieldCount; i++)
        {
            fields.AppendLine($"f{i}: name");
        }

        var schema = CreateCompositeSchema();

        var plan = PlanOperation(
            schema,
            $$"""
            query($flag: Boolean!) {
                productBySlug(slug: "1") {
                    {{fields}}
                    cond: name @include(if: $flag)
                }
            }
            """);
        var operation = plan.Operation;

        var document = new CompositeResultDocument(CommonTestExtensions.CreateArena(), operation, 0);
        var productBySlug = document.Data.GetProperty("productBySlug");
        var selectionSet = operation.GetSelectionSet(productBySlug.AssertSelection());

        var payload = """{"name":"Abc"}"""u8.ToArray();
        var source = SourceResultDocument.Parse(
            CommonTestExtensions.CreateArena(),
            payload,
            payload.Length);

        // act
        var blockStart = document._metaDb.NextCursor;
        productBySlug.SetObjectValue(selectionSet);
        var blockEnd = document._metaDb.NextCursor - 1;

        for (var i = 0; i < fieldCount; i++)
        {
            productBySlug.GetProperty("f" + i).SetLeafValue(source.Root.GetProperty("name"));
        }

        productBySlug.GetProperty("cond").SetLeafValue(source.Root.GetProperty("name"));

        // assert
        using var buffer = new PooledArrayWriter();
        var writer = new JsonWriter(
            buffer,
            new JsonWriterOptions { Indented = false, SkipValidation = true });
        document.WriteDataTo(writer);

        var expected = new StringBuilder("{\"productBySlug\":{");

        for (var i = 0; i < fieldCount; i++)
        {
            if (i > 0)
            {
                expected.Append(',');
            }

            expected.Append($"\"f{i}\":\"Abc\"");
        }

        expected.Append("}}");

        var conditionalIndex = selectionSet.Selections.Length - 1;
        var conditionalPropertyCursor = blockStart + (conditionalIndex + 1);

        Assert.True(
            blockStart.Chunk == 0 && blockEnd.Chunk >= 2,
            $"A block of {selectionSet.Selections.Length + 2} rows starting at row index "
            + $"{blockStart.Index} must reach chunk 2: the first two chunks hold only "
            + $"{CompositeResultDocument.Cursor.RowsPerChunkFor(0)} and "
            + $"{CompositeResultDocument.Cursor.RowsPerChunkFor(1)} rows.");
        Assert.True(
            selectionSet.Selections[conditionalIndex].IsConditional
                && conditionalPropertyCursor.Chunk == blockEnd.Chunk,
            "The conditional selection's property row must sit in the block's last chunk "
            + $"but points at {conditionalPropertyCursor} while the block ends at {blockEnd}.");
        Assert.Equal(expected.ToString(), Encoding.UTF8.GetString(buffer.WrittenSpan));
        Assert.Equal(
            "productBySlug.f198",
            productBySlug.GetProperty("f198").Path.ToString());
    }

    private static (string Json, string Geometry) MaterializeSteeredProductResult(
        Operation operation,
        ulong includeFlags,
        int splitRows)
    {
        var document = new CompositeResultDocument(
            CommonTestExtensions.CreateArena(),
            operation,
            includeFlags);
        var productBySlug = document.Data.GetProperty("productBySlug");
        var selectionSet = operation.GetSelectionSet(productBySlug.AssertSelection());
        ref var metaDb = ref document._metaDb;

        // Steer the frontier so exactly splitRows rows of the object block land in the first
        // chunk; the spanning segment in the next chunk then begins with block row splitRows.
        while (metaDb.NextCursor.Index < CompositeResultDocument.Cursor.RowsPerChunkFor(0) - splitRows)
        {
            metaDb.AppendNull(parentRow: 0);
        }

        var blockStart = metaDb.NextCursor;
        productBySlug.SetObjectValue(selectionSet);
        var blockEnd = metaDb.NextCursor - 1;

        var conditionalPropertyRow = -1;

        for (var i = 0; i < selectionSet.Selections.Length; i++)
        {
            if (selectionSet.Selections[i].IsConditional)
            {
                conditionalPropertyRow = i + 1;
            }
        }

        var payload = """{"id":1,"name":"Abc"}"""u8.ToArray();
        var source = SourceResultDocument.Parse(
            CommonTestExtensions.CreateArena(),
            payload,
            payload.Length);
        productBySlug.GetProperty("id").SetLeafValue(source.Root.GetProperty("id"));
        productBySlug.GetProperty("name").SetLeafValue(source.Root.GetProperty("name"));
        productBySlug.GetProperty("c").SetLeafValue(source.Root.GetProperty("name"));
        productBySlug.GetProperty("d").SetLeafValue(source.Root.GetProperty("name"));

        using var buffer = new PooledArrayWriter();
        var writer = new JsonWriter(
            buffer,
            new JsonWriterOptions { Indented = false, SkipValidation = true });
        document.WriteDataTo(writer);

        var actualSplitRows =
            CompositeResultDocument.Cursor.RowsPerChunkFor(0) - blockStart.Index;
        var geometry =
            $"start=chunk{blockStart.Chunk} end=chunk{blockEnd.Chunk} "
            + $"splitRows={actualSplitRows} "
            + $"conditionalPropertyRow={conditionalPropertyRow} "
            + $"pastSplit={conditionalPropertyRow >= actualSplitRows} "
            + $"namePath={productBySlug.GetProperty("name").Path}";

        return (Encoding.UTF8.GetString(buffer.WrittenSpan), geometry);
    }

    private static string MaterializeProductResult(
        Operation operation,
        ulong includeFlags,
        ulong deferFlags)
    {
        var document = new CompositeResultDocument(
            CommonTestExtensions.CreateArena(),
            operation,
            includeFlags,
            deferFlags);

        var productBySlug = document.Data.GetProperty("productBySlug");
        productBySlug.SetObjectValue(operation.GetSelectionSet(productBySlug.AssertSelection()));

        var payload = """{"id":1,"name":"Abc"}"""u8.ToArray();
        var source = SourceResultDocument.Parse(
            CommonTestExtensions.CreateArena(),
            payload,
            payload.Length);
        productBySlug.GetProperty("id").SetLeafValue(source.Root.GetProperty("id"));
        productBySlug.GetProperty("name").SetLeafValue(source.Root.GetProperty("name"));

        using var buffer = new PooledArrayWriter();
        var writer = new JsonWriter(
            buffer,
            new JsonWriterOptions { Indented = false, SkipValidation = true });
        document.WriteDataTo(writer);

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    // The node count, then the first, the second to last and the last node of the written result.
    private static string[] SampleUsersNodes(PooledArrayWriter buffer)
    {
        using var json = JsonDocument.Parse(buffer.WrittenSpan.ToArray());
        var nodes = json.RootElement.GetProperty("users").GetProperty("nodes");
        var length = nodes.GetArrayLength();

        return
        [
            length.ToString(),
            nodes[0].GetRawText(),
            nodes[length - 2].GetRawText(),
            nodes[length - 1].GetRawText()
        ];
    }

    private static CompositeResultDocument CreateUsersResultWithSourceDocumentPerNode(
        int count,
        Func<int, string> createName)
        => CreateUsersResultWithSourcePayloadPerNode(count, i => $$"""{"name":"{{createName(i)}}"}""");

    private static CompositeResultDocument CreateUsersResultWithSourcePayloadPerNode(
        int count,
        Func<int, string> createPayload)
    {
        var plan = PlanOperation(
            ComposeShoppingSchema(),
            """
            {
                users {
                    nodes {
                        name
                    }
                }
            }
            """);

        // one arena backs every document, the same as within a single request
        var arena = CommonTestExtensions.CreateArena();
        var document = new CompositeResultDocument(arena, plan.Operation, 0);
        var operation = document.Data.Operation;

        var users = document.Data.GetProperty("users");
        users.SetObjectValue(operation.GetSelectionSet(users.AssertSelection()));

        var nodes = users.GetProperty("nodes");
        var nodesSelectionSet = operation.GetSelectionSet(nodes.AssertSelection());
        nodes.SetArrayValue(count);

        var index = 0;

        foreach (var element in nodes.EnumerateArray())
        {
            var payload = Encoding.UTF8.GetBytes(createPayload(index++));
            var source = SourceResultDocument.Parse(arena, payload, payload.Length);
            element.SetObjectValue(nodesSelectionSet);
            element.GetProperty("name").SetLeafValue(source.Root.GetProperty("name"));
        }

        return document;
    }

    [Fact]
    public async Task Write_Document_To_PipeWriter()
    {
        // arrange
        var schema = ComposeShoppingSchema();

        var plan = PlanOperation(
            schema,
            """
            {
                users {
                    nodes {
                        name
                    }
                }
            }
            """);

        var compositeResult = new CompositeResultDocument(CommonTestExtensions.CreateArena(), plan.Operation, 0);
        var operation = compositeResult.Data.Operation;

        var users = compositeResult.Data.GetProperty("users");
        var usersSelection = users.AssertSelection();
        var usersSelectionSet = operation.GetSelectionSet(usersSelection);
        users.SetObjectValue(usersSelectionSet);

        var nodes = users.GetProperty("nodes");
        var nodesSelection = nodes.AssertSelection();
        var nodesSelectionSet = operation.GetSelectionSet(nodesSelection);
        nodes.SetArrayValue(3);

        var result =
            """
                {
                  "name1": "Abc",
                  "name2": "Def",
                  "name3": "Ghi"
                }
                """u8.ToArray();

        var sourceResult = SourceResultDocument.Parse(CommonTestExtensions.CreateArena(), result, result.Length);
        var i = 0;

        foreach (var element in nodes.EnumerateArray())
        {
            element.SetObjectValue(nodesSelectionSet);
            var name = element.GetProperty("name");
            name.SetLeafValue(sourceResult.Root.GetProperty("name" + ++i));
        }

        // act
        await using var memoryStream = new MemoryStream();
        var writer = PipeWriter.Create(memoryStream);
        var operationResultData = new OperationResultData(
            compositeResult,
            compositeResult.Data.IsNullOrInvalidated,
            compositeResult,
            compositeResult);
        var operationResult = new OperationResult(
            operationResultData);

        new JsonResultFormatter(indented: true).Format(operationResult, writer);

        await writer.FlushAsync(TestContext.Current.CancellationToken);
        await writer.CompleteAsync();

        // assert
        var json = Encoding.UTF8.GetString(memoryStream.ToArray());
        json.MatchSnapshot();
    }

    [Fact]
    public void CreateCompactPath_Should_AllocatePath_When_PathPoolWasDetached()
    {
        // arrange
        var schema = CreateCompositeSchema();

        var plan = PlanOperation(
            schema,
            """
            {
                productBySlug(slug: "1") {
                    id
                }
            }
            """);

        using var pool = new PathSegmentLocalPool(capacity: 64);
        var compositeResult = new CompositeResultDocument(CommonTestExtensions.CreateArena(), plan.Operation, 0, pathPool: pool);
        var productBySlug = compositeResult.Data.GetProperty("productBySlug");
        var pooledPath = productBySlug.CompactPath;
        var freeBeforeDetach = pool.FreeCount;
        compositeResult.DetachPathPool();

        // act
        var allocatedPath = productBySlug.CompactPath;

        // assert
        Assert.Equal(31, freeBeforeDetach);
        Assert.Equal(31, pool.FreeCount);
        // an allocated path is exact sized, a pooled one has the segment array size
        Assert.Equal(2, allocatedPath.UnsafeGetBackingArray()!.Length);
        Assert.NotSame(pooledPath.UnsafeGetBackingArray(), allocatedPath.UnsafeGetBackingArray());
        Assert.Equal(pooledPath, allocatedPath);
    }

    /// <summary>
    /// Creates a document whose completed <c>first</c> object was upgraded to the selection set of
    /// <c>second</c>, which selects <paramref name="dimensionFields"/> of the dimension.
    /// </summary>
    private static CompositeResultDocument CreateUpgradedDocument(string dimensionFields)
    {
        var document = CreateCompletedDocument(dimensionFields);
        UpgradeFirst(document);
        return document;
    }

    private static void UpgradeFirst(CompositeResultDocument document)
    {
        var second = document.Data.GetProperty("second").AssertSelection();
        document.UpgradeObject(
            document.Data.GetProperty("first"),
            document.Data.Operation.GetSelectionSet(second));
    }

    /// <summary>
    /// Creates a document whose <c>first</c> object is completed and whose <c>second</c> object,
    /// which selects <paramref name="dimensionFields"/> of the dimension, is undefined.
    /// </summary>
    private static CompositeResultDocument CreateCompletedDocument(string dimensionFields)
    {
        var schema = ComposeSchema(
            """
            type Query {
              product: Product
            }

            type Product {
              dimension: Dimension
              reviews: [Review!]
            }

            type Dimension {
              width: Int
              height: Int
            }

            type Review {
              body: String
            }
            """);
        var plan = PlanOperation(
            schema,
            $$"""
            {
              first: product { dimension { width } reviews { body } }
              second: product { dimension { {{dimensionFields}} } reviews { body } }
            }
            """);
        var operation = plan.Operation;
        var document = new CompositeResultDocument(
            CommonTestExtensions.CreateArena(),
            operation,
            includeFlags: 0);
        var payload = """{"width":3,"body":"Great"}"""u8.ToArray();
        var source = SourceResultDocument.Parse(
            CommonTestExtensions.CreateArena(),
            payload,
            payload.Length);

        var first = document.Data.GetProperty("first");
        first.SetObjectValue(operation.GetSelectionSet(first.AssertSelection()));

        var dimension = first.GetProperty("dimension");
        dimension.SetObjectValue(operation.GetSelectionSet(dimension.AssertSelection()));
        dimension.GetProperty("width").SetLeafValue(source.Root.GetProperty("width"));

        var reviews = first.GetProperty("reviews");
        reviews.SetArrayValue(1);
        reviews[0].SetObjectValue(operation.GetSelectionSet(reviews.AssertSelection()));
        reviews[0].GetProperty("body").SetLeafValue(source.Root.GetProperty("body"));

        return document;
    }

    /// <summary>
    /// Lets <paramref name="detail"/>, which has the leaf values of
    /// <paramref name="canonical"/>, share the formatted JSON of that object.
    /// </summary>
    private static void ShareFormattedJson(
        CompositeResultDocument document,
        CompositeResultElement canonical,
        CompositeResultElement detail)
    {
        var rows = document.CreateRowReader();
        var canonicalRows = document.CreateRowReader();

        Assert.True(
            document.TryShareLeafEntity(
                ref rows,
                ref canonicalRows,
                referenceSlot: detail.Cursor,
                expectedTarget: document.GetStartCursor(detail.Cursor),
                canonicalStart: document.GetStartCursor(canonical.Cursor),
                otherLeafRowOffsets: [1, 2]));
    }

    private static string WriteData(CompositeResultDocument document, bool indented)
    {
        using var buffer = new PooledArrayWriter();
        document.WriteDataTo(new JsonWriter(buffer, new JsonWriterOptions { Indented = indented }));
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }
}
