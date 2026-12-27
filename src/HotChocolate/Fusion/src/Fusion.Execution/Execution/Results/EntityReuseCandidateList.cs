using HotChocolate.Execution;

namespace HotChocolate.Fusion.Execution.Results;

/// <summary>
/// Describes where in the composite result a lookup may find entities it would otherwise
/// fetch from the source schema.
/// </summary>
internal sealed class EntityReuseCandidateList(
    SelectionPath[] paths,
    string[] responseNames,
    string[] keyResponseNames,
    EntityReuseLayout[] layouts)
{
    /// <summary>
    /// Gets the result paths of entities that may hold every field the lookup selects.
    /// </summary>
    public ReadOnlySpan<SelectionPath> Paths => paths;

    /// <summary>
    /// Gets the response names of the leaf fields the lookup selects.
    /// </summary>
    public ReadOnlySpan<string> ResponseNames => responseNames;

    /// <summary>
    /// Gets the response names of the key fields that identify the entities of the lookup.
    /// </summary>
    public ReadOnlySpan<string> KeyResponseNames => keyResponseNames;

    /// <summary>
    /// Gets the row layouts of the selection sets of the targets and of the entities at
    /// <see cref="Paths"/>, or an empty span if the entities cannot be matched by their raw
    /// key values.
    /// </summary>
    public ReadOnlySpan<EntityReuseLayout> Layouts => layouts;

    /// <summary>
    /// Gets the candidates of an earlier lookup of the same targets, or <c>null</c>. Targets that
    /// the earlier lookup fills from one entity have equal keys in this lookup until a value of
    /// the result is replaced.
    /// </summary>
    public EntityReuseCandidateList? PreviousLookup { get; private set; }

    /// <summary>
    /// Gets a value indicating whether this is the <see cref="PreviousLookup"/> of another lookup.
    /// </summary>
    public bool IsPreviousLookup { get; private set; }

    /// <summary>
    /// Sets <paramref name="previousLookup"/> as the <see cref="PreviousLookup"/> of this lookup.
    /// </summary>
    public void LinkTo(EntityReuseCandidateList previousLookup)
    {
        PreviousLookup = previousLookup;
        previousLookup.IsPreviousLookup = true;
    }
}
