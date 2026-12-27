using System.Collections.Immutable;
using System.Diagnostics;
using HotChocolate.Buffers;
using HotChocolate.Execution;
using HotChocolate.Fusion.Execution.Nodes;
using HotChocolate.Fusion.Policies;
using HotChocolate.Fusion.Text.Json;
using HotChocolate.Fusion.Types;
using HotChocolate.Language;
using HotChocolate.Types;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.ObjectPool;

namespace HotChocolate.Fusion.Execution;

public sealed class ExecutionNodeCompletionTests : FusionTestBase
{
    private static readonly FusionSchemaDefinition s_schema = ComposeSchema(
        """
        type Query {
          field: String!
        }

        type Subscription {
          changed: String!
        }

        scalar Boolean
        """);

    [Fact]
    public async Task ExecuteAsync_Should_CompleteWithoutTelemetry_When_TelemetryIsDisabled()
    {
        // arrange
        var node = new TestExecutionNode(0, TestOutcome.Success);
        node.Seal();
        await using var fixture = await ExecutionTestFixture.CreateAsync(false, node);
        fixture.State.FillBacklog(fixture.Plan);
        using var activity = new Activity("telemetry-disabled");
        activity.Start();

        // act
        var result = await ExecuteNodeAsync(fixture, node, CancellationToken.None);
        fixture.State.CompleteNode(fixture.Plan, node, result);

        // assert
        Assert.Equal(CreateResult(ExecutionStatus.Success), result);
        Assert.Empty(fixture.State.Traces);
    }

    [Fact]
    public async Task ExecuteAsync_Should_CaptureTelemetry_When_Enabled()
    {
        // arrange
        var node = new TestExecutionNode(0, TestOutcome.Success, delayMilliseconds: 10);
        node.Seal();
        await using var fixture = await ExecutionTestFixture.CreateAsync(true, node);
        fixture.State.FillBacklog(fixture.Plan);
        using var activity = new Activity("telemetry-enabled");
        activity.Start();

        // act
        var result = await ExecuteNodeAsync(fixture, node, CancellationToken.None);
        fixture.State.CompleteNode(fixture.Plan, node, result);

        // assert
        var trace = Assert.Single(fixture.State.Traces).Value;
        Assert.Same(activity, result.Telemetry!.Activity);
        Assert.True(result.Telemetry.Duration > TimeSpan.Zero);
        Assert.Equal(activity.SpanId.ToHexString(), trace.SpanId);
        Assert.Equal(result.Telemetry.Duration, trace.Duration);
    }

    [Fact]
    public async Task ExecuteAsync_Should_ReturnSelectedDependent_When_TelemetryIsDisabled()
    {
        // arrange
        var node = new TestExecutionNode(0, TestOutcome.Success);
        var selected = new TestExecutionNode(1, TestOutcome.Success);
        Connect(node, selected);
        node.DependentToExecute = selected;
        node.Seal();
        selected.Seal();
        await using var fixture = await ExecutionTestFixture.CreateAsync(false, node, selected);
        fixture.State.FillBacklog(fixture.Plan);

        // act
        var result = await ExecuteNodeAsync(fixture, node, CancellationToken.None);

        // assert
        Assert.Same(selected, Assert.Single(result.DependentsToExecute));
        Assert.True(result.SkippedDefinitions.IsDefault);
        Assert.Null(result.Telemetry);
    }

    [Fact]
    public async Task ExecuteAsync_Should_KeepSkippedDefinitions_When_NodeFails()
    {
        // arrange
        var node = new TestExecutionNode(0, TestOutcome.Failed);
        var definition = new TestExecutionNode(1, TestOutcome.Success);
        node.SkippedDefinition = definition;
        node.Seal();
        definition.Seal();
        await using var fixture = await ExecutionTestFixture.CreateAsync(false, node, definition);
        fixture.State.FillBacklog(fixture.Plan);

        // act
        var result = await ExecuteNodeAsync(fixture, node, CancellationToken.None);
        fixture.State.CompleteNode(fixture.Plan, node, result);

        // assert
        Assert.Equal(ExecutionStatus.Failed, result.Status);
        Assert.Same(definition, Assert.Single(result.SkippedDefinitions));
        Assert.True(result.DependentsToExecute.IsDefault);
        Assert.True(fixture.State.IsNodeSkipped(definition.Id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_Should_SkipNode_When_ConditionFails(bool useAlternatives)
    {
        // arrange
        var condition = new ExecutionNodeCondition
        {
            VariableName = "include",
            PassingValue = true
        };
        var node = new TestExecutionNode(0, TestOutcome.Success)
        {
            RequiredConditions = useAlternatives ? [] : [condition],
            Alternatives = useAlternatives ? [[condition]] : []
        };
        node.Seal();
        var booleanType = new NonNullType(s_schema.Types.GetType<IScalarTypeDefinition>("Boolean"));
        var variables = new VariableValueCollection(
            new Dictionary<string, VariableValue>
            {
                ["include"] = new VariableValue("include", booleanType, BooleanValueNode.False)
            });
        await using var fixture = await ExecutionTestFixture.CreateAsync(false, variables, node);
        fixture.State.FillBacklog(fixture.Plan);

        // act
        var result = await ExecuteNodeAsync(fixture, node, CancellationToken.None);

        // assert
        Assert.Equal(CreateResult(ExecutionStatus.Skipped), result);
        Assert.Equal(0, node.ExecutionCount);
    }

    [Theory]
    [InlineData(TestOutcome.Success, ExecutionStatus.Success, null)]
    [InlineData(TestOutcome.Skipped, ExecutionStatus.Skipped, null)]
    [InlineData(TestOutcome.Failed, ExecutionStatus.Failed, typeof(InvalidOperationException))]
    [InlineData(TestOutcome.Canceled, ExecutionStatus.Failed, typeof(OperationCanceledException))]
    public async Task ExecuteAsync_Should_CompleteExactlyOnce_When_OutcomeVaries(
        TestOutcome outcome,
        ExecutionStatus expectedStatus,
        Type? expectedError)
    {
        // arrange
        var node = new TestExecutionNode(0, outcome);
        node.Seal();
        await using var fixture = await ExecutionTestFixture.CreateAsync(false, node);
        fixture.State.FillBacklog(fixture.Plan);
        var cancellationToken = new CancellationToken(canceled: outcome is TestOutcome.Canceled);

        // act
        var result = await ExecuteNodeAsync(fixture, node, cancellationToken);
        fixture.State.CompleteNode(fixture.Plan, node, result);

        // assert
        Assert.Equal(expectedStatus, result.Status);
        Assert.Equal(expectedError, node.Error?.GetType());
        Assert.False(fixture.State.TryDequeueCompletedResult(out _));
        Assert.False(fixture.State.IsProcessing());
    }

    [Fact]
    public async Task ExecuteAsync_Should_ReportThrownException_When_NodeFails()
    {
        // arrange
        var failure = new InvalidOperationException("execution failed");
        var node = new TestExecutionNode(0, TestOutcome.Failed, failure);
        node.Seal();
        await using var fixture = await ExecutionTestFixture.CreateAsync(false, node);
        fixture.State.FillBacklog(fixture.Plan);

        // act
        await ExecuteNodeAsync(fixture, node, CancellationToken.None);

        // assert
        Assert.Same(failure, node.Error);
    }

    [Fact]
    public async Task CompleteNode_Should_RunOnlySelectedDependent_When_ResultSelectsDependent()
    {
        // arrange
        var source = new TestExecutionNode(0, TestOutcome.Success);
        var selected = new TestExecutionNode(1, TestOutcome.Success);
        var skipped = new TestExecutionNode(2, TestOutcome.Success);
        Connect(source, selected);
        Connect(source, skipped);
        source.DependentToExecute = selected;
        source.Seal();
        selected.Seal();
        skipped.Seal();
        await using var fixture =
            await ExecutionTestFixture.CreateAsync(false, source, selected, skipped);
        fixture.State.FillBacklog(fixture.Plan);
        var sourceResult = await ExecuteNodeAsync(fixture, source, CancellationToken.None);

        // act
        fixture.State.CompleteNode(fixture.Plan, source, sourceResult);
        fixture.State.EnqueueNextNodes(fixture.Context, CancellationToken.None);
        await CompleteRemainingNodesAsync(fixture, fixture.Plan);

        // assert
        Assert.Equal(1, selected.ExecutionCount);
        Assert.Equal(0, skipped.ExecutionCount);
        Assert.False(fixture.State.IsNodeSkipped(selected.Id));
        Assert.True(fixture.State.IsNodeSkipped(skipped.Id));
    }

    [Fact]
    public async Task CompleteNode_Should_KeepOptionalDependentBlocked_When_SkipPathsConverge()
    {
        // arrange
        // The skipped node reaches the converging node directly and through the intermediate node.
        var skipped = new TestExecutionNode(0, TestOutcome.Skipped);
        var writer = new TestExecutionNode(1, TestOutcome.Success);
        var converging = new TestExecutionNode(2, TestOutcome.Success);
        var intermediate = new TestExecutionNode(3, TestOutcome.Success);
        var dependent = new TestExecutionNode(4, TestOutcome.Success);

        skipped.AddDependent(converging);
        skipped.AddDependent(intermediate);
        intermediate.AddDependency(skipped);
        intermediate.AddDependent(converging);
        converging.AddDependency(skipped);
        converging.AddDependency(intermediate);
        converging.AddDependent(dependent);
        writer.AddDependent(dependent);
        dependent.AddOptionalDependency(writer);
        dependent.AddOptionalDependency(converging);

        TestExecutionNode[] nodes = [skipped, writer, converging, intermediate, dependent];

        foreach (var node in nodes)
        {
            node.Seal();
        }

        await using var fixture = await ExecutionTestFixture.CreateAsync(false, nodes);
        fixture.State.FillBacklog(fixture.Plan);

        // act
        var skippedResult = await ExecuteNodeAsync(fixture, skipped, CancellationToken.None);
        fixture.State.CompleteNode(fixture.Plan, skipped, skippedResult);
        fixture.State.EnqueueNextNodes(fixture.Context, CancellationToken.None);
        var writerResult = await WaitForCompletedResultAsync(fixture.State);
        var executionsBeforeWriterCompleted = dependent.ExecutionCount;
        fixture.State.CompleteNode(fixture.Plan, writer, writerResult);
        fixture.State.EnqueueNextNodes(fixture.Context, CancellationToken.None);
        var dependentResult = await WaitForCompletedResultAsync(fixture.State);
        fixture.State.CompleteNode(fixture.Plan, dependent, dependentResult);

        // assert
        Assert.Equal(0, executionsBeforeWriterCompleted);
        Assert.Equal(writer.Id, writerResult.Id);
        Assert.Equal(dependent.Id, dependentResult.Id);
        Assert.Equal(1, dependent.ExecutionCount);
        Assert.False(fixture.State.IsProcessing());
    }

    [Fact]
    public async Task DrainCompletedResults_Should_FailNodeAndKeepItsResult_When_MergeFails()
    {
        // arrange
        // Reading the disposed document makes the merge fail.
        var node = new TestExecutionNode(0, TestOutcome.Success);
        var definition = new TestExecutionNode(1, TestOutcome.Success);
        node.SkippedDefinition = definition;
        node.Seal();
        definition.Seal();
        await using var fixture = await ExecutionTestFixture.CreateAsync(true, node, definition);
        fixture.State.FillBacklog(fixture.Plan);
        var result = await ExecuteNodeAsync(fixture, node, CancellationToken.None);
        using var arena = new MemoryArena();
        var answer = """{"data":{"field":"value"}}"""u8.ToArray();
        var document = SourceResultDocument.Parse(arena, answer, answer.Length);
        document.Dispose();
        var plannedNode = (OperationExecutionNode)PlanOperation(s_schema, "{ field }").RootNodes[0];
        fixture.State.EnqueueMergeBeforeCompletion(
            PendingMerge.SingleDocument(
                node,
                "test",
                SelectionPath.Root,
                plannedNode.ResultSelectionSet,
                variableValueSets: [],
                document));

        // act
        fixture.State.EnqueueForCompletion(result);
        fixture.State.DrainCompletedResults(fixture.Context, fixture.Plan);

        // assert
        var trace = Assert.Single(fixture.State.Traces).Value;
        Assert.Equal(ExecutionStatus.Success, result.Status);
        Assert.Equal(ExecutionStatus.Failed, trace.Status);
        Assert.Equal(result.Telemetry!.Duration, trace.Duration);
        Assert.True(fixture.State.IsNodeSkipped(definition.Id));
    }

    [Fact]
    public async Task EnqueueNextNodes_Should_StartNodesInIdOrder_When_TheyBecomeReadyOutOfOrder()
    {
        // arrange
        var started = new List<int>();
        var first = new TestExecutionNode(0, TestOutcome.Success);
        var second = new TestExecutionNode(1, TestOutcome.Success);
        TestExecutionNode[] dependents =
        [
            new(2, TestOutcome.Success) { Started = started },
            new(3, TestOutcome.Success) { Started = started },
            new(4, TestOutcome.Success) { Started = started },
            new(5, TestOutcome.Success) { Started = started }
        ];
        Connect(first, dependents[1]);
        Connect(first, dependents[3]);
        Connect(second, dependents[0]);
        Connect(second, dependents[2]);
        TestExecutionNode[] nodes = [first, second, .. dependents];

        foreach (var node in nodes)
        {
            node.Seal();
        }

        await using var fixture = await ExecutionTestFixture.CreateAsync(false, nodes);
        fixture.State.FillBacklog(fixture.Plan);
        var firstResult = await ExecuteNodeAsync(fixture, first, CancellationToken.None);
        var secondResult = await ExecuteNodeAsync(fixture, second, CancellationToken.None);

        // act
        fixture.State.CompleteNode(fixture.Plan, first, firstResult);
        fixture.State.CompleteNode(fixture.Plan, second, secondResult);
        var startedAny = fixture.State.EnqueueNextNodes(fixture.Context, CancellationToken.None);
        await CompleteRemainingNodesAsync(fixture, fixture.Plan);

        // assert
        Assert.True(startedAny);
        Assert.Equal([2, 3, 4, 5], started);
    }

    [Fact]
    public async Task EnqueueNextNodes_Should_StartNodesInIdOrder_When_SkippedNodeReleasesLowerId()
    {
        // arrange
        var started = new List<int>();
        var completed = new TestExecutionNode(0, TestOutcome.Success);
        var skipped = new TestExecutionNode(1, TestOutcome.Skipped);
        var releasedBySkip = new TestExecutionNode(2, TestOutcome.Success) { Started = started };
        var ready = new TestExecutionNode(3, TestOutcome.Success) { Started = started };
        Connect(completed, releasedBySkip);
        Connect(completed, ready);
        skipped.AddDependent(releasedBySkip);
        releasedBySkip.AddOptionalDependency(skipped);
        TestExecutionNode[] nodes = [completed, skipped, releasedBySkip, ready];

        foreach (var node in nodes)
        {
            node.Seal();
        }

        await using var fixture = await ExecutionTestFixture.CreateAsync(false, nodes);
        fixture.State.FillBacklog(fixture.Plan);
        var completedResult = await ExecuteNodeAsync(fixture, completed, CancellationToken.None);
        var skippedResult = await ExecuteNodeAsync(fixture, skipped, CancellationToken.None);

        // act
        fixture.State.CompleteNode(fixture.Plan, completed, completedResult);
        fixture.State.CompleteNode(fixture.Plan, skipped, skippedResult);
        fixture.State.EnqueueNextNodes(fixture.Context, CancellationToken.None);
        await CompleteRemainingNodesAsync(fixture, fixture.Plan);

        // assert
        Assert.Equal([2, 3], started);
    }

    [Fact]
    public async Task EnqueueNextNodes_Should_StartNodesInIdOrder_When_PlanListsNodesOutOfOrder()
    {
        // arrange
        var started = new List<int>();
        TestExecutionNode[] nodes =
        [
            new(2, TestOutcome.Success) { Started = started },
            new(0, TestOutcome.Success) { Started = started },
            new(1, TestOutcome.Success) { Started = started }
        ];

        foreach (var node in nodes)
        {
            node.Seal();
        }

        await using var fixture = await ExecutionTestFixture.CreateAsync(false, nodes);

        // act
        fixture.State.FillBacklog(fixture.Plan);
        fixture.State.EnqueueNextNodes(fixture.Context, CancellationToken.None);
        await CompleteRemainingNodesAsync(fixture, fixture.Plan);

        // assert
        Assert.Equal([0, 1, 2], started);
    }

    [Fact]
    public async Task EnqueueNextNodes_Should_StartOnlyReleasedNode_When_StartedRootHasHigherId()
    {
        // arrange
        var started = new List<int>();
        var completedRoot = new TestExecutionNode(1, TestOutcome.Success) { Started = started };
        var released = new TestExecutionNode(2, TestOutcome.Success) { Started = started };
        var activeRoot = new TestExecutionNode(10, TestOutcome.Success) { Started = started };
        Connect(completedRoot, released);
        TestExecutionNode[] nodes = [completedRoot, released, activeRoot];

        foreach (var node in nodes)
        {
            node.Seal();
        }

        await using var fixture = await ExecutionTestFixture.CreateAsync(false, nodes);
        fixture.State.FillBacklog(fixture.Plan);
        var result = await ExecuteNodeAsync(fixture, completedRoot, CancellationToken.None);
        fixture.State.StartNode(fixture.Context, activeRoot, CancellationToken.None);

        // act
        fixture.State.CompleteNode(fixture.Plan, completedRoot, result);
        var startedAny = fixture.State.EnqueueNextNodes(fixture.Context, CancellationToken.None);
        await CompleteRemainingNodesAsync(fixture, fixture.Plan);

        // assert
        Assert.True(startedAny);
        Assert.Equal([1, 10, 2], started);
    }

    [Fact]
    public async Task Begin_Should_KeepSelectionExplicitlyEmpty_When_NodeSelectedDependentBefore()
    {
        // arrange
        var node = new TestExecutionNode(0, TestOutcome.Success);
        var dependent = new TestExecutionNode(1, TestOutcome.Success);
        Connect(node, dependent);
        node.DependentToExecute = dependent;
        node.Seal();
        dependent.Seal();
        await using var fixture = await ExecutionTestFixture.CreateAsync(false, node, dependent);
        fixture.Context.Begin();
        fixture.State.FillBacklog(fixture.Plan);
        await ExecuteNodeAsync(fixture, node, CancellationToken.None);
        node.DependentToExecute = null;

        // act
        fixture.Context.Begin();
        fixture.State.Reset();
        fixture.State.FillBacklog(fixture.Plan);
        var result = await ExecuteNodeAsync(fixture, node, CancellationToken.None);
        fixture.State.CompleteNode(fixture.Plan, node, result);
        var startedAny = fixture.State.EnqueueNextNodes(fixture.Context, CancellationToken.None);

        // assert
        Assert.False(result.DependentsToExecute.IsDefault);
        Assert.Empty(result.DependentsToExecute);
        Assert.False(startedAny);
        Assert.Equal(0, dependent.ExecutionCount);
    }

    [Fact]
    public async Task FillBacklog_Should_StartClean_When_PreviousPlanWasLargerOrHadSkippedNodes()
    {
        // arrange
        // The larger plan ends while node 1 is skipped and node 2 is still in the backlog.
        var skipped = new TestExecutionNode(0, TestOutcome.Skipped);
        var skippedDependent = new TestExecutionNode(1, TestOutcome.Success);
        var neverStarted = new TestExecutionNode(2, TestOutcome.Success);
        var waiting = new TestExecutionNode(200, TestOutcome.Success);
        Connect(skipped, skippedDependent);
        Connect(neverStarted, waiting);
        TestExecutionNode[] largeNodes = [skipped, skippedDependent, neverStarted, waiting];

        var source = new TestExecutionNode(0, TestOutcome.Success);
        var first = new TestExecutionNode(1, TestOutcome.Success);
        var second = new TestExecutionNode(2, TestOutcome.Success);
        Connect(source, first);
        Connect(source, second);
        TestExecutionNode[] smallNodes = [source, first, second];

        foreach (var node in largeNodes.Concat(smallNodes))
        {
            node.Seal();
        }

        await using var fixture = await ExecutionTestFixture.CreateAsync(false, largeNodes);
        var smallPlan = CreatePlan(fixture.Plan.Operation, smallNodes);
        fixture.State.FillBacklog(fixture.Plan);
        var skippedResult = await ExecuteNodeAsync(fixture, skipped, CancellationToken.None);
        fixture.State.CompleteNode(fixture.Plan, skipped, skippedResult);
        var hadSkippedNodes = fixture.State.HasSkippedNodes;

        // act
        fixture.State.FillBacklog(smallPlan);
        var sourceResult = await ExecuteNodeAsync(fixture, source, CancellationToken.None);
        fixture.State.CompleteNode(smallPlan, source, sourceResult);
        fixture.State.EnqueueNextNodes(fixture.Context, CancellationToken.None);
        await CompleteRemainingNodesAsync(fixture, smallPlan);

        // assert
        Assert.True(hadSkippedNodes);
        Assert.False(fixture.State.HasSkippedNodes);
        Assert.False(fixture.State.IsNodeSkipped(first.Id));
        Assert.Equal((1, 1), (first.ExecutionCount, second.ExecutionCount));
    }

    [Fact]
    public async Task ToNodeResult_Should_KeepSelectionOfEachEvent_When_EventsSelectDifferently()
    {
        // arrange
        var root = new TestExecutionNode(0, TestOutcome.Success);
        var first = new TestExecutionNode(1, TestOutcome.Success);
        var second = new TestExecutionNode(2, TestOutcome.Success);
        Connect(root, first);
        Connect(root, second);
        TestExecutionNode[] nodes = [root, first, second];

        foreach (var node in nodes)
        {
            node.Seal();
        }

        await using var fixture = await ExecutionTestFixture.CreateAsync(false, nodes);
        var subscription = PlanOperation(s_schema, "subscription { changed }").Operation;
        var plan = CreatePlan(subscription, nodes);
        var executions = new List<(int First, int Second)>();

        // act
        // The events select one dependent, explicitly none, and leave the selection out.
        ImmutableArray<ExecutionNode>[] selections = [[first], [], default];

        foreach (var selection in selections)
        {
            using var message = CreateEvent(selection);
            fixture.State.Reset();
            fixture.State.FillBacklog(plan);
            fixture.State.EnqueueForCompletion(message.ToNodeResult(collectTelemetry: false));
            fixture.State.DrainCompletedResults(fixture.Context, plan);
            fixture.State.EnqueueNextNodes(fixture.Context, CancellationToken.None);
            await CompleteRemainingNodesAsync(fixture, plan);
            executions.Add((first.ExecutionCount, second.ExecutionCount));
        }

        // assert
        Assert.Equal(0, root.ExecutionCount);
        Assert.Equal([(1, 0), (1, 0), (2, 1)], executions);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ToNodeResult_Should_CarryTelemetryOnlyWhenCollected_When_EventCompletes(bool collectTelemetry)
    {
        // arrange
        using var message = CreateEvent(dependentsToExecute: default);
        var expectedActivity = collectTelemetry ? message.Activity : null;
        TimeSpan? expectedDuration = collectTelemetry ? TimeSpan.FromSeconds(1) : null;

        // act
        var result = message.ToNodeResult(collectTelemetry);

        // assert
        Assert.Same(expectedActivity, result.Telemetry?.Activity);
        Assert.Equal(expectedDuration, result.Telemetry?.Duration);
    }

    private static ExecutionNodeResult CreateResult(ExecutionStatus status)
        => new(
            0,
            status,
            DependentsToExecute: default,
            SkippedDefinitions: default,
            Telemetry: null);

    private static EventMessageResult CreateEvent(ImmutableArray<ExecutionNode> dependentsToExecute)
    {
        var activity = new Activity("event");

        return new EventMessageResult(
            0,
            activity,
            ExecutionStatus.Success,
            Scope: activity,
            StartTimestamp: 0,
            EndTimestamp: Stopwatch.Frequency,
            Exception: null,
            VariableValueSets: [],
            dependentsToExecute);
    }

    private static void Connect(TestExecutionNode dependency, TestExecutionNode dependent)
    {
        dependency.AddDependent(dependent);
        dependent.AddDependency(dependency);
    }

    private static OperationPlan CreatePlan(Operation operation, TestExecutionNode[] nodes)
        => OperationPlan.Create(
            "execution-node-completion-test",
            operation,
            [nodes[0]],
            [.. nodes],
            deliveryGroups: [],
            incrementalPlans: [],
            policies: PolicyPlan.Empty,
            searchSpace: 0,
            expandedNodes: 0);

    private static async Task CompleteRemainingNodesAsync(
        ExecutionTestFixture fixture,
        OperationPlan plan)
    {
        while (fixture.State.HasActiveNodes())
        {
            var result = await WaitForCompletedResultAsync(fixture.State);
            fixture.State.CompleteNode(plan, plan.GetNodeById(result.Id), result);
        }

        Assert.False(fixture.State.IsProcessing());
    }

    private static async Task<ExecutionNodeResult> ExecuteNodeAsync(
        ExecutionTestFixture fixture,
        TestExecutionNode node,
        CancellationToken cancellationToken)
    {
        fixture.State.StartNode(fixture.Context, node, cancellationToken);
        return await WaitForCompletedResultAsync(fixture.State);
    }

    private static async Task<ExecutionNodeResult> WaitForCompletedResultAsync(ExecutionState state)
    {
        ExecutionNodeResult result;

        while (!state.TryDequeueCompletedResult(out result))
        {
            await state.Signal;
        }

        return result;
    }

    public enum TestOutcome
    {
        Success,
        Skipped,
        Failed,
        Canceled
    }

    private sealed class TestExecutionNode : ExecutionNode
    {
        private readonly Exception? _failure;
        private readonly int _delayMilliseconds;
        private int _executionCount;

        public TestExecutionNode(
            int id,
            TestOutcome outcome,
            Exception? failure = null,
            int delayMilliseconds = 0)
        {
            Id = id;
            Outcome = outcome;
            _failure = failure;
            _delayMilliseconds = delayMilliseconds;
        }

        public override int Id { get; }

        public override ExecutionNodeType Type => ExecutionNodeType.Operation;

        public override ReadOnlySpan<ExecutionNodeCondition> Conditions => RequiredConditions;

        public override ReadOnlySpan<ExecutionNodeCondition[]> ConditionAlternatives
            => Alternatives;

        public override string SchemaName => "test";

        public TestOutcome Outcome { get; }

        public int ExecutionCount => _executionCount;

        public ExecutionNode? DependentToExecute { get; set; }

        public IOperationPlanNode? SkippedDefinition { get; set; }

        public ExecutionNodeCondition[] RequiredConditions { get; init; } = [];

        public ExecutionNodeCondition[][] Alternatives { get; init; } = [];

        public List<int>? Started { get; init; }

        public Exception? Error { get; private set; }

        protected override bool IsSkipped(OperationPlanContext context)
            => Outcome is TestOutcome.Skipped || base.IsSkipped(context);

        protected override async ValueTask<ExecutionStatus> OnExecuteAsync(
            OperationPlanContext context,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _executionCount);
            Started?.Add(Id);

            if (_delayMilliseconds > 0)
            {
                await Task.Delay(_delayMilliseconds, cancellationToken);
            }
            else
            {
                await Task.Yield();
            }

            if (DependentToExecute is { } dependent)
            {
                EnqueueDependentForExecution(context, dependent);
            }

            if (SkippedDefinition is { } skippedDefinition)
            {
                context.TrackSkippedDefinition(this, skippedDefinition);
            }

            return Outcome switch
            {
                TestOutcome.Success => ExecutionStatus.Success,
                TestOutcome.Failed => throw _failure ?? new InvalidOperationException("execution failed"),
                TestOutcome.Canceled => throw new OperationCanceledException(cancellationToken),
                _ => throw new InvalidOperationException("The skipped node must not execute.")
            };
        }

        protected override void OnError(
            OperationPlanContext context,
            IDisposable? scope,
            Exception error)
            => Error = error;
    }

    private sealed class ExecutionTestFixture : IAsyncDisposable
    {
        private readonly ServiceProvider _services;
        private readonly ObjectPool<PooledRequestContext> _requestContextPool;
        private readonly PooledRequestContext _requestContext;
        private readonly CancellationTokenSource _cts;

        private ExecutionTestFixture(
            ServiceProvider services,
            ObjectPool<PooledRequestContext> requestContextPool,
            PooledRequestContext requestContext,
            CancellationTokenSource cts,
            OperationPlanContext context,
            OperationPlan plan)
        {
            _services = services;
            _requestContextPool = requestContextPool;
            _requestContext = requestContext;
            _cts = cts;
            Context = context;
            Plan = plan;
        }

        public OperationPlanContext Context { get; }

        public OperationPlan Plan { get; }

        public ExecutionState State => Context.ExecutionState;

        public static Task<ExecutionTestFixture> CreateAsync(
            bool collectTelemetry,
            params TestExecutionNode[] nodes)
            => CreateAsync(collectTelemetry, VariableValueCollection.Empty, nodes);

        public static async Task<ExecutionTestFixture> CreateAsync(
            bool collectTelemetry,
            IVariableValueCollection variables,
            params TestExecutionNode[] nodes)
        {
            var serviceCollection = new ServiceCollection();
            serviceCollection.AddHttpClient();
            var gatewayBuilder = serviceCollection
                .AddGraphQLGateway()
                .AddInMemoryConfiguration(
                    ComposeSchemaDocument(
                        """
                        type Query {
                          field: String!
                        }
                        """));
            gatewayBuilder.ModifyRequestOptions(
                options => options.CollectOperationPlanTelemetry = collectTelemetry);

            var services = serviceCollection.BuildServiceProvider();
            var executor = await services.GetRequestExecutorAsync();
            var schema = (FusionSchemaDefinition)executor.Schema;
            var operation = PlanOperation(schema, "query { field }").Operation;
            var plan = CreatePlan(operation, nodes);
            var contextPool = executor.Schema.Services.GetRequiredService<OperationPlanContextPool>();
            var context = contextPool.Rent();
            var cts = new CancellationTokenSource();
            var requestContextPool =
                executor.Schema.Services.GetRequiredService<ObjectPool<PooledRequestContext>>();
            var requestContext = requestContextPool.Get();
            var request = OperationRequestBuilder.New()
                .SetDocument("{ field }")
                .Build();

            requestContext.Initialize(
                executor.Schema,
                executor.Version,
                request,
                requestIndex: 0,
                requestServices: services,
                requestAborted: CancellationToken.None);
            context.Initialize(
                requestContext,
                variables,
                variableIndex: -1,
                PolicyEvaluationResult.Empty,
                plan,
                cts,
                new MemoryArena());

            return new ExecutionTestFixture(
                services,
                requestContextPool,
                requestContext,
                cts,
                context,
                plan);
        }

        public async ValueTask DisposeAsync()
        {
            await Context.DisposeAsync();
            _requestContextPool.Return(_requestContext);
            _cts.Dispose();
            await _services.DisposeAsync();
        }
    }
}
