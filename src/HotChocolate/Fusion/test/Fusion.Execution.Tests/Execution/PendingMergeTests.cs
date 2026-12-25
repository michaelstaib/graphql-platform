using System.Buffers;
using System.Collections.Immutable;
using System.Text;
using HotChocolate.Buffers;
using HotChocolate.Execution;
using HotChocolate.Execution.Errors;
using HotChocolate.Fusion.Diagnostics;
using HotChocolate.Fusion.Execution.Clients;
using HotChocolate.Fusion.Execution.Clients.AliasBatching;
using HotChocolate.Fusion.Execution.Nodes;
using HotChocolate.Fusion.Execution.Results;
using HotChocolate.Fusion.Text.Json;
using HotChocolate.Fusion.Types;
using HotChocolate.Language;

namespace HotChocolate.Fusion.Execution;

public sealed class PendingMergeTests : SourceSchemaClientTestBase
{
    private const string NullableTags =
        """
        type Query {
          foos: [Foo]
        }

        type Foo {
          id: ID!
          tags: [String]
        }
        """;

    private static readonly byte[] s_answer =
        """{"data":{"_entities":[{"field":"value"}]}}"""u8.ToArray();

    private static readonly FusionSchemaDefinition s_schema =
        ComposeSchema("type Query { field: String }");

    private static readonly OperationPlan s_plan = PlanOperation(s_schema, "{ field }");

    private static readonly SelectionPath s_foo = SelectionPath.Root.AppendField("foo");

    [Fact]
    public void Reset_Should_DisposeDocumentAndKeepPathRented_When_DocumentMergeIsQueued()
    {
        // arrange
        using var resultArena = new MemoryArena();
        using var sourceArena = new MemoryArena();
        using var store = new FetchResultStore();
        store.Initialize(
            resultArena,
            s_schema,
            DefaultErrorHandler.Default,
            s_plan.Operation,
            ErrorHandlingMode.Propagate,
            includeFlags: default,
            deferFlags: default,
            pathSegmentLocalPoolCapacity: 16);

        var segments = store.PathPool.Rent();
        segments[0] = 1;
        segments[1] = 7;
        var document = SourceResultDocument.Parse(sourceArena, s_answer, s_answer.Length);
        var state = new ExecutionState();
        state.EnqueueMergeBeforeCompletion(
            CreateRepresentationDocumentMerge(new CompactPath(segments), document));

        // act
        state.Reset();
        var rentedAfterReset = store.PathPool.OwnedCount - store.PathPool.FreeCount;
        store.Clean(maxCollectTargetRetainLength: 256, maxDictionaryRetainCapacity: 256);

        // assert
        Assert.Throws<ObjectDisposedException>(() => document.Root.GetProperty("data"));
        Assert.Equal(1, rentedAfterReset);
        Assert.Equal(store.PathPool.OwnedCount, store.PathPool.FreeCount);
    }

    [Fact]
    public void DrainPendingMerges_Should_DisposeRemainingMerges_When_ExceptionLeavesTheDrain()
    {
        // arrange
        // Without a context the first merge fails, and so does the report of its failure. That
        // cancels the execution, and the callback makes the cancellation throw.
        using var arena = new MemoryArena();
        using var cts = new CancellationTokenSource();
        using var registration = cts.Token.Register(
            static () => throw new InvalidOperationException("callback failed"));
        using var applied = SourceResultDocument.Parse(arena, s_answer, s_answer.Length);
        var remaining = SourceResultDocument.Parse(arena, s_answer, s_answer.Length);
        var path = new CompactPath([1, 7]);
        var state = new ExecutionState();
        state.Initialize(collectTelemetry: false, cts);
        state.EnqueueMergeBeforeCompletion(CreateRepresentationDocumentMerge(path, applied));
        state.EnqueueMergeBeforeCompletion(CreateRepresentationDocumentMerge(path, remaining));

        // act
        void Drain() => state.DrainPendingMerges(context: null!);

        // assert
        Assert.Throws<AggregateException>(Drain);
        Assert.Throws<ObjectDisposedException>(() => remaining.Root.GetProperty("data"));
        Assert.False(state.TryDequeuePendingMerge(out _));
    }

    [Fact]
    public void VariableValueSets_Should_HoldEntityPaths_When_MergeHoldsRepresentationDocument()
    {
        // arrange
        using var arena = new MemoryArena();
        using var document = SourceResultDocument.Parse(arena, s_answer, s_answer.Length);
        var path = new CompactPath([1, 7]);
        var merge = CreateRepresentationDocumentMerge(path, document);

        // act
        var variableValueSets = merge.VariableValueSets;

        // assert
        Assert.Equal(path, Assert.Single(variableValueSets).Path);
    }

    [Fact]
    public async Task DrainPendingMerges_Should_ReturnPaths_When_ExceptionLeavesAPartlyAppliedMerge()
    {
        // arrange
        // The first path of the variables does not exist, so the report of the failure fails too.
        // That cancels the execution, and the callback makes the cancellation throw.
        using var arena = new MemoryArena();
        await using var fixture = await SourceSchemaClientTestFixture.CreateAsync(
            sourceSchema: NullableTags,
            operationText: "{ foos { id tags } }");
        using var cts = new CancellationTokenSource();
        await using var registration = cts.Token.Register(
            static () => throw new InvalidOperationException("callback failed"));
        var context = fixture.CreateContext();
        var paths = AddFoos(context, fixture.RootNode, arena, count: 2);
        var document = ParseAnswers(arena, ["""{"tags":{}}""", """{"tags":["b"]}"""]);
        var state = new ExecutionState();
        state.Initialize(collectTelemetry: false, cts);
        state.EnqueueMergeBeforeCompletion(
            PendingMerge.SharedDocumentBatch(
                CreateBatchNode(),
                "a",
                s_foo,
                CreateTagsSelectionSet(),
                CreateVariables([new CompactPath([1, ~0]), paths[1]]),
                document,
                CreateItems(paths, document),
                count: 2));

        // act
        void Drain() => state.DrainPendingMerges(context);

        // assert
        Assert.Throws<AggregateException>(Drain);
        var pathPool = context.GetResultStoreForChildDefer().PathPool;
        Assert.Equal(pathPool.OwnedCount, pathPool.FreeCount);
    }

    [Theory]
    [InlineData("[\"a\"]", "[\"b\"]")]
    [InlineData("{}", "[\"b\"]")]
    [InlineData("[\"a\"]", "{}")]
    public async Task ApplyMerge_Should_ReturnPathsOnce_When_ItemsAreMergedOrFail(
        string firstTags,
        string secondTags)
    {
        // arrange
        using var arena = new MemoryArena();
        await using var fixture = await SourceSchemaClientTestFixture.CreateAsync(
            sourceSchema: NullableTags,
            operationText: "{ foos { id tags } }");
        var context = fixture.CreateContext();
        var paths = AddFoos(context, fixture.RootNode, arena, count: 2);
        var document = ParseAnswers(
            arena,
            [$$"""{"tags":{{firstTags}}}""", $$"""{"tags":{{secondTags}}}"""]);
        var merge = PendingMerge.SharedDocumentBatch(
            CreateBatchNode(),
            "a",
            s_foo,
            CreateTagsSelectionSet(),
            CreateVariables(paths),
            document,
            CreateItems(paths, document),
            count: 2);

        // the pool takes a path a second time only while another one is rented
        var pathPool = context.GetResultStoreForChildDefer().PathPool;
        var otherPath = pathPool.Rent();

        // act
        context.ExecutionState.ApplyMerge(context, in merge);

        // assert
        Assert.Equal(pathPool.OwnedCount - 1, pathPool.FreeCount);

        pathPool.Return(otherPath);
    }

    [Theory]
    [InlineData("""{"__typename":"Foo","tags":{}}""")]
    [InlineData("""{"__typename":"\uD800","tags":["a"]}""")]
    public async Task ApplyMerge_Should_RegisterOwnerOncePerRun_When_FirstItemOfRunFails(
        string failingAnswer)
    {
        // arrange
        using var arena = new MemoryArena();
        await using var fixture = await SourceSchemaClientTestFixture.CreateAsync(
            sourceSchema: NullableTags,
            operationText: "{ foos { id tags } }");
        var context = fixture.CreateContext();
        var store = context.GetResultStoreForChildDefer();
        var paths = AddFoos(context, fixture.RootNode, arena, count: 4);
        var document = ParseAnswers(
            arena,
            [failingAnswer, """{"__typename":"Foo","tags":["b"]}"""]);
        var owner = new SourceResultDocumentOwner(document, references: 2);
        var firstRun = CreateRun(paths[..2]);
        var secondRun = CreateRun(paths[2..]);

        // act
        context.ExecutionState.ApplyMerge(context, in firstRun);
        var ownersAfterFirstRun = CountOwners();
        context.ExecutionState.ApplyMerge(context, in secondRun);
        var ownersAfterSecondRun = CountOwners();

        // assert
        Assert.Equal(1, ownersAfterFirstRun);
        Assert.Equal(2, ownersAfterSecondRun);
        var foos = store.Result.Data.GetProperty("foos");
        Assert.Equal("b", foos[1].GetProperty("tags")[0].GetString());
        Assert.Equal("b", foos[3].GetProperty("tags")[0].GetString());

        PendingMerge CreateRun(CompactPath[] runPaths)
            => PendingMerge.SharedDocumentBatch(
                CreateBatchNode(),
                "a",
                s_foo.AppendFragment("Foo"),
                CreateTagsSelectionSet(),
                CreateVariables(runPaths),
                owner,
                CreateItems(runPaths, document),
                count: 2);

        int CountOwners() => store.MemoryOwners.Count(o => ReferenceEquals(o, owner));
    }

    [Fact]
    public async Task AddPartialResultsNoErrors_Should_ReturnPaths_When_EveryItemIsMerged()
    {
        // arrange
        using var arena = new MemoryArena();
        await using var fixture = await SourceSchemaClientTestFixture.CreateAsync(
            sourceSchema: NullableTags,
            operationText: "{ foos { id tags } }");
        var context = fixture.CreateContext();
        var store = context.GetResultStoreForChildDefer();
        var paths = AddFoos(context, fixture.RootNode, arena, count: 2);
        var document = ParseAnswers(arena, ["""{"tags":["a"]}""", """{"tags":["b"]}"""]);
        var items = CreateItems(paths, document);
        var rentedPaths = store.PathPool.OwnedCount - store.PathPool.FreeCount;
        var next = 0;

        // act
        store.AddPartialResultsNoErrors(
            s_foo,
            document,
            document,
            items.AsSpan(0, 2),
            CreateTagsSelectionSet(),
            ref next);

        // assert
        Assert.Equal(2, rentedPaths);
        Assert.Equal(store.PathPool.OwnedCount, store.PathPool.FreeCount);

        ArrayPool<AliasBatchMergeItem>.Shared.Return(items, clearArray: true);
    }

    [Fact]
    public async Task ApplyMerge_Should_MergeNextItem_When_ItemOfBatchFails()
    {
        // arrange
        string[] answers = ["""{"tags":{}}""", """{"tags":["b"]}"""];

        // act
        var result = await ApplyMergeAsync(NullableTags, answers, s_foo);

        // assert
        result.MatchInlineSnapshot(
            """
            {
              "errors": [
                {
                  "message": "Unexpected Execution Error",
                  "path": [
                    "foos",
                    0,
                    "tags"
                  ]
                },
                {
                  "message": "Unexpected Execution Error",
                  "path": [
                    "foos",
                    1,
                    "tags"
                  ]
                }
              ],
              "data": {
                "foos": [
                  {
                    "id": "1",
                    "tags": null
                  },
                  {
                    "id": "2",
                    "tags": [
                      "b"
                    ]
                  }
                ]
              }
            }
            """);
    }

    [Fact]
    public async Task ApplyMerge_Should_ReportEveryFailure_When_TwoItemsOfBatchFail()
    {
        // arrange
        string[] answers = ["""{"tags":{}}""", """{"tags":{}}""", """{"tags":["c"]}"""];

        // act
        var result = await ApplyMergeAsync(NullableTags, answers, s_foo);

        // assert
        result.MatchInlineSnapshot(
            """
            {
              "errors": [
                {
                  "message": "Unexpected Execution Error",
                  "path": [
                    "foos",
                    0,
                    "tags"
                  ]
                },
                {
                  "message": "Unexpected Execution Error",
                  "path": [
                    "foos",
                    0,
                    "tags"
                  ]
                },
                {
                  "message": "Unexpected Execution Error",
                  "path": [
                    "foos",
                    1,
                    "tags"
                  ]
                },
                {
                  "message": "Unexpected Execution Error",
                  "path": [
                    "foos",
                    1,
                    "tags"
                  ]
                },
                {
                  "message": "Unexpected Execution Error",
                  "path": [
                    "foos",
                    2,
                    "tags"
                  ]
                },
                {
                  "message": "Unexpected Execution Error",
                  "path": [
                    "foos",
                    2,
                    "tags"
                  ]
                }
              ],
              "data": {
                "foos": [
                  {
                    "id": "1",
                    "tags": null
                  },
                  {
                    "id": "2",
                    "tags": null
                  },
                  {
                    "id": "3",
                    "tags": [
                      "c"
                    ]
                  }
                ]
              }
            }
            """);
    }

    [Fact]
    public async Task ApplyMerge_Should_ReportFailuresAtTheirPaths_When_ItemBetweenThemCreatesAPath()
    {
        // arrange
        const string sourceSchema =
            """
            type Query {
              foos: [Foo]
            }

            type Foo {
              id: ID!
              tags: [String!]
            }
            """;
        string[] answers = ["""{"tags":{}}""", """{"tags":[null]}""", """{"tags":{}}"""];

        // act
        var result = await ApplyMergeAsync(sourceSchema, answers, s_foo);

        // assert
        result.MatchInlineSnapshot(
            """
            {
              "errors": [
                {
                  "message": "Unexpected Execution Error",
                  "path": [
                    "foos",
                    0,
                    "tags"
                  ]
                },
                {
                  "message": "Unexpected Execution Error",
                  "path": [
                    "foos",
                    0,
                    "tags"
                  ]
                },
                {
                  "message": "Unexpected Execution Error",
                  "path": [
                    "foos",
                    1,
                    "tags"
                  ]
                },
                {
                  "message": "Unexpected Execution Error",
                  "path": [
                    "foos",
                    1,
                    "tags"
                  ]
                },
                {
                  "message": "Cannot return null for non-nullable field.",
                  "path": [
                    "foos",
                    1,
                    "tags",
                    0
                  ],
                  "extensions": {
                    "code": "HC0018"
                  }
                },
                {
                  "message": "Unexpected Execution Error",
                  "path": [
                    "foos",
                    2,
                    "tags"
                  ]
                },
                {
                  "message": "Unexpected Execution Error",
                  "path": [
                    "foos",
                    2,
                    "tags"
                  ]
                }
              ],
              "data": {
                "foos": [
                  {
                    "id": "1",
                    "tags": null
                  },
                  {
                    "id": "2",
                    "tags": null
                  },
                  {
                    "id": "3",
                    "tags": null
                  }
                ]
              }
            }
            """);
    }

    [Fact]
    public async Task ApplyMerge_Should_ReportFailure_When_NextItemOfBatchSetsRootToNull()
    {
        // arrange
        // The merge does not select the name, so the report of the first failure keeps the root.
        const string sourceSchema =
            """
            type Query {
              foos: [Foo!]!
            }

            type Foo {
              id: ID!
              tags: [String]
              name: String!
            }
            """;
        string[] answers = ["""{"tags":{}}""", """{"tags":["b"],"name":null}"""];

        // act
        var result = await ApplyMergeAsync(
            sourceSchema,
            answers,
            s_foo,
            operationText: "{ foos { id tags name } }");

        // assert
        result.MatchInlineSnapshot(
            """
            {
              "errors": [
                {
                  "message": "Unexpected Execution Error",
                  "path": [
                    "foos",
                    0,
                    "tags"
                  ]
                },
                {
                  "message": "Cannot return null for non-nullable field.",
                  "path": [
                    "foos",
                    1,
                    "name"
                  ],
                  "extensions": {
                    "code": "HC0018"
                  }
                },
                {
                  "message": "Unexpected Execution Error",
                  "path": [
                    "foos",
                    1,
                    "tags"
                  ]
                }
              ],
              "data": null
            }
            """);
    }

    [Fact]
    public async Task ApplyMerge_Should_RaiseStoreError_When_TypeNameBehindNullAtRootIsMalformed()
    {
        // arrange
        const string sourceSchema =
            """
            type Query {
              foos: [Foo!]!
            }

            type Foo {
              id: ID!
              tags: [String]!
            }
            """;
        string[] answers =
        [
            """{"__typename":"Foo","tags":null}""",
            """{"__typename":"\uD800","tags":["b"]}"""
        ];
        var listener = new StoreErrorListener();

        // act
        var result = await ApplyMergeAsync(
            sourceSchema,
            answers,
            s_foo.AppendFragment("Foo"),
            listener: listener);

        // assert
        Assert.IsType<InvalidOperationException>(Assert.Single(listener.Errors));
        result.MatchInlineSnapshot(
            """
            {
              "errors": [
                {
                  "message": "Cannot return null for non-nullable field.",
                  "path": [
                    "foos",
                    0,
                    "tags"
                  ],
                  "extensions": {
                    "code": "HC0018"
                  }
                }
              ],
              "data": null
            }
            """);
    }

    [Fact]
    public async Task ApplyMerge_Should_MergeNextItem_When_TypeNameOfItemIsMalformed()
    {
        // arrange
        string[] answers =
        [
            """{"__typename":"\uD800","tags":["a"]}""",
            """{"__typename":"Foo","tags":["b"]}"""
        ];

        // act
        var result = await ApplyMergeAsync(NullableTags, answers, s_foo.AppendFragment("Foo"));

        // assert
        result.MatchInlineSnapshot(
            """
            {
              "errors": [
                {
                  "message": "Unexpected Execution Error",
                  "path": [
                    "foos",
                    0,
                    "tags"
                  ]
                },
                {
                  "message": "Unexpected Execution Error",
                  "path": [
                    "foos",
                    1,
                    "tags"
                  ]
                }
              ],
              "data": {
                "foos": [
                  {
                    "id": "1",
                    "tags": null
                  },
                  {
                    "id": "2",
                    "tags": [
                      "b"
                    ]
                  }
                ]
              }
            }
            """);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ApplyMerge_Should_StopAtFirstFailure_When_NodeIsStandalone(bool hasCallback)
    {
        // arrange
        string[] answers = ["""{"tags":{}}""", """{"tags":["b"]}"""];

        // act
        var result = await ApplyMergeAsync(
            NullableTags,
            answers,
            s_foo,
            isStandalone: true,
            hasCallback);

        // assert
        result.MatchInlineSnapshot(
            """
            {
              "errors": [
                {
                  "message": "Unexpected Execution Error",
                  "path": [
                    "foos",
                    0,
                    "tags"
                  ]
                },
                {
                  "message": "Unexpected Execution Error",
                  "path": [
                    "foos",
                    1,
                    "tags"
                  ]
                }
              ],
              "data": {
                "foos": [
                  {
                    "id": "1",
                    "tags": null
                  },
                  {
                    "id": "2",
                    "tags": null
                  }
                ]
              }
            }
            """);
    }

    /// <summary>
    /// Merges one of the <paramref name="answers"/> into every element of <c>foos</c>, as the
    /// items of one request, and returns the result that a client gets. The merge holds a result
    /// per item, as a result callback requires, when <paramref name="hasCallback"/> is set.
    /// </summary>
    private static async Task<string> ApplyMergeAsync(
        string sourceSchema,
        string[] answers,
        SelectionPath source,
        bool isStandalone = false,
        bool hasCallback = false,
        string operationText = "{ foos { id tags } }",
        FusionExecutionDiagnosticEventListener? listener = null)
    {
        using var arena = new MemoryArena();
        await using var fixture = await SourceSchemaClientTestFixture.CreateAsync(
            sourceSchema: sourceSchema,
            operationText: operationText,
            listener: listener);
        var context = fixture.CreateContext(requestIndex: -1);
        var paths = AddFoos(context, fixture.RootNode, arena, answers.Length);
        var document = ParseAnswers(arena, answers);
        var node = isStandalone ? fixture.RootNode : CreateBatchNode();
        var variables = CreateVariables(paths);
        var merge = hasCallback
            ? PendingMerge.Multiple(
                node,
                "a",
                source,
                CreateTagsSelectionSet(),
                variables,
                CreateResults(paths, document),
                answers.Length,
                containsErrors: false)
            : PendingMerge.SharedDocumentBatch(
                node,
                "a",
                source,
                CreateTagsSelectionSet(),
                variables,
                document,
                CreateItems(paths, document),
                answers.Length);

        context.ExecutionState.ApplyMerge(context, in merge);

        await using var result = context.Complete();
        return result.ToJson();
    }

    /// <summary>
    /// Adds <paramref name="count"/> elements to the list <c>foos</c> and returns their paths.
    /// </summary>
    private static CompactPath[] AddFoos(
        OperationPlanContext context,
        ExecutionNode rootNode,
        MemoryArena arena,
        int count)
    {
        var node = Assert.IsType<OperationExecutionNode>(rootNode);
        var store = context.GetResultStoreForChildDefer();
        var ids = Enumerable.Range(1, count).Select(id => $$"""{"id":"{{id}}"}""");
        var document = Parse(arena, $$$"""{"data":{"foos":[{{{string.Join(",", ids)}}}]}}""");

        store.AddPartialResults(
            SelectionPath.Root,
            [new SourceSchemaResult(CompactPath.Root, document)],
            node.ResultSelectionSet,
            containsErrors: false);

        var foos = store.Result.Data.GetProperty("foos");
        return Enumerable.Range(0, count).Select(i => foos[i].CompactPath).ToArray();
    }

    private static SourceResultDocument ParseAnswers(MemoryArena arena, string[] answers)
    {
        var fields = answers.Select((answer, i) => $"\"_{i}_foo\":{answer}");
        return Parse(arena, $$$"""{"data":{ {{{string.Join(",", fields)}}} }}""");
    }

    private static SourceResultDocument Parse(MemoryArena arena, string json)
    {
        var payload = Encoding.UTF8.GetBytes(json);
        return SourceResultDocument.Parse(arena, payload, payload.Length);
    }

    private static ImmutableArray<VariableValues> CreateVariables(CompactPath[] paths)
        => [.. paths.Select(path => new VariableValues(path, JsonSegment.Empty))];

    private static AliasBatchMergeItem[] CreateItems(
        CompactPath[] paths,
        SourceResultDocument document)
    {
        var data = document.Root.GetProperty("data");
        var items = ArrayPool<AliasBatchMergeItem>.Shared.Rent(paths.Length);

        for (var i = 0; i < paths.Length; i++)
        {
            items[i] = new AliasBatchMergeItem(paths[i], default, data.GetProperty($"_{i}_foo"));
        }

        return items;
    }

    private static SourceSchemaResult[] CreateResults(
        CompactPath[] paths,
        SourceResultDocument document)
    {
        var data = document.Root.GetProperty("data");
        var owner = new SourceResultDocumentOwner(document, paths.Length);
        var results = ArrayPool<SourceSchemaResult>.Shared.Rent(paths.Length);

        for (var i = 0; i < paths.Length; i++)
        {
            results[i] = new SourceSchemaResult(
                paths[i],
                document,
                owner,
                data.GetProperty($"_{i}_foo"));
        }

        return results;
    }

    private static OperationBatchExecutionNode CreateBatchNode()
    {
        var operationText = "query Test { foo { tags } }"u8.ToArray();
        var definition = new SingleOperationDefinition(
            2,
            new OperationSourceText(
                "Test",
                OperationType.Query,
                operationText,
                OperationSourceTextHash.Compute(operationText)),
            lookupTypeName: "Foo",
            "a",
            SelectionPath.Root.AppendField("foos"),
            s_foo,
            [],
            [],
            CreateTagsSelectionSet(),
            [],
            [],
            requiresFileUpload: false);

        return new OperationBatchExecutionNode(1, [definition]);
    }

    private static ResultSelectionSet CreateTagsSelectionSet()
        => ResultSelectionSet.Create(new SelectionSetNode([new FieldNode("tags")]));

    private static PendingMerge CreateRepresentationDocumentMerge(
        CompactPath path,
        SourceResultDocument document)
    {
        var node = Assert.IsType<OperationExecutionNode>(s_plan.RootNodes[0]);

        return PendingMerge.RepresentationDocument(
            node,
            "a",
            SelectionPath.Root.AppendField("_entities"),
            node.ResultSelectionSet,
            new RepresentationValue(JsonSegment.Empty, [new EntityResultPath(path, default)]),
            document);
    }

    private sealed class StoreErrorListener : FusionExecutionDiagnosticEventListener
    {
        public List<Exception> Errors { get; } = [];

        public override void SourceSchemaStoreError(
            OperationPlanContext context,
            ExecutionNode node,
            string schemaName,
            Exception error)
            => Errors.Add(error);
    }
}
