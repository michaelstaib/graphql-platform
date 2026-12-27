using HotChocolate.Fusion.Execution.Clients.AliasBatching;
using HotChocolate.Fusion.Text.Json;

namespace HotChocolate.Fusion.Execution.Clients;

/// <summary>
/// Receives the results of a source schema request in the order they are read from the response.
/// </summary>
internal interface ISourceSchemaResultSink
{
    /// <summary>
    /// Receives a result for the request at <paramref name="requestIndex"/> and takes ownership of it.
    /// The index is always <c>0</c> for a request that is not part of a batch.
    /// </summary>
    /// <param name="requestIndex">The index of the request in its batch.</param>
    /// <param name="result">The result, which the sink must dispose or hand on.</param>
    /// <returns><c>true</c> to continue reading the response; <c>false</c> to stop reading it.</returns>
    bool OnResult(int requestIndex, SourceSchemaResult result);

    /// <summary>
    /// Attempts to receive a single error-free <see cref="SourceResultDocument"/> directly without
    /// wrapping it in a <see cref="SourceSchemaResult"/>.
    /// </summary>
    bool TryOnSingleDocumentNoErrors(SourceResultDocument document) => false;

    /// <summary>
    /// Gets whether <see cref="TryOnAliasBatchNoErrors"/> can return <c>true</c>. It is not called
    /// otherwise.
    /// </summary>
    bool AcceptsAliasBatches => false;

    /// <summary>
    /// Attempts to receive an error-free alias-batched response directly without allocating
    /// per-item <see cref="SourceSchemaResult"/> wrappers. When this returns <c>true</c>, the sink
    /// takes ownership of <paramref name="document"/> and <paramref name="mergeItems"/>.
    /// </summary>
    bool TryOnAliasBatchNoErrors(
        SourceResultDocument document,
        ReadOnlySpan<AliasBatchItem> items,
        AliasBatchMergeItem[] mergeItems,
        int count) => false;
}
