using HotChocolate.Fusion.Text.Json;

namespace HotChocolate.Fusion.Execution.Clients.AliasBatching;

/// <summary>
/// Represents a single item split from an error-free alias-batched response document.
/// </summary>
internal readonly struct AliasBatchMergeItem(
    CompactPath path,
    CompactPathSegment additionalPaths,
    SourceResultElement lookupData)
{
    public CompactPath Path { get; } = path;

    public CompactPathSegment AdditionalPaths { get; } = additionalPaths;

    public SourceResultElement LookupData { get; } = lookupData;
}
