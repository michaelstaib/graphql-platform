using System.Collections.Concurrent;

namespace HotChocolate.Buffers;

[Collection(MemorySegmentTablePoolCollection.Name)]
public sealed class MemorySegmentTableTrackerPoolTests
{
    [Fact]
    public void Rent_Should_PreserveExclusiveOwnership_When_BucketGrowsConcurrently()
    {
        // arrange
        var bucket = new MemorySegmentTableTrackerPool.Bucket(trackerCapacity: 48, capacity: 4096);
        var active = new ConcurrentDictionary<MemorySegment[][], byte>(
            ReferenceEqualityComparer.Instance);
        var conflicts = 0;

        // act
        Parallel.For(0, 8, _ =>
        {
            for (var iteration = 0; iteration < 25; iteration++)
            {
                var trackers = new MemorySegment[400][][];

                for (var i = 0; i < trackers.Length; i++)
                {
                    trackers[i] = bucket.Rent() ?? new MemorySegment[48][];

                    if (!active.TryAdd(trackers[i], 0))
                    {
                        Interlocked.Increment(ref conflicts);
                    }
                }

                foreach (var tracker in trackers)
                {
                    active.TryRemove(tracker, out var __);
                    bucket.Return(tracker);
                }
            }
        });

        // assert
        Assert.Equal(0, conflicts);
        Assert.Empty(active);
    }

    [Fact]
    public void Return_Should_KeepEveryTracker_When_CountExceedsInitialSlots()
    {
        // arrange
        var trackers = RentTrackers(200);

        // act
        ReturnTrackers(trackers);
        var recycled = RentTrackers(200);

        // assert
        Assert.True(AreSameTrackers(trackers, recycled));
    }

    [Fact]
    public void Return_Should_DropTracker_When_BucketIsAtCapacity()
    {
        // arrange
        // the bucket retains 4096 trackers, so renting one more leaves it empty.
        var trackers = RentTrackers(4097);

        // act
        ReturnTrackers(trackers);
        var recycled = RentTrackers(4097);

        // assert
        Assert.True(AreSameTrackers(trackers.Take(4096), recycled.Take(4096)));
        Assert.NotSame(trackers[4096], recycled[4096]);
    }

    private static MemorySegment[][][] RentTrackers(int count)
    {
        var trackers = new MemorySegment[count][][];

        for (var i = 0; i < count; i++)
        {
            trackers[i] = MemorySegmentTableTrackerPool.Rent();
        }

        return trackers;
    }

    private static void ReturnTrackers(MemorySegment[][][] trackers)
    {
        foreach (var tracker in trackers)
        {
            MemorySegmentTableTrackerPool.Return(tracker, usedLength: 0);
        }
    }

    private static bool AreSameTrackers(
        IEnumerable<MemorySegment[][]> expected,
        IEnumerable<MemorySegment[][]> actual)
        => new HashSet<MemorySegment[][]>(expected, ReferenceEqualityComparer.Instance)
            .SetEquals(actual);
}
