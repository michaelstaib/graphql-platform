namespace HotChocolate.Fusion.Text.Json;

/// <summary>
/// The sizes of the chunks of a result document by chunk index.
/// </summary>
internal static class ChunkSchedule
{
    /// <summary>
    /// The maximum chunk size used for the constant tail.
    /// </summary>
    public const ChunkSize MaxChunkSize = ChunkSize.Size64K;

    /// <summary>
    /// The index of the first chunk of the constant tail. This chunk and every later chunk has
    /// the size <see cref="MaxChunkSize"/>.
    /// </summary>
    public const int RampLength = 20;

    private const int First16K = (int)ChunkSize.Size16K;
    private const int First32K = 12;

    /// <summary>
    /// Gets the chunk size of the chunk at the given index.
    /// </summary>
    /// <remarks>
    /// The sizes are 1, 2, 4 and 8 KB, eight chunks of 16 KB, eight of 32 KB, and 64 KB
    /// from the chunk at <see cref="RampLength"/> on.
    /// </remarks>
    public static ChunkSize SizeFor(int chunkIndex)
    {
        if (chunkIndex < First16K)
        {
            return (ChunkSize)chunkIndex;
        }

        if (chunkIndex < First32K)
        {
            return ChunkSize.Size16K;
        }

        return chunkIndex < RampLength ? ChunkSize.Size32K : MaxChunkSize;
    }
}
