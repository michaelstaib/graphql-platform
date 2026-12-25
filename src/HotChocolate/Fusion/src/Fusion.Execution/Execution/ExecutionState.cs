using System.Buffers;
using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using HotChocolate.Fusion.Execution.Nodes;
using HotChocolate.Language;

namespace HotChocolate.Fusion.Execution;

internal sealed class ExecutionState
{
    private const byte NodeStateNone = 0;
    private const byte NodeStateBacklog = 1;
    private const byte NodeStateSkipped = 2;
    private const int InitialQueueCapacity = 8;

    private readonly List<ExecutionNode> _stack = [];
    private readonly List<ExecutionNode> _ready = [];
    private readonly Lock _resultLock = new();
    private readonly Lock _mergeLock = new();
    private ExecutionNodeResult[] _completedResults = new ExecutionNodeResult[InitialQueueCapacity];
    private ExecutionNodeResult[] _drainingResults = new ExecutionNodeResult[InitialQueueCapacity];
    private int _completedResultCount;
    private PendingMerge[] _pendingMerges = new PendingMerge[InitialQueueCapacity];
    private PendingMerge[] _drainingMerges = new PendingMerge[InitialQueueCapacity];
    private int _pendingMergeCount;
    private HashSet<int>? _mergeFailures;
    private ExceptionDispatchInfo? _failure;
    private ulong[] _failedOrSkippedBitset = [];
    private bool _hasSkippedNodes;
    private bool _isReadyOrdered;

    private bool _collectTelemetry;
    private bool _processingCompletedEarly;
    private CancellationTokenSource _cts = default!;
    private byte[] _nodeStates = [];
    private int[] _remainingDependencies = [];
    private int _backlogCount;
    private int _activeNodes;

    public readonly OrderedDictionary<int, ExecutionNodeTrace> Traces = [];
    public readonly AsyncAutoResetEvent Signal = new();

    public void Initialize(bool collectTelemetry, CancellationTokenSource cts)
    {
        _collectTelemetry = collectTelemetry;
        _cts = cts;
    }

    /// <summary>
    /// Sets the CancellationTokenSource that <see cref="CancelProcessing"/> cancels, letting a subscription scope it
    /// per event instead of to the whole request.
    /// </summary>
    public void SetCancellationSource(CancellationTokenSource cts)
        => _cts = cts;

    /// <summary>
    /// True when processing stopped early because a field error null-propagated to the root,
    /// settling the result as <c>null</c>. Lets the caller tell this self-inflicted stop from a real
    /// cancellation (timeout or abort).
    /// </summary>
    public bool ProcessingCompletedEarly => _processingCompletedEarly;

    public void Clean()
    {
        Reset();
        _cts = default!;
    }

    public void Destroy()
    {
        if (_nodeStates.Length > 0)
        {
            ArrayPool<byte>.Shared.Return(_nodeStates);
            _nodeStates = [];
        }

        if (_remainingDependencies.Length > 0)
        {
            ArrayPool<int>.Shared.Return(_remainingDependencies);
            _remainingDependencies = [];
        }

        if (_failedOrSkippedBitset.Length > 0)
        {
            ArrayPool<ulong>.Shared.Return(_failedOrSkippedBitset);
            _failedOrSkippedBitset = [];
        }
    }

    /// <summary>
    /// Gets whether at least one node or operation definition of the plan failed or was skipped.
    /// </summary>
    public bool HasSkippedNodes => _hasSkippedNodes;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsNodeSkipped(int nodeId)
    {
        var index = nodeId >> 6;
        return index < _failedOrSkippedBitset.Length
            && (_failedOrSkippedBitset[index] & (1UL << (nodeId & 63))) != 0;
    }

    /// <summary>
    /// Resets the state of every node and fills the backlog with the nodes of
    /// <paramref name="plan"/>. Must be called before a node of the plan is started or completed.
    /// </summary>
    public void FillBacklog(IOperationPlan plan)
    {
        _ready.Clear();
        _backlogCount = 0;

        if (_hasSkippedNodes)
        {
            _failedOrSkippedBitset.AsSpan().Clear();
            _hasSkippedNodes = false;
        }

        ResetNodeSlots(plan.MaxNodeId + 1);

        switch (plan.Operation.Definition.Operation)
        {
            case OperationType.Query:
                foreach (var node in plan.AllNodes)
                {
                    AddToBacklog(node);
                }
                break;

            case OperationType.Mutation:
                foreach (var node in plan.AllNodes)
                {
                    // we skip root nodes as they are enqueued by the algorithm
                    // one by one.
                    if (node.Dependencies.Length == 0 && node.OptionalDependencies.Length == 0)
                    {
                        continue;
                    }

                    AddToBacklog(node);
                }
                break;

            case OperationType.Subscription:
                var root = plan.RootNodes.Single();

                foreach (var node in plan.AllNodes)
                {
                    if (!ReferenceEquals(node, root))
                    {
                        AddToBacklog(node);
                    }
                }

                // The root node of a subscription is started outside the state.
                // We cater to this fact and fix the state by stating with am active node count of 1.
                Interlocked.Increment(ref _activeNodes);
                break;

            default:
                throw new ArgumentOutOfRangeException("Unexpected operation type.");
        }
    }

    public void Reset()
    {
        _stack.Clear();
        _ready.Clear();
        _backlogCount = 0;

        ClearCompletedResults();
        ClearPendingMerges();
        _mergeFailures?.Clear();
        _failure = null;
        _activeNodes = 0;
        _processingCompletedEarly = false;

        Traces.Clear();
        Signal.TryResetToIdle();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsProcessing() => _backlogCount > 0 || Volatile.Read(ref _activeNodes) > 0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool HasActiveNodes() => Volatile.Read(ref _activeNodes) > 0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void StartNode(OperationPlanContext context, ExecutionNode node, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _activeNodes);

        var nodeId = node.Id;

        if (nodeId < _remainingDependencies.Length)
        {
            _remainingDependencies[nodeId] = -1;
        }

        RemoveFromBacklog(nodeId, NodeStateNone);
        node.BeginExecute(context, cancellationToken);
    }

    public void EnqueueForCompletion(in ExecutionNodeResult result)
    {
        lock (_resultLock)
        {
            var count = _completedResultCount;

            if (count == _completedResults.Length)
            {
                Array.Resize(ref _completedResults, count * 2);
            }

            _completedResults[count] = result;
            _completedResultCount = count + 1;
        }

        Signal.Set();
    }

    public void EnqueueMerge(in PendingMerge merge)
    {
        lock (_mergeLock)
        {
            var count = _pendingMergeCount;

            if (count == _pendingMerges.Length)
            {
                Array.Resize(ref _pendingMerges, count * 2);
            }

            _pendingMerges[count] = merge;
            _pendingMergeCount = count + 1;
        }

        Signal.Set();
    }

    /// <summary>
    /// Enqueues a merge without signaling the executor.
    /// The node must report its completion afterwards, which signals the executor.
    /// </summary>
    public void EnqueueMergeBeforeCompletion(in PendingMerge merge)
    {
        lock (_mergeLock)
        {
            var count = _pendingMergeCount;

            if (count == _pendingMerges.Length)
            {
                Array.Resize(ref _pendingMerges, count * 2);
            }

            _pendingMerges[count] = merge;
            _pendingMergeCount = count + 1;
        }
    }

    public bool TryDequeueCompletedResult(out ExecutionNodeResult result)
    {
        lock (_resultLock)
        {
            if (_completedResultCount == 0)
            {
                result = default;
                return false;
            }

            result = _completedResults[0];
            _completedResultCount--;

            if (_completedResultCount > 0)
            {
                Array.Copy(_completedResults, 1, _completedResults, 0, _completedResultCount);
            }

            _completedResults[_completedResultCount] = default;
            return true;
        }
    }

    public bool TryDequeuePendingMerge(out PendingMerge merge)
    {
        lock (_mergeLock)
        {
            if (_pendingMergeCount == 0)
            {
                merge = default;
                return false;
            }

            merge = _pendingMerges[0];
            _pendingMergeCount--;

            if (_pendingMergeCount > 0)
            {
                Array.Copy(_pendingMerges, 1, _pendingMerges, 0, _pendingMergeCount);
            }

            _pendingMerges[_pendingMergeCount] = default;
            return true;
        }
    }

    public void DrainPendingMerges(OperationPlanContext context)
    {
        while (Volatile.Read(ref _pendingMergeCount) != 0)
        {
            PendingMerge[] batch;
            int count;

            lock (_mergeLock)
            {
                count = _pendingMergeCount;

                if (count == 0)
                {
                    return;
                }

                batch = _pendingMerges;
                _pendingMerges = _drainingMerges;
                _drainingMerges = batch;
                _pendingMergeCount = 0;
            }

            var next = 0;

            try
            {
                while (next < count)
                {
                    ApplyMerge(context, in batch[next++]);
                }
            }
            finally
            {
                // Merges are left only when an exception ended the loop. They are never applied.
                while (next < count)
                {
                    batch[next++].DisposeUnmerged();
                }

                batch.AsSpan(0, count).Clear();
            }
        }
    }

    public void DrainCompletedResults(OperationPlanContext context, IOperationPlan plan)
    {
        while (Volatile.Read(ref _completedResultCount) != 0)
        {
            ExecutionNodeResult[] batch;
            int count;

            lock (_resultLock)
            {
                count = _completedResultCount;

                if (count == 0)
                {
                    return;
                }

                batch = _completedResults;
                _completedResults = _drainingResults;
                _drainingResults = batch;
                _completedResultCount = 0;
            }

            try
            {
                for (var i = 0; i < count; i++)
                {
                    DrainPendingMerges(context);
                    ref var result = ref batch[i];

                    if (_mergeFailures?.Remove(result.Id) is true)
                    {
                        result = result with { Status = ExecutionStatus.Failed };
                    }

                    var node = plan.GetNodeById(result.Id);
                    CompleteNode(plan, node, in result);
                }
            }
            finally
            {
                batch.AsSpan(0, count).Clear();
            }
        }
    }

    public void DrainCompletedResultsWithoutMerges(IOperationPlan plan)
    {
        while (Volatile.Read(ref _completedResultCount) != 0)
        {
            ExecutionNodeResult[] batch;
            int count;

            lock (_resultLock)
            {
                count = _completedResultCount;

                if (count == 0)
                {
                    return;
                }

                batch = _completedResults;
                _completedResults = _drainingResults;
                _drainingResults = batch;
                _completedResultCount = 0;
            }

            try
            {
                for (var i = 0; i < count; i++)
                {
                    ref readonly var result = ref batch[i];
                    var node = plan.GetNodeById(result.Id);
                    CompleteNode(plan, node, in result);
                }
            }
            finally
            {
                batch.AsSpan(0, count).Clear();
            }
        }
    }

    public void ApplyMerge(OperationPlanContext context, in PendingMerge merge)
    {
        var next = 0;
        var pathsReturned = false;

        try
        {
            do
            {
                pathsReturned = ApplyMerge(context, in merge, ref next);
            }
            while (merge.HasItemsLeft(next));
        }
        finally
        {
            merge.ReleaseItems(context, pathsReturned);
        }
    }

    private bool ApplyMerge(OperationPlanContext context, in PendingMerge merge, ref int next)
    {
        try
        {
            return merge.Apply(context, ref next);
        }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested)
        {
            MarkMergeFailed(merge.Node.Id);
        }
        catch (Exception exception)
        {
            MarkMergeFailed(merge.Node.Id);

            try
            {
                context.DiagnosticEvents.SourceSchemaStoreError(
                    context,
                    merge.Node,
                    merge.SchemaName,
                    exception);
                merge.AddErrors(context, exception);
            }
            catch (Exception reportException)
            {
                _failure ??= ExceptionDispatchInfo.Capture(reportException);
                CancelProcessing();
            }
        }

        return false;
    }

    /// <summary>
    /// Rethrows the exception that stopped the execution while a failed merge was reported, if any.
    /// </summary>
    public void ThrowIfFailed() => _failure?.Throw();

    public void CancelProcessing()
    {
        _processingCompletedEarly = true;
        Signal.TryResetToIdle();

        if (!_cts.IsCancellationRequested)
        {
            _cts.Cancel();
        }
    }

    public void CompleteNode(
        IOperationPlan plan,
        ExecutionNode node,
        in ExecutionNodeResult result)
    {
        Interlocked.Decrement(ref _activeNodes);

        if (result.Telemetry is { } telemetry)
        {
            Traces.TryAdd(
                result.Id,
                new ExecutionNodeTrace
                {
                    Id = result.Id,
                    SpanId = telemetry.Activity?.SpanId.ToHexString(),
                    Status = result.Status,
                    Duration = telemetry.Duration,
                    VariableSets = telemetry.VariableValueSets,
                    Transport = telemetry.TransportDetails.Uri is not null
                        && telemetry.TransportDetails.ContentType is not null
                            ? new ExecutionNodeTransportTrace
                            {
                                Uri = telemetry.TransportDetails.Uri,
                                ContentType = telemetry.TransportDetails.ContentType
                            }
                            : null
                });
        }

        // When a batch node executes it may skip some of its individual operations
        // because their specific dependencies failed. We record those operation
        // definition identifiers here so that downstream nodes that depend on a
        // particular operation inside the batch can see that it was skipped.
        if (!result.SkippedDefinitions.IsDefaultOrEmpty)
        {
            foreach (var def in result.SkippedDefinitions)
            {
                MarkNodeAsSkipped(def.Id);
            }
        }

        if (result.Status is ExecutionStatus.Success or ExecutionStatus.PartialSuccess)
        {
            // a node can explicitly choose which of its dependents should run
            // by calling EnqueueDependentForExecution during execution.
            // if it did, any dependent not in that list is skipped.
            if (!result.DependentsToExecute.IsDefault)
            {
                var dependentsToExecute = result.DependentsToExecute;

                foreach (var dependent in node.Dependents)
                {
                    var executionDependent = plan.GetExecutionNode(dependent);

                    if (!ContainsDependent(dependentsToExecute, executionDependent))
                    {
                        SkipNode(plan, executionDependent);
                    }
                }
            }

            // decrement the remaining dependency count for each dependent.
            // when a dependent's count reaches 0 all its dependencies are
            // fulfilled and it is ready to execute.
            foreach (var dependent in node.Dependents)
            {
                // When the dependent is an operation definition inside a batch,
                // there is no backlog entry to update. The batch node's own
                // execution-level dependencies handle its scheduling. We just
                // need to track the remaining dependency count for execution nodes.
                var executionNode = plan.GetExecutionNode(dependent);
                if (executionNode.Id >= _remainingDependencies.Length)
                {
                    continue;
                }

                var remainingDependencies = _remainingDependencies[executionNode.Id];
                if (remainingDependencies <= 0)
                {
                    continue;
                }

                if (remainingDependencies == 1)
                {
                    _remainingDependencies[executionNode.Id] = 0;
                    AddReady(executionNode);
                }
                else if (remainingDependencies > 1)
                {
                    _remainingDependencies[executionNode.Id] = remainingDependencies - 1;
                }
            }
        }

        if (result.Status is ExecutionStatus.Skipped or ExecutionStatus.Failed)
        {
            SkipNode(plan, node);
        }
    }

    public void SkipNode(IOperationPlan plan, ExecutionNode node)
    {
        _stack.Clear();
        _stack.Push(node);

        while (_stack.TryPop(out var current))
        {
            // A node is pushed once per path that skips it, but its dependents count it once.
            if (current.Id < _nodeStates.Length
                && _nodeStates[current.Id] == NodeStateSkipped)
            {
                continue;
            }

            MarkNodeAsSkipped(current.Id);

            // When a batch node is skipped without executing, every operation
            // definition inside it is also skipped. We mark each of their
            // identifiers so that downstream nodes that depend on a specific
            // operation inside the batch will see it as skipped.
            if (current is OperationBatchExecutionNode batchNode)
            {
                foreach (var op in batchNode.Operations)
                {
                    MarkNodeAsSkipped(op.Id);
                }
            }

            if (current is ApolloOperationBatchExecutionNode apolloBatchNode)
            {
                foreach (var op in apolloBatchNode.Operations)
                {
                    MarkNodeAsSkipped(op.Id);
                }
            }

            if (current.Id < _remainingDependencies.Length)
            {
                _remainingDependencies[current.Id] = -1;
            }

            if (RemoveFromBacklog(current.Id, NodeStateSkipped)
                && _collectTelemetry
                && !Traces.ContainsKey(current.Id))
            {
                Traces.Add(
                    current.Id,
                    new ExecutionNodeTrace
                    {
                        Id = current.Id,
                        Status = ExecutionStatus.Skipped,
                        Duration = TimeSpan.Zero,
                        VariableSets = []
                    });
            }

            foreach (var dependent in current.Dependents)
            {
                // When the dependent is an operation definition inside a batch,
                // we mark it as skipped so that the batch node can check each
                // operation's dependencies during execution and skip the ones
                // whose dependencies failed.
                if (dependent is not ExecutionNode)
                {
                    MarkNodeAsSkipped(dependent.Id);
                    continue;
                }

                var dependentNode = plan.GetExecutionNode(dependent);

                if (dependentNode.Id >= _remainingDependencies.Length
                    || _remainingDependencies[dependentNode.Id] < 0)
                {
                    continue;
                }

                if (!IsInBacklog(dependentNode.Id))
                {
                    continue;
                }

                // Fast path: no optional dependencies, use existing behavior.
                if (dependentNode.OptionalDependencies.Length == 0)
                {
                    _stack.Push(dependentNode);
                    continue;
                }

                // Check if the failed node is an optional dependency of the dependent.
                if (IsOptionalDependency(dependentNode, current))
                {
                    // Optional dependency failed: decrement counter but don't cascade skip.
                    var remaining = _remainingDependencies[dependentNode.Id];

                    if (remaining == 1)
                    {
                        _remainingDependencies[dependentNode.Id] = 0;

                        // All deps resolved. If the node has no required deps and all
                        // optional deps failed, skip it (nothing useful to execute).
                        if (ShouldSkipDueToAllOptionalDepsFailed(dependentNode))
                        {
                            _stack.Push(dependentNode);
                        }
                        else
                        {
                            AddReady(dependentNode);
                        }
                    }
                    else if (remaining > 1)
                    {
                        _remainingDependencies[dependentNode.Id] = remaining - 1;
                    }
                }
                else
                {
                    // Required dependency failed: cascade skip (existing behavior).
                    _stack.Push(dependentNode);
                }
            }
        }
    }

    private bool ShouldSkipDueToAllOptionalDepsFailed(ExecutionNode node)
    {
        // If the node has any required dependencies, it should not be skipped here.
        // Required deps that failed would have already cascaded a skip; if we reach
        // this point the required deps must have succeeded.
        if (node.Dependencies.Length > 0)
        {
            return false;
        }

        // All dependencies are optional. Check if every one of them failed or was skipped.
        foreach (var optDep in node.OptionalDependencies)
        {
            if (!IsNodeSkipped(optDep.Id))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsOptionalDependency(ExecutionNode dependent, ExecutionNode dependency)
    {
        foreach (var optDep in dependent.OptionalDependencies)
        {
            if (ReferenceEquals(optDep, dependency))
            {
                return true;
            }
        }

        return false;
    }

    public bool EnqueueNextNodes(OperationPlanContext context, CancellationToken cancellationToken)
    {
        if (_ready.Count == 0)
        {
            return false;
        }

        if (!_isReadyOrdered)
        {
            OrderReadyNodes();
        }

        var startedAny = false;

        for (var i = 0; i < _ready.Count; i++)
        {
            var node = _ready[i];

            // The count is negative when the node was started or skipped after it became ready.
            if (_remainingDependencies[node.Id] == 0)
            {
                StartNode(context, node, cancellationToken);
                startedAny = true;
            }
        }

        _ready.Clear();
        return startedAny;
    }

    /// <summary>
    /// Removes the ready nodes that can no longer start and brings the others into ascending order
    /// of their IDs.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void OrderReadyNodes()
    {
        var count = 0;
        var isOrdered = true;

        for (var i = 0; i < _ready.Count; i++)
        {
            var node = _ready[i];

            if (_remainingDependencies[node.Id] != 0)
            {
                continue;
            }

            if (count > 0 && _ready[count - 1].Id > node.Id)
            {
                isOrdered = false;
            }

            _ready[count++] = node;
        }

        _ready.RemoveRange(count, _ready.Count - count);

        if (!isOrdered)
        {
            _ready.Sort(static (a, b) => a.Id.CompareTo(b.Id));
        }
    }

    /// <summary>
    /// Adds a node whose dependencies are resolved and records whether the ready nodes are still
    /// in ascending order of their IDs.
    /// </summary>
    private void AddReady(ExecutionNode node)
    {
        var count = _ready.Count;
        _isReadyOrdered = count == 0 || (_isReadyOrdered && _ready[count - 1].Id < node.Id);
        _ready.Add(node);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool IsInBacklog(int nodeId)
        => nodeId < _nodeStates.Length
            && _nodeStates[nodeId] == NodeStateBacklog;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool ContainsDependent(
        ImmutableArray<ExecutionNode> dependentsToExecute,
        ExecutionNode dependent)
    {
        return dependentsToExecute.Length switch
        {
            1 => ReferenceEquals(dependentsToExecute[0], dependent),
            2 => ReferenceEquals(dependentsToExecute[0], dependent)
                || ReferenceEquals(dependentsToExecute[1], dependent),
            3 => ReferenceEquals(dependentsToExecute[0], dependent)
                || ReferenceEquals(dependentsToExecute[1], dependent)
                || ReferenceEquals(dependentsToExecute[2], dependent),
            _ => dependentsToExecute.Contains(dependent)
        };
    }

    internal void AddToBacklog(ExecutionNode node)
    {
        var nodeId = node.Id;

        if (_nodeStates[nodeId] == NodeStateBacklog)
        {
            return;
        }

        _nodeStates[nodeId] = NodeStateBacklog;
        _backlogCount++;

        var remainingDependencies = node.Dependencies.Length + node.OptionalDependencies.Length;
        _remainingDependencies[nodeId] = remainingDependencies;

        if (remainingDependencies == 0)
        {
            AddReady(node);
        }
    }

    private void MarkMergeFailed(int nodeId)
    {
        _mergeFailures ??= [];
        _mergeFailures.Add(nodeId);
    }

    private void ClearCompletedResults()
    {
        lock (_resultLock)
        {
            if (_completedResultCount > 0)
            {
                _completedResults.AsSpan(0, _completedResultCount).Clear();
                _completedResultCount = 0;
            }
        }
    }

    private void ClearPendingMerges()
    {
        PendingMerge[]? batch = null;
        var count = 0;

        lock (_mergeLock)
        {
            if (_pendingMergeCount > 0)
            {
                count = _pendingMergeCount;
                batch = _pendingMerges;
                _pendingMerges = _drainingMerges;
                _drainingMerges = batch;
                _pendingMergeCount = 0;
            }
        }

        if (batch is not null)
        {
            try
            {
                for (var i = 0; i < count; i++)
                {
                    batch[i].DisposeUnmerged();
                }
            }
            finally
            {
                batch.AsSpan(0, count).Clear();
            }
        }
    }

    private bool RemoveFromBacklog(int nodeId, byte targetState)
    {
        if (!IsInBacklog(nodeId))
        {
            return false;
        }

        _nodeStates[nodeId] = targetState;
        _backlogCount--;
        return true;
    }

    private void ResetNodeSlots(int slotCount)
    {
        if (_nodeStates.Length < slotCount)
        {
            RentLarger(ref _nodeStates, slotCount);
        }

        if (_remainingDependencies.Length < slotCount)
        {
            RentLarger(ref _remainingDependencies, slotCount);
        }

        _nodeStates.AsSpan(0, slotCount).Fill(NodeStateNone);
        _remainingDependencies.AsSpan(0, slotCount).Fill(-1);
    }

    private static void RentLarger<T>(ref T[] slots, int slotCount)
    {
        var larger = ArrayPool<T>.Shared.Rent(slotCount);

        if (slots.Length > 0)
        {
            ArrayPool<T>.Shared.Return(slots);
        }

        slots = larger;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void MarkNodeAsSkipped(int nodeId)
    {
        var index = nodeId >> 6;

        if (index >= _failedOrSkippedBitset.Length)
        {
            EnsureFailedOrSkippedCapacity(index + 1);
        }

        _failedOrSkippedBitset[index] |= 1UL << (nodeId & 63);
        _hasSkippedNodes = true;
    }

    private void EnsureFailedOrSkippedCapacity(int minWordCount)
    {
        var newCapacity = _failedOrSkippedBitset.Length == 0 ? 2 : _failedOrSkippedBitset.Length;

        while (newCapacity < minWordCount)
        {
            newCapacity *= 2;
        }

        var newBitset = ArrayPool<ulong>.Shared.Rent(newCapacity);
        newBitset.AsSpan().Clear();

        if (_failedOrSkippedBitset.Length > 0)
        {
            _failedOrSkippedBitset.AsSpan().CopyTo(newBitset);
            ArrayPool<ulong>.Shared.Return(_failedOrSkippedBitset);
        }

        _failedOrSkippedBitset = newBitset;
    }
}
