using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using HotChocolate.Fusion.Text.Json;
using DbRow = HotChocolate.Fusion.Text.Json.CompositeResultDocument.DbRow;
using ElementFlags = HotChocolate.Fusion.Text.Json.CompositeResultDocument.ElementFlags;

namespace HotChocolate.Fusion.Execution.Nodes;

/// <summary>
/// The property name tokens of the objects of one selection set, in the order of their property
/// rows. A name token is a list separator, the quoted response name and a colon, and it is empty
/// for an internal selection and for a name that does not fit.
/// </summary>
internal static class PropertyNameTable
{
    /// <summary>
    /// The size of the table header in bytes.
    /// </summary>
    public const int HeaderSize = 8;

    /// <summary>
    /// The size of an entry in bytes.
    /// </summary>
    public const int EntrySize = TokenOffset + MinimizedJsonEmitter.BlockSize;

    /// <summary>
    /// The offset of the name token length within an entry.
    /// </summary>
    public const int LengthOffset = 4;

    /// <summary>
    /// The offset of the name token within an entry.
    /// </summary>
    public const int TokenOffset = 8;

    // A name token is read as one block that starts at the token or one byte after it.
    private const int Padding = 8;

    // The slot metadata of an entry without a name token. It has bits outside of
    // DbRow.PreserveSlotMask, so it never equals the slot metadata of a property row.
    private const int NoSlot = -1;

    /// <summary>
    /// Creates the table for <paramref name="selections"/> from the object template rows of
    /// their selection set.
    /// </summary>
    public static byte[] Create(ReadOnlySpan<Selection> selections, ReadOnlySpan<byte> templateRows)
    {
        var table = new byte[HeaderSize + (selections.Length * EntrySize) + Padding];
        var rowCount = selections.Length + 1;
        MemoryMarshal.Write(table, in rowCount);

        for (var i = 0; i < selections.Length; i++)
        {
            var entry = table.AsSpan(HeaderSize + (i * EntrySize), EntrySize);
            var propertyRow = templateRows.Slice((i + 1) * DbRow.Size, DbRow.Size);
            var selectionAndFlags = MemoryMarshal.Read<int>(propertyRow[DbRow.SelectionAndFlagsOffset..]);
            var name = selections[i].Utf8JsonPropertyName;
            var length = name.Length + 1;

            if (length <= MinimizedJsonEmitter.BlockSize
                && (DbRow.ReadFlags(selectionAndFlags) & (ElementFlags.IsInternal | ElementFlags.IsExcluded))
                    == ElementFlags.None)
            {
                MemoryMarshal.Write(entry, in selectionAndFlags);
                MemoryMarshal.Write(entry[LengthOffset..], in length);
                entry[TokenOffset] = (byte)',';
                name.CopyTo(entry[(TokenOffset + 1)..]);
            }
            else
            {
                MemoryMarshal.Write(entry, NoSlot);
            }
        }

        return table;
    }

    /// <summary>
    /// Gets the number of rows an object of the table's selection set spans, without its end row.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int GetRowCount(byte[] table)
        => Unsafe.ReadUnaligned<int>(ref MemoryMarshal.GetArrayDataReference(table));
}
