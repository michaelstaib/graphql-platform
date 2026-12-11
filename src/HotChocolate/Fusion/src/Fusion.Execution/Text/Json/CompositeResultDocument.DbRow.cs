using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace HotChocolate.Fusion.Text.Json;

public sealed partial class CompositeResultDocument
{
    [StructLayout(LayoutKind.Sequential)]
    internal readonly struct DbRow
    {
        public const int Size = 16;
        public const int UnknownSize = -1;

        // Byte offsets used by MetaDb's direct-read fast paths.
        internal const int ParentAndTypeOffset = 0;
        internal const int TokenTypeOffset = 3;
        internal const int SelectionAndFlagsOffset = 4;
        internal const int SizeOffset = 8;
        internal const int LocationOrRowsOffset = 12;

        // Bit layout of _parentAndType, low to high: Parent (24-bit cursor in bytes 0..2),
        // TokenType (8-bit slot in byte 3, values 0..15).
        internal const int ParentBitCount = 24;
        internal const int ParentMask = (1 << ParentBitCount) - 1;
        internal const int TokenTypeShift = ParentBitCount;
        internal const int TokenTypeBitCount = 4;
        internal const int TokenTypeMask = (1 << TokenTypeBitCount) - 1;

        // Bit layout of _selectionAndFlags, low to high: ReferenceId (OperationReferenceId or
        // SourceDocumentId; mutually exclusive), OperationReferenceType, Flags.
        internal const int OperationReferenceIdBitCount = 22;
        internal const int OperationReferenceIdMask = (1 << OperationReferenceIdBitCount) - 1;
        internal const int OperationReferenceTypeShift = OperationReferenceIdBitCount;
        internal const int OperationReferenceTypeMask = 0x03;
        internal const int FlagsShift = OperationReferenceTypeShift + 2;
        internal const int FlagsBitCount = 8;
        internal const int FlagsMask = 0xFF;
        internal const int MaxSourceDocumentId = OperationReferenceIdMask;

        // 24 bits parent cursor value (bytes 0..2) + 8-bit TokenType slot (byte 3)
        private readonly int _parentAndType;

        // 22 bits OperationReferenceId/SourceDocumentId + 2 bits OperationReferenceType + 8 bits Flags
        private readonly int _selectionAndFlags;

        // 1 bit HasComplexChildren (sign) + 31 bits SizeOrLength
        private readonly int _sizeOrLengthUnion;

        // 29 bits, either Location or NumberOfRows, depending on TokenType/Flags
        private readonly int _locationOrRows;

        public DbRow(
            ElementTokenType tokenType,
            int location = 0,
            int sizeOrLength = 0,
            int sourceDocumentId = 0,
            int parentRow = 0,
            int operationReferenceId = 0,
            OperationReferenceType operationReferenceType = OperationReferenceType.None,
            int numberOfRows = 0,
            ElementFlags flags = ElementFlags.None)
        {
            Debug.Assert((byte)tokenType < 16);
            Debug.Assert(location is >= 0 and <= 0x1FFFFFFF); // 29 bits
            Debug.Assert(sizeOrLength >= UnknownSize);
            Debug.Assert(sourceDocumentId is >= 0 and <= MaxSourceDocumentId);
            Debug.Assert(parentRow is >= 0 and <= ParentMask); // 26 bits (cursor value)
            Debug.Assert(operationReferenceId is >= 0 and <= OperationReferenceIdMask); // 22 bits
            Debug.Assert(sourceDocumentId == 0 || operationReferenceId == 0);
            Debug.Assert(numberOfRows is >= 0 and <= 0x1FFFFFFF); // 29 bits
            Debug.Assert((byte)operationReferenceType <= OperationReferenceTypeMask); // 2 bits
            Debug.Assert((int)flags is >= 0 and <= FlagsMask);
            Debug.Assert(Unsafe.SizeOf<DbRow>() == Size);

            var locationOrRows = location != 0 ? location : numberOfRows;
            var referenceId = sourceDocumentId != 0 ? sourceDocumentId : operationReferenceId;

            _parentAndType = PackParentAndType(parentRow, tokenType);
            _selectionAndFlags = referenceId
                | ((int)operationReferenceType << OperationReferenceTypeShift)
                | (((int)flags & FlagsMask) << FlagsShift);
            _sizeOrLengthUnion = sizeOrLength;
            _locationOrRows = locationOrRows & 0x1FFFFFFF;
        }

        /// <summary>
        /// Element token type (includes Reference for composition).
        /// </summary>
        /// <remarks>
        /// 4 bits = 16 possible values
        /// </remarks>
        public ElementTokenType TokenType => ReadTokenType(_parentAndType);

        /// <summary>
        /// Operation reference type indicating the type of GraphQL operation element.
        /// </summary>
        /// <remarks>
        /// 2 bits = 4 possible values
        /// </remarks>
        public OperationReferenceType OperationReferenceType
            => (OperationReferenceType)(
                (_selectionAndFlags >>> OperationReferenceTypeShift) & OperationReferenceTypeMask);

        /// <summary>
        /// Byte offset in source data, or the packed cursor value of the target row for references.
        /// </summary>
        /// <remarks>
        /// 29 bits
        /// </remarks>
        public int Location => _locationOrRows & 0x1FFFFFFF;

        /// <summary>
        /// Length of data in JSON payload, number of elements if array or number of properties in an object.
        /// </summary>
        /// <remarks>
        /// 31 bits = 2GB limit
        /// </remarks>
        public int SizeOrLength => _sizeOrLengthUnion & int.MaxValue;

        /// <summary>
        /// String/PropertyName: Unescaping required.
        /// </summary>
        public bool HasComplexChildren => _sizeOrLengthUnion < 0;

        /// <summary>
        /// Specifies if a size for the item has not been set.
        /// </summary>
        public bool IsUnknownSize => _sizeOrLengthUnion == UnknownSize;

        /// <summary>
        /// Number of metadb rows this element spans.
        /// </summary>
        /// <remarks>
        /// 29 bits
        /// </remarks>
        public int NumberOfRows => _locationOrRows & 0x1FFFFFFF;

        /// <summary>
        /// Which source JSON document contains the data.
        /// </summary>
        /// <remarks>
        /// 22 bits = 4M documents
        /// </remarks>
        public int SourceDocumentId
            => OperationReferenceType == OperationReferenceType.None
                ? ReadSourceDocumentId(_selectionAndFlags)
                : 0;

        /// <summary>
        /// Packed cursor value of the parent element, used for navigation and null propagation.
        /// </summary>
        /// <remarks>
        /// 24 bits
        /// </remarks>
        public int Parent => _parentAndType & ParentMask;

        /// <summary>
        /// Reference to GraphQL selection set or selection metadata.
        /// </summary>
        /// <remarks>
        /// 22 bits = 4M selections
        /// </remarks>
        public int OperationReferenceId => _selectionAndFlags & OperationReferenceIdMask;

        /// <summary>
        /// Element metadata flags.
        /// </summary>
        /// <remarks>
        /// 8 bits = 256 combinations
        /// </remarks>
        public ElementFlags Flags
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => (ElementFlags)((_selectionAndFlags >>> FlagsShift) & FlagsMask);
        }

        public bool IsNullMarker
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => (Flags & ElementFlags.NullMarker) is ElementFlags.NullMarker;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static int PackParentAndType(int parentRow, ElementTokenType tokenType)
            => (parentRow & ParentMask) | ((int)tokenType << TokenTypeShift);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static ElementTokenType ReadTokenType(int parentAndType)
            => (ElementTokenType)(parentAndType >>> TokenTypeShift);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static ElementTokenType ReadTokenType(ref byte row)
            => BitConverter.IsLittleEndian
                ? (ElementTokenType)Unsafe.Add(ref row, TokenTypeOffset)
                : ReadTokenType(Unsafe.ReadUnaligned<int>(ref row));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void WriteTokenType(ref byte row, ElementTokenType tokenType)
        {
            if (BitConverter.IsLittleEndian)
            {
                Unsafe.Add(ref row, TokenTypeOffset) = (byte)tokenType;
            }
            else
            {
                var existingParent = Unsafe.ReadUnaligned<int>(ref row) & ParentMask;
                Unsafe.WriteUnaligned(ref row, PackParentAndType(existingParent, tokenType));
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static int ReadOperationReferenceId(int selectionAndFlags)
            => selectionAndFlags & OperationReferenceIdMask;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static OperationReferenceType ReadOperationReferenceType(int selectionAndFlags)
            => (OperationReferenceType)(
                (selectionAndFlags >>> OperationReferenceTypeShift) & OperationReferenceTypeMask);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static int ReadSourceDocumentId(int selectionAndFlags)
            => selectionAndFlags & OperationReferenceIdMask;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static int ReadLocationOrRows(int locationOrRows)
            => locationOrRows & 0x1FFFFFFF;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static int ReadSizeOrLength(int sizeOrLength)
            => sizeOrLength & int.MaxValue;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static ElementFlags ReadFlags(int selectionAndFlags)
            => (ElementFlags)((selectionAndFlags >>> FlagsShift) & FlagsMask);

        /// <summary>
        /// True for primitive JSON values (strings, numbers, booleans, null).
        /// </summary>
        public bool IsSimpleValue => TokenType is >= ElementTokenType.PropertyName and <= ElementTokenType.Null;
    }

    internal enum OperationReferenceType : byte
    {
        None = 0,
        SelectionSet = 1,
        Selection = 2
    }

    [Flags]
    internal enum ElementFlags : byte
    {
        None = 0,
        Invalidated = 1,
        SourceResult = 2,
        IsNullable = 4,
        IsRoot = 8,
        IsInternal = 16,
        IsExcluded = 32,
        IsEnumValue = 64,
        NullMarker = 128
    }
}
