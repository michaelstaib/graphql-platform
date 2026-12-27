using System.Buffers;
#if NET10_0_OR_GREATER
using System.Runtime.InteropServices;
#endif
using static HotChocolate.Buffers.JsonMemoryEventSource;

namespace HotChocolate.Buffers;

/// <summary>
/// Manages the memory for storing JSON data.
/// </summary>
internal static class JsonMemory
{
    public const int BufferSize = 1 << 17;

    /// <summary>
    /// The size of the blocks that <see cref="RentArenaBlock"/> hands out.
    /// </summary>
    public const int ArenaBlockSize = 1 << 15;

    private static FixedSizeArrayPool s_pool =
        new FixedSizeArrayPool(
            FixedSizeArrayPoolKinds.JsonMemory,
            arraySize: BufferSize,
            [
                128,
                192,
                288,
                432,
                648,
                972,
                1458,
                2187,
                3281,
                4921,
                7381,
                11072,
                16608,
                24911,
                37367,
                56050,
                84076,
                126113,
                189170,
                283755,
                425633
            ],
            trimInterval: TimeSpan.FromMinutes(1),
            preAllocate: false);
    private static readonly FixedSizeArrayPool s_arenaBlockPool =
        new FixedSizeArrayPool(
            FixedSizeArrayPoolKinds.ArenaBlock,
            arraySize: ArenaBlockSize,
            [
                512,
                768,
                1152,
                1728,
                2592,
                3888,
                5832,
                8748,
                13124,
                19684,
                29524,
                44288,
                66432,
                99644,
                149468,
                224200,
                336304,
                504452,
                756680,
                1135020,
                1702532
            ],
            trimInterval: TimeSpan.FromMinutes(1),
            preAllocate: false);
    private static readonly ArrayPool<byte[]> s_chunkPool = ArrayPool<byte[]>.Shared;

    public static void Reconfigure(Func<FixedSizeArrayPool> factory)
    {
#if NET10_0_OR_GREATER
        ArgumentNullException.ThrowIfNull(factory);
#else
        if (factory is null)
        {
            throw new ArgumentNullException(nameof(factory));
        }
#endif

        var oldPool = Interlocked.Exchange(
            ref s_pool,
            factory() ?? throw new InvalidOperationException("The factory must create a valid pool."));
        oldPool.Dispose();
        Log.ReconfiguredPool();
    }

    public static byte[] Rent(JsonMemoryKind kind)
    {
        var buffer = s_pool.Rent();
        Log.BufferRented(kind, bufferCount: 1);
        return buffer;
    }

    /// <summary>
    /// Rents a block of <see cref="ArenaBlockSize"/> bytes. It is returned like any other buffer
    /// and abandoned with <see cref="AbandonArenaBlocks"/>.
    /// </summary>
    public static byte[] RentArenaBlock()
    {
        var block = s_arenaBlockPool.Rent();
        Log.BufferRented(JsonMemoryKind.Arena, bufferCount: 1);
        return block;
    }

    /// <summary>
    /// Rents a block like <see cref="RentArenaBlock"/> but raises no event. The caller reports the
    /// rental with <see cref="ReportArenaBlockRental"/>. The <paramref name="blockId"/> is
    /// <c>null</c> when the events of the pool are disabled.
    /// </summary>
    public static byte[] RentArenaBlockWithoutEvents(
        out int? blockId,
        out FixedSizeArrayPool.ArraySource source)
    {
        var block = s_arenaBlockPool.RentWithoutEvents(out source);
        blockId = FixedSizeArrayPoolEventSource.Log.IsEnabled() ? block.GetHashCode() : null;
        return block;
    }

    /// <summary>
    /// Raises the events of a rental that was made with <see cref="RentArenaBlockWithoutEvents"/>.
    /// The pool raises no event when the <paramref name="blockId"/> is <c>null</c>.
    /// </summary>
    public static void ReportArenaBlockRental(
        int? blockId,
        FixedSizeArrayPool.ArraySource source)
    {
        if (blockId is { } bufferId)
        {
            s_arenaBlockPool.ReportRental(bufferId, source);
        }

        Log.BufferRented(JsonMemoryKind.Arena, bufferCount: 1);
    }

    public static byte[][] RentRange(JsonMemoryKind kind, int requiredChunks)
    {
        var chunks = s_chunkPool.Rent(requiredChunks);

        for (var i = 0; i < requiredChunks; i++)
        {
            chunks[i] = s_pool.Rent();
        }

        Log.BufferReturned(kind, requiredChunks);
        return chunks;
    }

    public static void Return(JsonMemoryKind kind, byte[] chunk)
    {
        ReturnToPool(chunk);
        Log.BufferReturned(kind, 1);
    }

    public static void Return(JsonMemoryKind kind, byte[][] chunks, int usedChunks)
    {
#if NET10_0_OR_GREATER
        ArgumentNullException.ThrowIfNull(chunks);
#else
        if (chunks is null)
        {
            throw new ArgumentNullException(nameof(chunks));
        }
#endif

        foreach (var chunk in chunks.AsSpan(0, usedChunks))
        {
            ReturnToPool(chunk);
        }

        Log.BufferReturned(kind, usedChunks);
    }

    public static void Return(JsonMemoryKind kind, List<byte[]> chunks)
    {
#if NET10_0_OR_GREATER
        ArgumentNullException.ThrowIfNull(chunks);

        foreach (var chunk in CollectionsMarshal.AsSpan(chunks))
        {
            ReturnToPool(chunk);
        }
#else
        if (chunks is null)
        {
            throw new ArgumentNullException(nameof(chunks));
        }

        foreach (var chunk in chunks)
        {
            ReturnToPool(chunk);
        }
#endif

        Log.BufferReturned(kind, chunks.Count);
    }

    public static void Abandon(JsonMemoryKind kind, int count)
    {
        // The arrays are intentionally not returned to the pool: they may still be in use by
        // abandoned work, so they must not be handed to another renter. We only correct the
        // outstanding-buffer accounting and let the arrays be collected once their holders release
        // them.
        s_pool.Abandon(count);
        Log.BufferAbandoned(kind, count);
    }

    /// <summary>
    /// Abandons arena blocks like <see cref="Abandon"/> abandons buffers of
    /// <see cref="BufferSize"/> bytes.
    /// </summary>
    public static void AbandonArenaBlocks(int count)
    {
        s_arenaBlockPool.Abandon(count);
        Log.BufferAbandoned(JsonMemoryKind.Arena, count);
    }

    // The length of a buffer tells which pool it was rented from.
    private static void ReturnToPool(byte[] chunk)
    {
        var pool = chunk.Length == ArenaBlockSize ? s_arenaBlockPool : s_pool;
        pool.Return(chunk);
    }
}
