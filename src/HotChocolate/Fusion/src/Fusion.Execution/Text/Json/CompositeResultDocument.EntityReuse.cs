namespace HotChocolate.Fusion.Text.Json;

public sealed partial class CompositeResultDocument
{
    /// <summary>
    /// Resolves the objects at <paramref name="cursors"/> to the first rows of objects that a
    /// selection set describes and writes one entry per cursor to <paramref name="objects"/>.
    /// </summary>
    /// <returns>
    /// <c>true</c> if every cursor refers to an object with a selection set; otherwise, <c>false</c>.
    /// </returns>
    internal bool TryGetSelectionSetObjects(ReadOnlySpan<int> cursors, Span<SelectionSetObject> objects)
    {
        objects = objects[..cursors.Length];

        for (var i = 0; i < cursors.Length; i++)
        {
            var startCursor = new Cursor(cursors[i]);
            var row = _metaDb.GetValue(ref startCursor);

            if (row.TokenType is not ElementTokenType.StartObject
                || row.OperationReferenceType is not OperationReferenceType.SelectionSet)
            {
                return false;
            }

            objects[i] = new SelectionSetObject(
                startCursor,
                row.OperationReferenceId,
                (row.Flags & ElementFlags.Invalidated) == ElementFlags.Invalidated);
        }

        return true;
    }

    /// <summary>
    /// The first row of an object that a selection set describes, the ID of that selection set,
    /// whether the object is invalidated and the producer that was found for the object.
    /// </summary>
    internal struct SelectionSetObject(Cursor startCursor, int selectionSetId, bool isInvalidated)
    {
        // The sign bit marks an invalidated object. Selection set IDs are never negative.
        private readonly int _idAndInvalidated =
            isInvalidated ? selectionSetId | int.MinValue : selectionSetId;

        public readonly Cursor StartCursor = startCursor;

        /// <summary>
        /// The index of the producer that fills the object, or <c>-1</c> if the object has no key.
        /// </summary>
        public int ProducerIndex;

        public readonly int SelectionSetId => _idAndInvalidated & int.MaxValue;

        public readonly bool IsInvalidated => _idAndInvalidated < 0;
    }
}
