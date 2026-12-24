using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HotChocolate.Buffers;
using HotChocolate.Execution;
using HotChocolate.Execution.Errors;
using HotChocolate.Fusion.Execution.Clients;
using HotChocolate.Fusion.Execution.Nodes;
using HotChocolate.Fusion.Language;
using HotChocolate.Fusion.Policies;
using HotChocolate.Fusion.Text.Json;
using HotChocolate.Fusion.Types;
using HotChocolate.Language;

namespace HotChocolate.Fusion.Execution.Results;

/// <summary>
/// Covers when the plan analysis lets a lookup share its targets. The lookup with the id 3 takes
/// the <c>name</c> of the <c>foos</c> from the <c>bars</c>.
/// </summary>
public sealed class EntityReuseTargetSharingTests : FusionTestBase
{
    private const int LookupId = 3;

    private static readonly FusionSchemaDefinition s_schema = ComposeSchema(
        """
        # name: test
        type Query {
          foos: [Foo]
          bars: [Foo]
        }

        type Foo {
          key: String!
          code: Int
          flag: Boolean
          name: String
        }
        """);

    private static readonly SelectionPath s_foos = SelectionPath.Root.AppendField("foos");

    [Theory]
    [InlineData(
        "{ foos { flag } }",
        """{ "data": { "foos": [{ "flag": true }, { "flag": false }] } }""")]
    [InlineData(
        "{ foos { __typename } }",
        """
        {
          "data": {
            "foos": [
              { "__typename": "Foo", "flag": true },
              { "__typename": "Foo", "flag": false }
            ]
          }
        }
        """)]
    [InlineData(
        "{ __typename }",
        """
        {
          "data": {
            "__typename": "Query",
            "foos": [{ "flag": true }, { "flag": false }]
          }
        }
        """)]
    public void CreateVariableValueSets_Should_KeepValuesApart_When_OperationIsStillRunning(
        string runningSelectionSet,
        string runningResult)
    {
        // arrange
        var root = CreateFetch(1, "{ foos { key code flag } bars { key name } }");
        var running = CreateFetch(2, runningSelectionSet);
        var lookup = CreateLookup(LookupId, "name", root);
        var plan = CreatePlan(root, running, lookup);
        using var resultArena = new MemoryArena();
        using var sourceArena = new MemoryArena();
        using var store = CreateStore(plan, resultArena);
        AddResult(
            store,
            sourceArena,
            root,
            """
            {
              "data": {
                "foos": [
                  { "key": "a", "code": null, "flag": null },
                  { "key": "a", "code": null, "flag": null }
                ],
                "bars": [{ "key": "a", "name": "Alpha" }]
              }
            }
            """);

        // act
        var remaining = store.CreateVariableValueSets(
            [s_foos],
            [],
            lookup.Requirements,
            GetCandidates(plan),
            out var reusedCount);
        AddResult(store, sourceArena, running, runningResult);

        // assert
        Assert.Empty(remaining);
        Assert.Equal(1, reusedCount);
        Render(store).MatchInlineSnapshot(
            """
            {
              "foos": [
                {
                  "key": "a",
                  "code": null,
                  "flag": true,
                  "name": "Alpha"
                },
                {
                  "key": "a",
                  "code": null,
                  "flag": false,
                  "name": "Alpha"
                }
              ],
              "bars": [
                {
                  "key": "a",
                  "name": "Alpha"
                }
              ]
            }
            """);
    }

    [Fact]
    public void CreateVariableValueSets_Should_KeepPathAndParent_When_DuplicatesShareFormattedJson()
    {
        // arrange
        var root = CreateFetch(1, "{ foos { key code flag } bars { key name } }");
        var lookup = CreateLookup(LookupId, "name", root);
        var plan = CreatePlan(root, lookup);
        using var resultArena = new MemoryArena();
        using var sourceArena = new MemoryArena();
        using var store = CreateStore(plan, resultArena);
        AddResult(
            store,
            sourceArena,
            root,
            """
            {
              "data": {
                "foos": [
                  { "key": "a", "code": null, "flag": null },
                  { "key": "a", "code": null, "flag": null }
                ],
                "bars": [{ "key": "a", "name": "Alpha" }]
              }
            }
            """);

        // act
        store.CreateVariableValueSets(
            [s_foos],
            [],
            lookup.Requirements,
            GetCandidates(plan),
            out _);

        // assert
        var document = store.Result;
        var foos = document.Data.GetProperty("foos");
        var name = foos[1].GetProperty("name");
        Assert.Equal(
            document.GetStartCursor(foos[0].Cursor).Value,
            document._metaDb.Get(foos[1].Cursor).SizeOrLength);
        Assert.Equal("foos[1].name", name.Path.Print());
        Assert.Equal("foos[1]", name.Parent.Path.Print());
        Render(store).MatchInlineSnapshot(
            """
            {
              "foos": [
                {
                  "key": "a",
                  "code": null,
                  "flag": null,
                  "name": "Alpha"
                },
                {
                  "key": "a",
                  "code": null,
                  "flag": null,
                  "name": "Alpha"
                }
              ],
              "bars": [
                {
                  "key": "a",
                  "name": "Alpha"
                }
              ]
            }
            """);
    }

    [Theory]
    [InlineData(
        """{ "data": { "foos": [{ "flag": true }, {}] } }""",
        """
        {
          "foos": [
            {
              "key": "a",
              "code": null,
              "flag": true,
              "name": "Alpha"
            },
            {
              "key": "a",
              "code": null,
              "flag": null,
              "name": "Alpha"
            }
          ],
          "bars": [
            {
              "key": "a",
              "name": "Alpha"
            }
          ]
        }
        """)]
    [InlineData(
        """{ "data": { "foos": [{}, { "flag": true }] } }""",
        """
        {
          "foos": [
            {
              "key": "a",
              "code": null,
              "flag": null,
              "name": "Alpha"
            },
            {
              "key": "a",
              "code": null,
              "flag": true,
              "name": "Alpha"
            }
          ],
          "bars": [
            {
              "key": "a",
              "name": "Alpha"
            }
          ]
        }
        """)]
    public void AddPartialResults_Should_ChangeOnlyWrittenDuplicate_When_FormattedJsonIsShared(
        string runningResult,
        string expectedResult)
    {
        // arrange
        var root = CreateFetch(1, "{ foos { key code flag } bars { key name } }");
        var running = CreateFetch(2, "{ __typename }");
        var lookup = CreateLookup(LookupId, "name", root);
        var plan = CreatePlan(root, running, lookup);
        using var resultArena = new MemoryArena();
        using var sourceArena = new MemoryArena();
        using var store = CreateStore(plan, resultArena);
        AddResult(
            store,
            sourceArena,
            root,
            """
            {
              "data": {
                "foos": [
                  { "key": "a", "code": null, "flag": null },
                  { "key": "a", "code": null, "flag": null }
                ],
                "bars": [{ "key": "a", "name": "Alpha" }]
              }
            }
            """);
        store.CreateVariableValueSets(
            [s_foos],
            [],
            lookup.Requirements,
            GetCandidates(plan),
            out _);
        var document = store.Result;
        var foos = document.Data.GetProperty("foos");
        var firstStart = document.GetStartCursor(foos[0].Cursor).Value;
        var sharedStart = document._metaDb.Get(foos[1].Cursor).SizeOrLength;

        // act
        AddResult(store, sourceArena, running, runningResult);

        // assert
        Assert.Equal(firstStart, sharedStart);
        Render(store).MatchInlineSnapshot(expectedResult);
    }

    [Fact]
    public void CreateVariableValueSets_Should_NotShareFormattedJson_When_LeafIsUnset()
    {
        // arrange
        // The first answer misses the flag that its operation selects.
        var root = CreateFetch(1, "{ foos { key code flag } bars { key name } }");
        var running = CreateFetch(2, "{ __typename }");
        var lookup = CreateLookup(LookupId, "name", root);
        var plan = CreatePlan(root, running, lookup);
        using var resultArena = new MemoryArena();
        using var sourceArena = new MemoryArena();
        using var store = CreateStore(plan, resultArena);
        AddResult(
            store,
            sourceArena,
            root,
            """
            {
              "data": {
                "foos": [{ "key": "a", "code": null }, { "key": "a", "code": null }],
                "bars": [{ "key": "a", "name": "Alpha" }]
              }
            }
            """);

        // act
        store.CreateVariableValueSets(
            [s_foos],
            [],
            lookup.Requirements,
            GetCandidates(plan),
            out var reusedCount);
        AddResult(store, sourceArena, running, """{ "data": { "foos": [{}, { "flag": true }] } }""");

        // assert
        var document = store.Result;
        var secondFoo = document.Data.GetProperty("foos")[1];
        Assert.True(CanShareTargets(plan));
        Assert.Equal(1, reusedCount);
        Assert.Equal(0, document._metaDb.Get(secondFoo.Cursor).SizeOrLength);
        Render(store).MatchInlineSnapshot(
            """
            {
              "foos": [
                {
                  "key": "a",
                  "code": null,
                  "flag": null,
                  "name": "Alpha"
                },
                {
                  "key": "a",
                  "code": null,
                  "flag": true,
                  "name": "Alpha"
                }
              ],
              "bars": [
                {
                  "key": "a",
                  "name": "Alpha"
                }
              ]
            }
            """);
    }

    [Fact]
    public void AddPartialResults_Should_NullOnlySecondDuplicate_When_LateValueViolatesNonNull()
    {
        // arrange
        var root = CreateFetch(1, "{ foos { key code flag } bars { key name } }");
        var running = CreateFetch(2, "{ __typename }");
        var lookup = CreateLookup(LookupId, "name", root);
        var plan = CreatePlan(root, running, lookup);
        using var resultArena = new MemoryArena();
        using var sourceArena = new MemoryArena();
        using var store = CreateStore(plan, resultArena);
        AddResult(
            store,
            sourceArena,
            root,
            """
            {
              "data": {
                "foos": [
                  { "key": "a", "code": null, "flag": null },
                  { "key": "a", "code": null, "flag": null }
                ],
                "bars": [{ "key": "a", "name": "Alpha" }]
              }
            }
            """);
        store.CreateVariableValueSets(
            [s_foos],
            [],
            lookup.Requirements,
            GetCandidates(plan),
            out _);

        // act
        AddResult(store, sourceArena, running, """{ "data": { "foos": [{}, { "key": null }] } }""");

        // assert
        Assert.True(CanShareTargets(plan));
        var error = Assert.Single(store.Errors!);
        Assert.Equal("foos[1].key", error.Path!.Print());
        Render(store).MatchInlineSnapshot(
            """
            {
              "foos": [
                {
                  "key": "a",
                  "code": null,
                  "flag": null,
                  "name": "Alpha"
                },
                null
              ],
              "bars": [
                {
                  "key": "a",
                  "name": "Alpha"
                }
              ]
            }
            """);
    }

    [Fact]
    public void Create_Should_AllowSharing_When_WritersAreRequiredDependencies()
    {
        // arrange
        // The lookup reaches the writers of the key and the flag through the lookup of the code.
        var root = CreateFetch(1, "{ foos { key } bars { key name } }");
        var flags = CreateFetch(2, "{ foos { flag } }");
        var codes = CreateLookup(4, "code", root, flags);
        var lookup = CreateLookup(LookupId, "name", codes);

        // act
        var plan = CreatePlan(root, flags, codes, lookup);

        // assert
        Assert.True(CanShareTargets(plan));
    }

    [Fact]
    public void Create_Should_AllowSharing_When_BatchedLookupRequiresWriters()
    {
        // arrange
        var root = CreateFetch(1, "{ foos { key } bars { key name } }");
        var flags = CreateFetch(2, "{ foos { flag } }");
        var codes = CreateLookup(4, "code", root, flags);
        var batch = CreateBatch(
            6,
            [
                CreateLookupDefinition(LookupId, "name", s_foos, codes),
                CreateLookupDefinition(5, "code", SelectionPath.Root.AppendField("bars"), root)
            ],
            root,
            codes);

        // act
        var plan = CreatePlan(root, flags, codes, batch);

        // assert
        Assert.True(CanShareTargets(plan));
    }

    [Fact]
    public void Create_Should_NotAllowSharing_When_OnlyWriterOfFieldIsStillRunning()
    {
        // arrange
        var root = CreateFetch(1, "{ foos { key code } bars { key name } }");
        var running = CreateFetch(2, "{ foos { flag } }");
        var lookup = CreateLookup(LookupId, "name", root);

        // act
        var plan = CreatePlan(root, running, lookup);

        // assert
        Assert.False(CanShareTargets(plan));
    }

    [Fact]
    public void Create_Should_NotAllowSharing_When_OneOfSeveralWritersIsStillRunning()
    {
        // arrange
        var root = CreateFetch(1, "{ foos { key code flag } bars { key name } }");
        var running = CreateFetch(2, "{ foos { flag } }");
        var lookup = CreateLookup(LookupId, "name", root);

        // act
        var plan = CreatePlan(root, running, lookup);

        // assert
        Assert.False(CanShareTargets(plan));
    }

    [Fact]
    public void Create_Should_NotAllowSharing_When_WriterIsReachedThroughOptionalDependency()
    {
        // arrange
        var root = CreateFetch(1, "{ foos { key } bars { key name } }");
        var flags = CreateFetch(2, "{ foos { flag } }");
        var codes = CreateLookup(4, "code", root, flags);
        var lookup = CreateLookup(LookupId, "name", root);
        lookup.AddOptionalDependency(codes);

        // act
        var plan = CreatePlan(root, flags, codes, lookup);

        // assert
        Assert.False(CanShareTargets(plan));
    }

    [Fact]
    public void Create_Should_NotAllowSharing_When_WriterIsReachedThroughDependencyOfMergedLookup()
    {
        // arrange
        var root = CreateFetch(1, "{ foos { key } bars { key name } }");
        var flags = CreateFetch(2, "{ foos { flag } }");
        var codes = CreateLookup(4, "code", root, flags);
        var batch = CreateBatch(
            5,
            [CreateMergedLookupDefinition(LookupId, "name", root, codes)],
            root,
            codes);

        // act
        var plan = CreatePlan(root, flags, codes, batch);

        // assert
        Assert.False(CanShareTargets(plan));
    }

    [Fact]
    public void Create_Should_NotAllowSharing_When_OperationOfSameBatchWritesToTargets()
    {
        // arrange
        var root = CreateFetch(1, "{ foos { key code } bars { key name } }");
        var batch = CreateBatch(
            5,
            [
                CreateLookupDefinition(LookupId, "name", s_foos, root),
                CreateLookupDefinition(4, "flag", s_foos, root)
            ],
            root);

        // act
        var plan = CreatePlan(root, batch);

        // assert
        Assert.False(CanShareTargets(plan));
    }

    // The first layout describes the targets.
    private static bool CanShareTargets(OperationPlan plan)
        => GetCandidates(plan).Layouts[0].CanShareTargets;

    private static EntityReuseCandidateList GetCandidates(OperationPlan plan)
        => EntityReuseCandidateMap.Create(plan)!.GetCandidates(LookupId)!;

    private static OperationPlan CreatePlan(params ExecutionNode[] nodes)
    {
        foreach (var node in nodes)
        {
            node.Seal();
        }

        return OperationPlan.Create(
            "sharing-plan",
            PlanOperation(s_schema, "{ foos { key code flag name } bars { key name } }").Operation,
            [.. nodes.Where(t => t.Dependencies.IsEmpty && t.OptionalDependencies.IsEmpty)],
            [.. nodes],
            deliveryGroups: [],
            incrementalPlans: [],
            policies: PolicyPlan.Empty,
            searchSpace: 0,
            expandedNodes: 0);
    }

    private static OperationExecutionNode CreateFetch(int id, string selectionSet)
        => new(
            id,
            CreateSourceText($"query Test {selectionSet}"),
            lookupTypeName: null,
            "test",
            SelectionPath.Root,
            SelectionPath.Root,
            [],
            [],
            CreateResultSelectionSet(selectionSet),
            [],
            [],
            requiresFileUpload: false);

    private static OperationExecutionNode CreateLookup(
        int id,
        string fieldName,
        params ExecutionNode[] dependencies)
    {
        var node = new OperationExecutionNode(
            id,
            CreateLookupSourceText(fieldName),
            "Foo",
            "test",
            s_foos,
            SelectionPath.Root.AppendField("fooByKey"),
            CreateRequirements(s_foos),
            [],
            CreateResultSelectionSet($"{{ {fieldName} }}"),
            [],
            [],
            requiresFileUpload: false);

        foreach (var dependency in dependencies)
        {
            node.AddDependency(dependency);
        }

        return node;
    }

    private static SingleOperationDefinition CreateLookupDefinition(
        int id,
        string fieldName,
        SelectionPath target,
        ExecutionNode dependency)
    {
        var definition = new SingleOperationDefinition(
            id,
            CreateLookupSourceText(fieldName),
            "Foo",
            "test",
            target,
            SelectionPath.Root.AppendField("fooByKey"),
            CreateRequirements(target),
            [],
            CreateResultSelectionSet($"{{ {fieldName} }}"),
            [],
            [],
            requiresFileUpload: false);
        definition.AddDependency(dependency);
        return definition;
    }

    private static BatchOperationDefinition CreateMergedLookupDefinition(
        int id,
        string fieldName,
        params ExecutionNode[] dependencies)
    {
        var definition = new BatchOperationDefinition(
            id,
            CreateLookupSourceText(fieldName),
            "Foo",
            "test",
            [s_foos],
            SelectionPath.Root.AppendField("fooByKey"),
            CreateRequirements(s_foos),
            [],
            CreateResultSelectionSet($"{{ {fieldName} }}"),
            [],
            [],
            requiresFileUpload: false);

        foreach (var dependency in dependencies)
        {
            definition.AddDependency(dependency);
        }

        return definition;
    }

    // The dependencies of a batch node are optional, as in a planned operation.
    private static OperationBatchExecutionNode CreateBatch(
        int id,
        OperationDefinition[] operations,
        params ExecutionNode[] dependencies)
    {
        var node = new OperationBatchExecutionNode(id, operations);

        foreach (var dependency in dependencies)
        {
            node.AddOptionalDependency(dependency);
        }

        return node;
    }

    private static OperationSourceText CreateLookupSourceText(string fieldName)
        => CreateSourceText(
            $$"""
            query Test($__fusion_1_key: String) {
              fooByKey(key: $__fusion_1_key) { {{fieldName}} }
            }
            """);

    private static OperationSourceText CreateSourceText(string sourceText)
    {
        var value = Encoding.UTF8.GetBytes(sourceText);
        return new OperationSourceText(
            "Test",
            OperationType.Query,
            value,
            OperationSourceTextHash.Compute(value));
    }

    private static ResultSelectionSet CreateResultSelectionSet(string selectionSet)
        => ResultSelectionSet.Create(Utf8GraphQLParser.Syntax.ParseSelectionSet(selectionSet));

    private static OperationRequirement[] CreateRequirements(SelectionPath path)
        => [new OperationRequirement(
            "__fusion_1_key",
            new NamedTypeNode("String"),
            path,
            new FieldSelectionMapParser("key").Parse(),
            [])];

    private static FetchResultStore CreateStore(OperationPlan plan, MemoryArena arena)
    {
        var store = new FetchResultStore();
        store.Initialize(
            arena,
            s_schema,
            DefaultErrorHandler.Default,
            plan.Operation,
            ErrorHandlingMode.Propagate,
            includeFlags: default,
            deferFlags: default,
            pathSegmentLocalPoolCapacity: 16);
        return store;
    }

    private static void AddResult(
        FetchResultStore store,
        MemoryArena arena,
        OperationExecutionNode node,
        string json)
    {
        var payload = Encoding.UTF8.GetBytes(json);
        var document = SourceResultDocument.Parse(arena, payload, payload.Length);
        store.AddPartialResults(
            SelectionPath.Root,
            [new SourceSchemaResult(CompactPath.Root, document)],
            node.ResultSelectionSet,
            containsErrors: false);
    }

    // Only minimized JSON is shared, so the result is written like that and indented afterwards.
    private static string Render(FetchResultStore store)
    {
        using var buffer = new PooledArrayWriter();
        store.Result.WriteDataTo(new HotChocolate.Text.Json.JsonWriter(buffer, default));
        return JsonNode.Parse(buffer.WrittenSpan)!
            .ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }
}
