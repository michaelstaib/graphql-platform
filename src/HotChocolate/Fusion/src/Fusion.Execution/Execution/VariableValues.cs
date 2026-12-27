using HotChocolate.Fusion.Execution.Results;
using HotChocolate.Fusion.Text.Json;

namespace HotChocolate.Fusion.Execution;

public readonly record struct VariableValues(CompactPath Path, JsonSegment Values)
{
    private readonly CompactPath _path = Path;

    /// <summary>
    /// Gets the primary path in the composite result for this variable value set.
    /// </summary>
    public CompactPath Path
    {
        get => PathSource is null ? _path : PathSource.CreatePath(PathCursor);
        init
        {
            _path = value;
            PathSource = null;
            PathCursor = 0;
        }
    }

    /// <summary>
    /// Gets the source that creates <see cref="Path"/> from <see cref="PathCursor"/> when it is
    /// read, or <c>null</c> when the path already exists.
    /// </summary>
    internal TargetCursorPathSource? PathSource { get; init; }

    /// <summary>
    /// Gets the cursor of the target element in the result document of <see cref="PathSource"/>.
    /// </summary>
    internal int PathCursor { get; init; }

    internal CompactPath RawPath => _path;

    public bool IsEmpty => Values.IsEmpty;

    /// <summary>
    /// Gets the additional paths that share the same variable values as the primary <see cref="Path"/>.
    /// </summary>
    public CompactPathSegment AdditionalPaths { get; init; }

    public static VariableValues Empty => default;

    /// <inheritdoc />
    public bool Equals(VariableValues other)
    {
        if (!Values.Equals(other.Values) || !AdditionalPaths.Equals(other.AdditionalPaths))
        {
            return false;
        }

        if (PathSource is not null && ReferenceEquals(PathSource, other.PathSource))
        {
            return PathCursor == other.PathCursor;
        }

        return Path.Equals(other.Path);
    }

    /// <inheritdoc />
    public override int GetHashCode()
        => HashCode.Combine(Path, Values, AdditionalPaths);

    /// <summary>
    /// Returns a string with the path of this entry if it exists, or with its cursor otherwise.
    /// </summary>
    public override string ToString()
        => PathSource is null
            ? $"VariableValues {{ Path = {_path}, Values = {Values}, AdditionalPaths = {AdditionalPaths} }}"
            : $"VariableValues {{ PathCursor = {PathCursor}, Values = {Values}, AdditionalPaths = {AdditionalPaths} }}";
}
