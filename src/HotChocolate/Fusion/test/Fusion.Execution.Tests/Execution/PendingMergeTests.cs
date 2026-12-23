using HotChocolate.Buffers;
using HotChocolate.Execution;
using HotChocolate.Execution.Errors;
using HotChocolate.Fusion.Execution.Nodes;
using HotChocolate.Fusion.Execution.Results;
using HotChocolate.Fusion.Text.Json;
using HotChocolate.Fusion.Types;
using HotChocolate.Language;

namespace HotChocolate.Fusion.Execution;

public sealed class PendingMergeTests : FusionTestBase
{
    private static readonly byte[] s_answer =
        """{"data":{"_entities":[{"field":"value"}]}}"""u8.ToArray();

    private static readonly FusionSchemaDefinition s_schema =
        ComposeSchema("type Query { field: String }");

    private static readonly OperationPlan s_plan = PlanOperation(s_schema, "{ field }");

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
}
