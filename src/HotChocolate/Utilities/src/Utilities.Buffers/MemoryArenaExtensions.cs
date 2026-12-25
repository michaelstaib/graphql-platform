namespace HotChocolate.Buffers;

internal static class MemoryArenaExtensions
{
    /// <summary>
    /// Rents a slab of <paramref name="size"/> bytes that can lie on another page than the slabs
    /// rented before and after it. An arena that is not a <see cref="MemoryArena"/> rents it with
    /// <see cref="IMemoryArena.Rent(int)"/>.
    /// </summary>
    public static MemorySegment RentDetached(this IMemoryArena arena, int size)
        => arena is MemoryArena memoryArena
            ? memoryArena.RentDetached(size)
            : arena.Rent(size);
}
