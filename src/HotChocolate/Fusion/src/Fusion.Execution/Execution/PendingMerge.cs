using System.Buffers;
using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using HotChocolate.Execution;
using HotChocolate.Fusion.Execution.Clients;
using HotChocolate.Fusion.Execution.Clients.AliasBatching;
using HotChocolate.Fusion.Execution.Nodes;
using HotChocolate.Fusion.Text.Json;

namespace HotChocolate.Fusion.Execution;

internal readonly struct PendingMerge
{
    private readonly PendingMergeKind _kind;
    private readonly ImmutableArray<VariableValues> _variableValueSets;
    private readonly object? _primary;
    private readonly object? _secondary;
    private readonly int _count;
    private readonly RepresentationValue _representation;

    private PendingMerge(
        ExecutionNode node,
        string schemaName,
        SelectionPath sourcePath,
        ResultSelectionSet resultSelectionSet,
        ImmutableArray<VariableValues> variableValueSets,
        bool containsErrors,
        PendingMergeKind kind,
        object? primary,
        object? secondary,
        int count,
        RepresentationValue representation = default)
    {
        Node = node;
        SchemaName = schemaName;
        SourcePath = sourcePath;
        ResultSelectionSet = resultSelectionSet;
        _variableValueSets = variableValueSets;
        ContainsErrors = containsErrors;
        _kind = kind;
        _primary = primary;
        _secondary = secondary;
        _count = count;
        _representation = representation;
    }

    public ExecutionNode Node { get; }

    public string SchemaName { get; }

    public SelectionPath SourcePath { get; }

    public ResultSelectionSet ResultSelectionSet { get; }

    /// <summary>
    /// Gets the variable value sets that identify the result paths of this merge. The sets of a
    /// representation merge are created from its representation when they are read.
    /// </summary>
    public ImmutableArray<VariableValues> VariableValueSets
        => _kind is PendingMergeKind.Representation or PendingMergeKind.RepresentationDocument
            ? _representation.ToVariableValues()
            : _variableValueSets;

    public bool ContainsErrors { get; }

    public static PendingMerge Single(
        ExecutionNode node,
        string schemaName,
        SelectionPath sourcePath,
        ResultSelectionSet resultSelectionSet,
        ImmutableArray<VariableValues> variableValueSets,
        SourceSchemaResult result,
        bool containsErrors)
        => new(
            node,
            schemaName,
            sourcePath,
            resultSelectionSet,
            variableValueSets,
            containsErrors,
            PendingMergeKind.Single,
            primary: result,
            secondary: null,
            count: 1);

    public static PendingMerge RepresentationSingle(
        ExecutionNode node,
        string schemaName,
        SelectionPath sourcePath,
        ResultSelectionSet resultSelectionSet,
        RepresentationValue representation,
        SourceSchemaResult result,
        bool containsErrors)
        => new(
            node,
            schemaName,
            sourcePath,
            resultSelectionSet,
            variableValueSets: [],
            containsErrors,
            PendingMergeKind.Representation,
            primary: result,
            secondary: null,
            count: 1,
            representation);

    public static PendingMerge RepresentationDocument(
        ExecutionNode node,
        string schemaName,
        SelectionPath sourcePath,
        ResultSelectionSet resultSelectionSet,
        RepresentationValue representation,
        SourceResultDocument document)
        => new(
            node,
            schemaName,
            sourcePath,
            resultSelectionSet,
            variableValueSets: [],
            containsErrors: false,
            PendingMergeKind.RepresentationDocument,
            primary: document,
            secondary: null,
            count: 1,
            representation);

    public static PendingMerge Multiple(
        ExecutionNode node,
        string schemaName,
        SelectionPath sourcePath,
        ResultSelectionSet resultSelectionSet,
        ImmutableArray<VariableValues> variableValueSets,
        SourceSchemaResult[] buffer,
        int count,
        bool containsErrors)
        => new(
            node,
            schemaName,
            sourcePath,
            resultSelectionSet,
            variableValueSets,
            containsErrors,
            PendingMergeKind.Multiple,
            primary: buffer,
            secondary: null,
            count);

    public static PendingMerge SingleDocument(
        ExecutionNode node,
        string schemaName,
        SelectionPath sourcePath,
        ResultSelectionSet resultSelectionSet,
        ImmutableArray<VariableValues> variableValueSets,
        SourceResultDocument document)
        => new(
            node,
            schemaName,
            sourcePath,
            resultSelectionSet,
            variableValueSets,
            containsErrors: false,
            PendingMergeKind.SingleDocument,
            primary: document,
            secondary: null,
            count: 1);

    public static PendingMerge SharedDocumentBatch(
        ExecutionNode node,
        string schemaName,
        SelectionPath sourcePath,
        ResultSelectionSet resultSelectionSet,
        ImmutableArray<VariableValues> variableValueSets,
        IDisposable documentOwner,
        AliasBatchMergeItem[] items,
        int count)
        => new(
            node,
            schemaName,
            sourcePath,
            resultSelectionSet,
            variableValueSets,
            containsErrors: false,
            PendingMergeKind.SharedDocumentBatch,
            primary: documentOwner,
            secondary: items,
            count: count);

    /// <summary>
    /// Gets whether <see cref="Apply"/> has to be called again for the items from
    /// <paramref name="next"/> on. Only the items of an <see cref="OperationBatchExecutionNode"/>
    /// fail one by one.
    /// </summary>
    public bool HasItemsLeft(int next)
        => _kind is PendingMergeKind.SharedDocumentBatch
            && next < _count
            && Node is OperationBatchExecutionNode;

    /// <summary>
    /// Returns the items of a shared document to their pool, and their paths too unless
    /// <paramref name="pathsReturned"/> is set. The merge must neither be applied nor report
    /// errors afterwards.
    /// </summary>
    public void ReleaseItems(OperationPlanContext context, bool pathsReturned)
    {
        if (_kind is not PendingMergeKind.SharedDocumentBatch)
        {
            return;
        }

        var aliasItems = Unsafe.As<AliasBatchMergeItem[]>(_secondary)!;
        var items = aliasItems.AsSpan(0, _count);

        if (!pathsReturned)
        {
            context.ReturnPathSegments(items);
        }

        items.Clear();
        ArrayPool<AliasBatchMergeItem>.Shared.Return(aliasItems);
    }

    /// <summary>
    /// Applies the merge. The items of a shared document are merged from <paramref name="next"/>
    /// on, which is set to the item behind the last one that was tried.
    /// </summary>
    /// <returns>
    /// <c>true</c> if the paths of the items of a shared document were returned to their pool.
    /// </returns>
    public bool Apply(OperationPlanContext context, ref int next)
    {
        switch (_kind)
        {
            case PendingMergeKind.Single:
                context.AddPartialResult(
                    SourcePath,
                    Unsafe.As<SourceSchemaResult>(_primary)!,
                    ResultSelectionSet,
                    ContainsErrors);
                break;

            case PendingMergeKind.SingleDocument:
                var path = _variableValueSets.IsDefaultOrEmpty
                    ? CompactPath.Root
                    : _variableValueSets[0].Path;
                var additionalPaths = _variableValueSets.IsDefaultOrEmpty
                    ? default
                    : _variableValueSets[0].AdditionalPaths;
                context.AddPartialResultNoErrors(
                    SourcePath,
                    Unsafe.As<SourceResultDocument>(_primary)!,
                    path,
                    additionalPaths,
                    ResultSelectionSet);
                break;

            case PendingMergeKind.Representation:
                context.AddRepresentationResult(
                    SourcePath,
                    Unsafe.As<SourceSchemaResult>(_primary)!,
                    _representation,
                    ResultSelectionSet,
                    ContainsErrors);
                break;

            case PendingMergeKind.RepresentationDocument:
                context.AddRepresentationResultNoErrors(
                    SourcePath,
                    Unsafe.As<SourceResultDocument>(_primary)!,
                    _representation,
                    ResultSelectionSet);
                break;

            case PendingMergeKind.Multiple:
                var buffer = Unsafe.As<SourceSchemaResult[]>(_primary)!;
                try
                {
                    context.AddPartialResults(
                        SourcePath,
                        buffer.AsSpan(0, _count),
                        ResultSelectionSet,
                        ContainsErrors);
                }
                finally
                {
                    buffer.AsSpan(0, _count).Clear();
                    ArrayPool<SourceSchemaResult>.Shared.Return(buffer);
                }
                break;

            case PendingMergeKind.SharedDocumentBatch:
                var aliasItems = Unsafe.As<AliasBatchMergeItem[]>(_secondary)!;
                var owner = (IDisposable)_primary!;
                var document = _primary is SourceResultDocument doc
                    ? doc
                    : Unsafe.As<SourceResultDocumentOwner>(_primary)!.Document;
                return context.AddPartialResultsNoErrors(
                    SourcePath,
                    document,
                    owner,
                    aliasItems.AsSpan(0, _count),
                    ResultSelectionSet,
                    ref next);
        }

        return false;
    }

    /// <summary>
    /// Reports the given merge failure against every result path this merge
    /// would have populated.
    /// </summary>
    public void AddErrors(OperationPlanContext context, Exception exception)
        => context.AddErrors(exception, VariableValueSets, ResultSelectionSet);

    public void DisposeUnmerged()
    {
        switch (_kind)
        {
            case PendingMergeKind.Single:
                Unsafe.As<SourceSchemaResult>(_primary)?.Dispose();
                break;

            case PendingMergeKind.SingleDocument:
                Unsafe.As<SourceResultDocument>(_primary)?.Dispose();
                break;

            case PendingMergeKind.Representation:
            case PendingMergeKind.RepresentationDocument:
                // TODO(apollo-representations): the successful merge path
                // (FetchResultStore.AddRepresentationResult) returns the representation's pooled
                // CompactPath segments to the store's local path pool via
                // ReturnRepresentationPathSegments(_representation) once it has completed. On this
                // cancel/error path those segments (every EntityResultPath.Path and its
                // AdditionalPaths in _representation.ResultPaths) are not returned to the pool and
                // are only reclaimed later when the FetchResultStore is disposed. Returning them
                // here requires a handle to the FetchResultStore so the segments can be returned
                // under its lock using _pathPool and _seenPaths. PendingMerge does not carry that
                // handle, and DisposeUnmerged also runs from ExecutionState.ClearPendingMerges
                // where no OperationPlanContext or FetchResultStore is available. Plumbing a store
                // handle through PendingMerge belongs to the broader in-flight execution refactor.
                (_primary as IDisposable)?.Dispose();
                break;

            case PendingMergeKind.Multiple:
                var buffer = Unsafe.As<SourceSchemaResult[]>(_primary);
                if (buffer is not null)
                {
                    foreach (var result in buffer.AsSpan(0, _count))
                    {
                        result?.Dispose();
                    }

                    buffer.AsSpan(0, _count).Clear();
                    ArrayPool<SourceSchemaResult>.Shared.Return(buffer);
                }
                break;

            case PendingMergeKind.SharedDocumentBatch:
                (_primary as IDisposable)?.Dispose();
                var aliasItems = Unsafe.As<AliasBatchMergeItem[]>(_secondary);
                if (aliasItems is not null)
                {
                    aliasItems.AsSpan(0, _count).Clear();
                    ArrayPool<AliasBatchMergeItem>.Shared.Return(aliasItems);
                }
                break;
        }
    }

    private enum PendingMergeKind
    {
        Single,
        SingleDocument,
        Representation,
        RepresentationDocument,
        Multiple,
        SharedDocumentBatch
    }
}
