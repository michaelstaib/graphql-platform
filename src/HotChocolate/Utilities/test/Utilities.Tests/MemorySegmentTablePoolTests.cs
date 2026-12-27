using System.Collections.Concurrent;

namespace HotChocolate.Buffers;

[Collection(MemorySegmentTablePoolCollection.Name)]
public sealed class MemorySegmentTablePoolTests
{
    [Fact]
    public void Rent_Should_RoundUpToBucketLength_When_BelowSmallestBucket()
    {
        // arrange & act
        // a metadata table asks for 9 entries; it must round up to the smallest bucket length of 16.
        var table = MemorySegmentTablePool.Rent(9);

        // assert
        Assert.Equal(16, table.Length);
    }

    [Fact]
    public void Rent_Should_RoundUpToNextPowerOfTwo_When_Odd()
    {
        // arrange & act
        var table = MemorySegmentTablePool.Rent(40);

        // assert
        Assert.Equal(64, table.Length);
    }

    [Fact]
    public void Rent_Should_ReturnRecycledTable_When_PreviouslyReturned()
    {
        // arrange
        // a bucket recycles in LIFO order, so the table just returned is the next one handed out.
        var table = MemorySegmentTablePool.Rent(16);
        MemorySegmentTablePool.Return(table);

        // act
        var recycled = MemorySegmentTablePool.Rent(16);

        // assert
        Assert.Same(table, recycled);
    }

    [Fact]
    public void Return_Should_ClearTable_When_Returned()
    {
        // arrange
        // a returned table must not keep a page alive, so its entries are cleared before parking.
        var table = MemorySegmentTablePool.Rent(16);
        table[0] = new MemorySegment(new byte[8], 0, 8);

        // act
        MemorySegmentTablePool.Return(table);
        var recycled = MemorySegmentTablePool.Rent(16);

        // assert
        Assert.Same(table, recycled);
        Assert.Null(recycled[0].Buffer);
    }

    [Fact]
    public void Rent_Should_ReturnClearedTable_When_ReusingFallbackTable()
    {
        // arrange
        // 256 is above the largest bucket length of 128, so the private fallback pool serves it.
        var table = MemorySegmentTablePool.Rent(256);
        Array.Fill(table, new MemorySegment(new byte[8], 1, 2));
        MemorySegmentTablePool.Return(table);

        // act
        var recycled = MemorySegmentTablePool.Rent(256);

        try
        {
            // assert
            Assert.True(recycled.Length >= 256);
            Assert.Same(table, recycled);
            Assert.All(
                recycled,
                static segment =>
                {
                    Assert.Null(segment.Buffer);
                    Assert.Equal(0, segment.Offset);
                    Assert.Equal(0, segment.Length);
                });
        }
        finally
        {
            MemorySegmentTablePool.Return(recycled);
        }
    }

    [Fact]
    public void ReturnBatch_Should_ClearAndRecycleTables_AcrossBucketSizes()
    {
        // arrange
        var table16A = MemorySegmentTablePool.Rent(16);
        var table16B = MemorySegmentTablePool.Rent(16);
        var table64 = MemorySegmentTablePool.Rent(64);
        var table128 = MemorySegmentTablePool.Rent(128);

        table16A[0] = new MemorySegment(new byte[8], 0, 8);
        table16B[0] = new MemorySegment(new byte[8], 0, 8);
        table64[0] = new MemorySegment(new byte[8], 0, 8);
        table128[0] = new MemorySegment(new byte[8], 0, 8);

        // act
        MemorySegmentTablePool.ReturnBatch([table16A, table16B, table64, table128]);

        var recycled16B = MemorySegmentTablePool.Rent(16);
        var recycled16A = MemorySegmentTablePool.Rent(16);
        var recycled64 = MemorySegmentTablePool.Rent(64);
        var recycled128 = MemorySegmentTablePool.Rent(128);

        try
        {
            // assert
            AssertClearedAndSame(table16B, recycled16B);
            AssertClearedAndSame(table16A, recycled16A);
            AssertClearedAndSame(table64, recycled64);
            AssertClearedAndSame(table128, recycled128);
        }
        finally
        {
            MemorySegmentTablePool.ReturnBatch([recycled16B, recycled16A, recycled64, recycled128]);
        }
    }

    [Fact]
    public void ReturnBatch_Should_ClearAndRecycleFallbackTables()
    {
        // arrange
        var table = MemorySegmentTablePool.Rent(256);
        Array.Fill(table, new MemorySegment(new byte[8], 1, 2));

        // act
        MemorySegmentTablePool.ReturnBatch([table]);
        var recycled = MemorySegmentTablePool.Rent(256);

        try
        {
            // assert
            Assert.Same(table, recycled);
            Assert.All(
                recycled,
                static segment =>
                {
                    Assert.Null(segment.Buffer);
                    Assert.Equal(0, segment.Offset);
                    Assert.Equal(0, segment.Length);
                });
        }
        finally
        {
            MemorySegmentTablePool.Return(recycled);
        }
    }

    [Fact]
    public void ReturnBatch_Should_ClearAndRecycleTables_When_AllTablesShareOneBucket()
    {
        // arrange
        var tableA = MemorySegmentTablePool.Rent(32);
        var tableB = MemorySegmentTablePool.Rent(32);
        var tableC = MemorySegmentTablePool.Rent(32);
        tableA[0] = new MemorySegment(new byte[8], 0, 8);
        tableB[0] = new MemorySegment(new byte[8], 0, 8);
        tableC[0] = new MemorySegment(new byte[8], 0, 8);

        // act
        MemorySegmentTablePool.ReturnBatch([tableA, tableB, tableC]);
        var recycledC = MemorySegmentTablePool.Rent(32);
        var recycledB = MemorySegmentTablePool.Rent(32);
        var recycledA = MemorySegmentTablePool.Rent(32);

        try
        {
            // assert
            AssertClearedAndSame(tableC, recycledC);
            AssertClearedAndSame(tableB, recycledB);
            AssertClearedAndSame(tableA, recycledA);
        }
        finally
        {
            MemorySegmentTablePool.ReturnBatch([recycledC, recycledB, recycledA]);
        }
    }

    [Fact]
    public void ReturnBatch_Should_ClearAndRecycleTables_When_BatchExceedsInlineCapacity()
    {
        // arrange
        var tables = new MemorySegment[20][];

        for (var i = 0; i < tables.Length; i++)
        {
            tables[i] = MemorySegmentTablePool.Rent(i % 2 == 0 ? 16 : 64);
            tables[i][0] = new MemorySegment(new byte[8], 0, 8);
        }

        // act
        MemorySegmentTablePool.ReturnBatch(tables);
        var recycled = new MemorySegment[20][];

        for (var i = 0; i < recycled.Length; i++)
        {
            recycled[i] = MemorySegmentTablePool.Rent(i % 2 == 0 ? 16 : 64);
        }

        try
        {
            // assert
            Assert.All(recycled, static table => Assert.Null(table[0].Buffer));
        }
        finally
        {
            MemorySegmentTablePool.ReturnBatch(recycled);
        }
    }

    [Fact]
    public void Return_Should_KeepEveryTable_When_CountExceedsInitialSlots()
    {
        // arrange
        var tables = RentTables(length: 32, count: 200);

        // act
        foreach (var table in tables)
        {
            MemorySegmentTablePool.Return(table);
        }

        var recycled = RentTables(length: 32, count: 200);

        // assert
        Assert.True(AreSameTables(tables, recycled));
    }

    [Fact]
    public void ReturnBatch_Should_KeepEveryTable_When_BatchExceedsInitialSlots()
    {
        // arrange
        var tables = RentTables(length: 128, count: 1000);

        // act
        MemorySegmentTablePool.ReturnBatch(tables);
        var recycled = RentTables(length: 128, count: 1000);

        // assert
        Assert.True(AreSameTables(tables, recycled));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Return_Should_DropTable_When_BucketIsAtCapacity(bool batch)
    {
        // arrange
        // a bucket retains 4096 tables, so renting one more leaves it empty.
        var tables = RentTables(length: 64, count: 4097);

        // act
        if (batch)
        {
            MemorySegmentTablePool.ReturnBatch(tables);
        }
        else
        {
            foreach (var table in tables)
            {
                MemorySegmentTablePool.Return(table);
            }
        }

        var recycled = RentTables(length: 64, count: 4097);

        // assert
        Assert.True(AreSameTables(tables.Take(4096), recycled.Take(4096)));
        Assert.NotSame(tables[4096], recycled[4096]);
    }

    [Fact]
    public void Rent_Should_PreserveExclusiveOwnership_When_BucketGrowsConcurrently()
    {
        // arrange
        var active = new ConcurrentDictionary<MemorySegment[], byte>(
            ReferenceEqualityComparer.Instance);
        var conflicts = 0;

        // act
        Parallel.For(0, 8, _ =>
        {
            for (var iteration = 0; iteration < 25; iteration++)
            {
                var tables = RentTables(length: 16, count: 400);

                foreach (var table in tables)
                {
                    if (!active.TryAdd(table, 0))
                    {
                        Interlocked.Increment(ref conflicts);
                    }
                }

                foreach (var table in tables)
                {
                    active.TryRemove(table, out var __);
                    MemorySegmentTablePool.Return(table);
                }
            }
        });

        // assert
        Assert.Equal(0, conflicts);
        Assert.Empty(active);
    }

    private static MemorySegment[][] RentTables(int length, int count)
    {
        var tables = new MemorySegment[count][];

        for (var i = 0; i < count; i++)
        {
            tables[i] = MemorySegmentTablePool.Rent(length);
        }

        return tables;
    }

    private static bool AreSameTables(
        IEnumerable<MemorySegment[]> expected,
        IEnumerable<MemorySegment[]> actual)
        => new HashSet<MemorySegment[]>(expected, ReferenceEqualityComparer.Instance)
            .SetEquals(actual);

    private static void AssertClearedAndSame(MemorySegment[] expected, MemorySegment[] actual)
    {
        Assert.Same(expected, actual);
        Assert.Null(actual[0].Buffer);
        Assert.Equal(0, actual[0].Offset);
        Assert.Equal(0, actual[0].Length);
    }
}
