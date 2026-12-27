namespace HotChocolate.Fusion.Text.Json;

internal struct PropertyLookupMemo
{
    public int LastSelectionSetId;
    public int PropertyRowIndex;
    public bool Valid;
    public bool Hit;
    public bool IsFlatList;
    public bool IsObjectField;
}
