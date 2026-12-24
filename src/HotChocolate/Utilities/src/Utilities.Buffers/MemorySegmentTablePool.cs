using System.Buffers;
using System.Diagnostics;
#if NET10_0_OR_GREATER
using System.Numerics;
#endif
using static HotChocolate.Buffers.MemoryArenaEventSource;

namespace HotChocolate.Buffers;

/// <summary>
/// Pools the <see cref="MemorySegment"/>[] tables that arenas rent to track their segments, keyed by
/// length. It keeps enough of each length to cover the tables in use at once, so renting after a
/// return does not allocate.
/// </summary>
internal static class MemorySegmentTablePool
{
    // The smallest and largest bucketed table lengths. Both are powers of two. The two hot lengths
    // proven by the trace are 16 and 64; the neighbors are covered so a slightly larger or smaller
    // rent still lands in a bucket instead of the fallback pool.
    private const int MinLength = 16;
    private const int MaxLength = 128;

    // The number of tables a single bucket retains. The live working set per hot length is on the
    // order of a thousand across concurrent scopes, so each bucket is sized well above that to keep
    // returns from being dropped.
    private const int BucketCapacity = 4096;

    // The number of slots a bucket starts with. The slots double on demand up to the capacity.
    private const int InitialSlotCount = 64;

    // The first bucket index. Bucket i holds tables of length (MinLength << i).
    private static readonly Bucket[] s_buckets = CreateBuckets();
    private static readonly ArrayPool<MemorySegment> s_fallbackPool = ArrayPool<MemorySegment>.Create();
    private static readonly ArrayPool<MemorySegment[]> s_batchGroupPool =
        ArrayPool<MemorySegment[]>.Shared;

    private static Bucket[] CreateBuckets()
    {
        var count = BucketIndex(MaxLength) + 1;
        var buckets = new Bucket[count];

        for (var i = 0; i < count; i++)
        {
            buckets[i] = new Bucket(MinLength << i, BucketCapacity);
        }

        return buckets;
    }

    /// <summary>
    /// Rents a <see cref="MemorySegment"/> table of at least <paramref name="minLength"/> entries.
    /// </summary>
    /// <param name="minLength">The minimum number of entries the table must hold.</param>
    /// <returns>A table of at least <paramref name="minLength"/> entries.</returns>
    public static MemorySegment[] Rent(int minLength)
    {
        if (minLength > MaxLength)
        {
            return s_fallbackPool.Rent(minLength);
        }

        var length = RoundUpToBucketLength(minLength);
        Debug.Assert(
            length >= MinLength && length <= MaxLength,
            "The rounded length must be within the bucket range.");

        var bucket = s_buckets[BucketIndex(length)];
        var table = bucket.Rent();

        if (table is null)
        {
            table = new MemorySegment[length];

            var log = Log;
            if (log.IsEnabled())
            {
                log.TableAllocated(length);
            }
        }

        return table;
    }

    /// <summary>
    /// Returns a table to the pool, cleared first so it no longer references any page.
    /// </summary>
    /// <param name="table">The table to return.</param>
    public static void Return(MemorySegment[] table)
    {
        var length = table.Length;

        if (length < MinLength || length > MaxLength || !IsPowerOfTwo(length))
        {
            // A table the bucketed range does not cover goes back to the private fallback pool,
            // cleared so it does not pin any page.
            s_fallbackPool.Return(table, clearArray: true);
            return;
        }

        ClearTable(table);
        s_buckets[BucketIndex(length)].Return(table);
    }

    /// <summary>
    /// Returns several tables to the pool, taking the return lock once per distinct bucket.
    /// </summary>
    /// <param name="tables">The tables to return.</param>
    public static void ReturnBatch(ReadOnlySpan<MemorySegment[]> tables)
    {
        if (tables.IsEmpty)
        {
            return;
        }

        if (tables.Length == 1)
        {
            Return(tables[0]);
            return;
        }

        var bucketedCount = 0;
        var firstBucketIndex = -1;
        var allSameBucket = true;
        var touchedBucketsMask = 0u;
        MemorySegment[]? singleTable = null;

        for (var i = 0; i < tables.Length; i++)
        {
            var table = tables[i];
            var length = table.Length;

            if (length >= MinLength && length <= MaxLength && IsPowerOfTwo(length))
            {
                ClearTable(table);
                var bucketIndex = BucketIndex(length);
                touchedBucketsMask |= 1u << bucketIndex;

                if (firstBucketIndex < 0)
                {
                    firstBucketIndex = bucketIndex;
                    singleTable = table;
                }
                else if (bucketIndex != firstBucketIndex)
                {
                    allSameBucket = false;
                }

                bucketedCount++;
            }
            else
            {
                allSameBucket = false;
                s_fallbackPool.Return(table, clearArray: true);
            }
        }

        if (bucketedCount == 0)
        {
            return;
        }

        if (bucketedCount == 1)
        {
            s_buckets[firstBucketIndex].Return(singleTable!);
            return;
        }

        if (allSameBucket)
        {
            s_buckets[firstBucketIndex].ReturnMany(tables);
            return;
        }

#if NET8_0_OR_GREATER
        if (bucketedCount <= SmallBatchCapacity)
        {
            SmallTableBatch inlineBatch = default;
            Span<MemorySegment[]> groupedInline = inlineBatch;
            ReturnGrouped(tables, groupedInline, touchedBucketsMask);
            return;
        }
#endif

        var grouped = s_batchGroupPool.Rent(bucketedCount);

        try
        {
            ReturnGrouped(tables, grouped, touchedBucketsMask);
        }
        finally
        {
            Array.Clear(grouped, 0, bucketedCount);
            s_batchGroupPool.Return(grouped);
        }
    }

    private static void ReturnGrouped(
        ReadOnlySpan<MemorySegment[]> tables,
        Span<MemorySegment[]> grouped,
        uint touchedBucketsMask)
    {
        var groupedCount = 0;

        while (touchedBucketsMask != 0)
        {
#if NET8_0_OR_GREATER
            var bucketIndex = BitOperations.TrailingZeroCount(touchedBucketsMask);
#else
            var bucketIndex = TrailingZeroCountFallback(touchedBucketsMask);
#endif
            touchedBucketsMask &= touchedBucketsMask - 1;
            var bucketLength = MinLength << bucketIndex;
            var start = groupedCount;

            for (var i = 0; i < tables.Length; i++)
            {
                var table = tables[i];

                if (table.Length == bucketLength)
                {
                    grouped[groupedCount++] = table;
                }
            }

            var count = groupedCount - start;

            if (count == 1)
            {
                s_buckets[bucketIndex].Return(grouped[start]);
            }
            else if (count > 1)
            {
                s_buckets[bucketIndex].ReturnMany(grouped.Slice(start, count));
            }
        }
    }

    private static void ClearTable(MemorySegment[] table)
        => Array.Clear(table, 0, table.Length);

#if NET8_0_OR_GREATER
    private const int SmallBatchCapacity = 16;

    [System.Runtime.CompilerServices.InlineArray(SmallBatchCapacity)]
    private struct SmallTableBatch
    {
#pragma warning disable CS0169, IDE0044, IDE0051
        private MemorySegment[] _element0;
#pragma warning restore CS0169, IDE0044, IDE0051
    }
#else
    private static int TrailingZeroCountFallback(uint value)
    {
        var index = 0;

        while ((value & 1u) == 0)
        {
            value >>= 1;
            index++;
        }

        return index;
    }
#endif

    private static int RoundUpToBucketLength(int minLength)
    {
        if (minLength <= MinLength)
        {
            return MinLength;
        }

#if NET10_0_OR_GREATER
        return (int)BitOperations.RoundUpToPowerOf2((uint)minLength);
#else
        var value = (uint)(minLength - 1);
        value |= value >> 1;
        value |= value >> 2;
        value |= value >> 4;
        value |= value >> 8;
        value |= value >> 16;
        return (int)(value + 1);
#endif
    }

    private static bool IsPowerOfTwo(int value) => (value & (value - 1)) == 0;

    // The index of the bucket that holds tables of the given power-of-two length.
    private static int BucketIndex(int length)
    {
#if NET10_0_OR_GREATER
        return BitOperations.TrailingZeroCount(length) - BitOperations.TrailingZeroCount(MinLength);
#else
        var index = 0;
        var current = length;
        while (current > MinLength)
        {
            current >>= 1;
            index++;
        }
        return index;
#endif
    }

    // A bounded LIFO stack of tables of one fixed length. Modelled on FixedSizeArrayPool.Bucket: a
    // single SpinLock guards a slot array, slots are filled lazily, and a rent on an empty bucket
    // returns null so the caller can allocate and record the miss.
    private sealed class Bucket
    {
        private readonly int _tableLength;
        private readonly int _capacity;
        private MemorySegment[]?[] _tables;
        private SpinLock _lock;
        private int _index;

        public Bucket(int tableLength, int capacity)
        {
            Debug.Assert(tableLength > 0, "Table length must be positive.");
            Debug.Assert(capacity >= InitialSlotCount);

            _tableLength = tableLength;
            _capacity = capacity;
            _tables = new MemorySegment[InitialSlotCount][];
            _lock = new SpinLock(Debugger.IsAttached);
            _index = 0;
        }

        public MemorySegment[]? Rent()
        {
            MemorySegment[]? table = null;
            var lockTaken = false;

            try
            {
                _lock.Enter(ref lockTaken);

                if (_index > 0)
                {
                    table = _tables[--_index];
                    _tables[_index] = null;
                }
            }
            finally
            {
                if (lockTaken)
                {
                    _lock.Exit(false);
                }
            }

            return table;
        }

        public void Return(MemorySegment[] table)
        {
            Debug.Assert(
                table.Length == _tableLength,
                "A table returned to a bucket must match the bucket length.");

            var lockTaken = false;
            var dropped = false;

            try
            {
                _lock.Enter(ref lockTaken);

                if (_index < _tables.Length || TryGrow())
                {
                    _tables[_index++] = table;
                }
                else
                {
                    // The bucket is full, so the table is dropped on the floor for the GC. The bucket
                    // is sized above the live working set, so this is not expected in steady state; a
                    // drop recorded after warmup means the bucket is undersized for the load.
                    dropped = true;
                }
            }
            finally
            {
                if (lockTaken)
                {
                    _lock.Exit(false);
                }
            }

            if (dropped)
            {
                var log = Log;
                if (log.IsEnabled())
                {
                    log.TableDropped(_tableLength);
                }
            }
        }

        public void ReturnMany(ReadOnlySpan<MemorySegment[]> tables)
        {
            var lockTaken = false;
            var dropped = 0;

            try
            {
                _lock.Enter(ref lockTaken);

                for (var i = 0; i < tables.Length; i++)
                {
                    var table = tables[i];
                    Debug.Assert(
                        table.Length == _tableLength,
                        "A table returned to a bucket must match the bucket length.");

                    if (_index < _tables.Length || TryGrow())
                    {
                        _tables[_index++] = table;
                    }
                    else
                    {
                        dropped++;
                    }
                }
            }
            finally
            {
                if (lockTaken)
                {
                    _lock.Exit(false);
                }
            }

            if (dropped > 0)
            {
                var log = Log;
                if (log.IsEnabled())
                {
                    for (var i = 0; i < dropped; i++)
                    {
                        log.TableDropped(_tableLength);
                    }
                }
            }
        }

        // Doubles the slots and returns false when the bucket is at its capacity. The caller must
        // hold the lock.
        private bool TryGrow()
        {
            if (_tables.Length >= _capacity)
            {
                return false;
            }

            Array.Resize(ref _tables, Math.Min(_tables.Length * 2, _capacity));
            return true;
        }
    }
}
