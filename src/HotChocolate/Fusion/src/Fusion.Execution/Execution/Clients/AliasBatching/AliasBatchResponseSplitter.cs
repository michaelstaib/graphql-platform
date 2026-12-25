using System.Buffers;
using System.Runtime.InteropServices;
using System.Text.Json;
using HotChocolate.Fusion.Text.Json;

namespace HotChocolate.Fusion.Execution.Clients.AliasBatching;

/// <summary>
/// Splits the single response of a batched request into one result per item. Fields and error
/// paths are dispatched by their alias, not by their position.
/// </summary>
internal static class AliasBatchResponseSplitter
{
    private static ReadOnlySpan<byte> DataProperty => "data"u8;
    private static ReadOnlySpan<byte> ErrorsProperty => "errors"u8;
    private static ReadOnlySpan<byte> PathProperty => "path"u8;

    /// <summary>
    /// Attempts to split an error-free response document directly into <paramref name="results"/>
    /// without allocating <see cref="SourceSchemaResult"/> wrappers or a ref-counted owner.
    /// Returns <c>false</c> when the response carries errors or does not have a valid data object,
    /// so the caller can fall back to <see cref="TrySplit"/>.
    /// </summary>
    public static bool TrySplitNoErrors(
        SourceResultDocument document,
        ReadOnlySpan<AliasBatchItem> items,
        AliasBatchMergeItem[] results)
    {
        if (document.Root.ValueKind is not JsonValueKind.Object
            || (document.Root.TryGetProperty(ErrorsProperty, out var errors)
                && errors.ValueKind is JsonValueKind.Array))
        {
            return false;
        }

        if (!document.Root.TryGetProperty(DataProperty, out var data)
            || data.ValueKind is not JsonValueKind.Object)
        {
            return false;
        }

        for (var i = 0; i < items.Length; i++)
        {
            var variables = items[i].Variables;
            results[i] = new AliasBatchMergeItem(variables.Path, variables.AdditionalPaths, default);
        }

        foreach (var property in data.EnumerateObject())
        {
            if (!TryResolveItem(property.NameSpan, items, out var index))
            {
                return false;
            }

            var variables = items[index].Variables;
            results[index] = new AliasBatchMergeItem(variables.Path, variables.AdditionalPaths, property.Value);
        }

        return true;
    }

    /// <summary>
    /// Splits <paramref name="document"/> into one result per item of the batched request. The
    /// results share the document, which is freed once the last of them is disposed.
    /// </summary>
    /// <param name="document">The response document of the batched request.</param>
    /// <param name="items">The items of the batched request.</param>
    /// <param name="results">
    /// The buffer that receives one result per item. It must hold at least as many entries as
    /// there are items.
    /// </param>
    /// <returns>How the response relates to the items of the request.</returns>
    public static AliasBatchSplitStatus TrySplit(
        SourceResultDocument document,
        ReadOnlySpan<AliasBatchItem> items,
        SourceSchemaResult[] results)
    {
        document.Root.TryGetProperty(ErrorsProperty, out var errors);

        List<IError>?[]? routedErrors = null;

        if (errors.ValueKind is JsonValueKind.Array)
        {
            var status = RouteErrors(errors, items, ref routedErrors);

            if (status is not AliasBatchSplitStatus.Split)
            {
                return status;
            }
        }

        if (!document.Root.TryGetProperty(DataProperty, out var data)
            || data.ValueKind is not JsonValueKind.Object)
        {
            return AliasBatchSplitStatus.Invalid;
        }

        const int stackRootCursorLimit = 64;
        uint[]? rentedRootCursors = null;
        var rootCursors = items.Length <= stackRootCursorLimit
            ? stackalloc uint[items.Length]
            : (rentedRootCursors = ArrayPool<uint>.Shared.Rent(items.Length)).AsSpan(0, items.Length);

        if (rentedRootCursors is not null)
        {
            rootCursors.Clear();
        }

        try
        {
            foreach (var property in data.EnumerateObject())
            {
                if (!TryResolveItem(property.NameSpan, items, out var index))
                {
                    return AliasBatchSplitStatus.Invalid;
                }

                rootCursors[index] = property.Value._cursor.Value;
            }

            var documentOwner = new SourceResultDocumentOwner(document, items.Length);

            for (var i = 0; i < items.Length; i++)
            {
                var variables = items[i].Variables;
                var rootCursor = rootCursors[i];
                var itemErrors = routedErrors?[i];

                results[i] = new SourceSchemaResult(
                    in variables,
                    document,
                    documentOwner: documentOwner,
                    // An item whose field the response does not carry has no lookup data.
                    lookupData: rootCursor == 0
                        ? null
                        : new SourceResultElement(document, SourceResultDocument.Cursor.FromValue(rootCursor)),
                    errors: itemErrors is null
                        ? null
                        : SourceSchemaErrors.Create(CollectionsMarshal.AsSpan(itemErrors)));
            }

            return AliasBatchSplitStatus.Split;
        }
        finally
        {
            if (rentedRootCursors is not null)
            {
                ArrayPool<uint>.Shared.Return(rentedRootCursors);
            }
        }
    }

    /// <summary>
    /// Routes every error to the item its path identifies. An error without a path applies to the
    /// whole request, and an error whose path names no item makes the response unusable.
    /// </summary>
    private static AliasBatchSplitStatus RouteErrors(
        SourceResultElement errors,
        ReadOnlySpan<AliasBatchItem> items,
        ref List<IError>?[]? routedErrors)
    {
        foreach (var error in errors.EnumerateArray())
        {
            if (error.ValueKind is not JsonValueKind.Object
                || !error.TryGetProperty(PathProperty, out var path)
                || path.ValueKind is not JsonValueKind.Array
                || path.GetArrayLength() == 0)
            {
                return AliasBatchSplitStatus.Broadcast;
            }

            var first = path[0];

            if (first.ValueKind is not JsonValueKind.String
                || !TryResolveItem(first.ValueSpan, items, out var index))
            {
                return AliasBatchSplitStatus.Invalid;
            }

            var routed = SourceSchemaErrors.CreateRoutedError(error, items[index].RootField.Name);

            if (routed is null)
            {
                return AliasBatchSplitStatus.Invalid;
            }

            routedErrors ??= new List<IError>?[items.Length];
            (routedErrors[index] ??= []).Add(routed);
        }

        return AliasBatchSplitStatus.Split;
    }

    /// <summary>
    /// Resolves the item that an aliased response name belongs to. The alias must carry the item's
    /// prefix and the response name of that item's root selection.
    /// </summary>
    private static bool TryResolveItem(
        ReadOnlySpan<byte> alias,
        ReadOnlySpan<AliasBatchItem> items,
        out int index)
    {
        if (!AliasBatchPrefixHelper.TryReadIndex(alias, out index, out var name)
            || (uint)index >= (uint)items.Length)
        {
            return false;
        }

        return name.SequenceEqual(items[index].RootField.Utf8Name);
    }
}
