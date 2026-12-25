using System.Collections.Concurrent;
using System.Diagnostics.Tracing;
using System.Runtime.CompilerServices;

namespace HotChocolate.Buffers;

[Collection(MemorySegmentTablePoolCollection.Name)]
public sealed class MemoryArenaTests
{
    [Fact]
    public void Rent_Should_CarveSlabOfRequestedSize_When_Called()
    {
        // arrange
        using var arena = new MemoryArena();

        // act
        var segment = arena.Rent(100);

        // assert
        Assert.Equal(0, segment.Offset);
        Assert.Equal(100, segment.Length);
        Assert.Equal(JsonMemory.ArenaBlockSize, segment.Buffer.Length);
        Assert.Equal(1, arena.RentedPageCount);
    }

    [Theory]
    [InlineData(1, JsonMemory.ArenaBlockSize)]
    [InlineData(JsonMemory.ArenaBlockSize, JsonMemory.ArenaBlockSize)]
    [InlineData(JsonMemory.ArenaBlockSize + 1, JsonMemory.BufferSize)]
    [InlineData(JsonMemory.BufferSize, JsonMemory.BufferSize)]
    public void Rent_Should_TakeSmallestArrayThatFits_When_ArenaIsEmpty(
        int size,
        int expectedArrayLength)
    {
        // arrange
        using var arena = new MemoryArena();

        // act
        var segment = arena.Rent(size);

        // assert
        Assert.Equal(expectedArrayLength, segment.Buffer.Length);
        Assert.Equal(size, segment.Length);
    }

    [Fact]
    public void Rent_Should_KeepCurrentBlock_When_SlabFillsWholeBlock()
    {
        // arrange
        using var arena = new MemoryArena();
        var first = arena.Rent(100);

        // act
        var wholeBlock = arena.Rent(JsonMemory.ArenaBlockSize);
        var next = arena.Rent(50);

        // assert
        Assert.NotSame(first.Buffer, wholeBlock.Buffer);
        Assert.Equal(0, wholeBlock.Offset);
        Assert.Same(first.Buffer, next.Buffer);
        Assert.Equal(100, next.Offset);
        Assert.Equal(2, arena.RentedPageCount);
    }

    [Fact]
    public void Rent_Should_UseRestOfLargePage_When_LargePageHasMoreRoomThanBlock()
    {
        // arrange
        using var arena = new MemoryArena();
        arena.Rent(100);

        // act
        var large = arena.Rent(JsonMemory.ArenaBlockSize + 1);
        var next = arena.Rent(50);

        // assert
        Assert.Equal(0, large.Offset);
        Assert.Same(large.Buffer, next.Buffer);
        Assert.Equal(JsonMemory.ArenaBlockSize + 1, next.Offset);
    }

    [Fact]
    public void Rent_Should_KeepCurrentBlock_When_LargePageHasLessRoomThanBlock()
    {
        // arrange
        using var arena = new MemoryArena();
        var first = arena.Rent(100);

        // act
        var large = arena.Rent(JsonMemory.BufferSize - 200);
        var next = arena.Rent(50);

        // assert
        Assert.Equal(0, large.Offset);
        Assert.Same(first.Buffer, next.Buffer);
        Assert.Equal(100, next.Offset);
    }

    [Fact]
    public void Rent_Should_TakeLargePage_When_ArenaHoldsFourBlocks()
    {
        // arrange
        // a large page does not count as a block.
        using var arena = new MemoryArena();
        RentThreeBlocksAndOnePage(arena);

        // act
        var fourthBlock = arena.Rent(JsonMemory.ArenaBlockSize);
        var next = arena.Rent(1);

        // assert
        Assert.Equal(JsonMemory.ArenaBlockSize, fourthBlock.Buffer.Length);
        Assert.Equal(JsonMemory.BufferSize, next.Buffer.Length);
    }

    [Fact]
    public void Rent_Should_KeepSlabsTogether_When_ArenaHasSpareRoom()
    {
        // arrange
        // the first slab fits into the room left in the block, both slabs together do not
        using var arena = new MemoryArena();
        var block = LeaveRoomInBlock(arena);

        // act
        var first = arena.Rent(16 * 1024);
        var second = arena.Rent(16 * 1024);

        // assert
        Assert.NotSame(block, first.Buffer);
        Assert.Equal(0, first.Offset);
        Assert.Same(first.Buffer, second.Buffer);
        Assert.Equal(16 * 1024, second.Offset);
        Assert.Equal(3, arena.RentedPageCount);
    }

    [Fact]
    public void Rent_Should_KeepSlabsTogether_When_DetachedSlabReplacedBlock()
    {
        // arrange
        // the current page has room for the first slab but not for both, and the new block starts
        // with the 16 KB that the detached slab would have taken there
        using var arena = new MemoryArena();
        LeaveRoomInBlock(arena);
        arena.RentDetached(16 * 1024);

        // act
        var first = arena.Rent(4 * 1024);
        var second = arena.Rent(8 * 1024);

        // assert
        Assert.Equal(JsonMemory.ArenaBlockSize, first.Buffer.Length);
        Assert.Equal(16 * 1024, first.Offset);
        Assert.Same(first.Buffer, second.Buffer);
        Assert.Equal(20 * 1024, second.Offset);
        Assert.Equal(3, arena.RentedPageCount);
    }

    [Fact]
    public void Rent_Should_TakeLargePage_When_SkippedBlockIsTheFourthBlock()
    {
        // arrange
        // the detached slab takes the place of the second block
        using var arena = new MemoryArena();
        LeaveRoomInBlock(arena);
        arena.RentDetached(16 * 1024);
        arena.Rent(JsonMemory.ArenaBlockSize);
        arena.Rent(JsonMemory.ArenaBlockSize);

        // act
        var large = arena.Rent(20 * 1024);

        // assert
        Assert.Equal(JsonMemory.BufferSize, large.Buffer.Length);
        Assert.Equal(0, large.Offset);
        Assert.Equal(5, arena.RentedPageCount);
    }

    [Fact]
    public void Rent_Should_TakeLargePage_When_CompetingRentalTakesTheFourthBlock()
    {
        // arrange
        // the first rental takes the skipped fourth block, and the next one runs while the pool
        // reports that block
        const int size = 12 * 1024;
        using var arena = new MemoryArena();
        arena.Rent(JsonMemory.ArenaBlockSize);
        arena.Rent(JsonMemory.ArenaBlockSize);
        LeaveRoomInBlock(arena);
        arena.RentDetached(16 * 1024);
        var isCompeting = false;
        var competing = default(MemorySegment);
        using var listener = new PageRentedListener(
            () =>
            {
                if (!isCompeting)
                {
                    isCompeting = true;
                    competing = arena.Rent(size);
                }
            });
        listener.ThreadId = Environment.CurrentManagedThreadId;

        // act
        var segment = arena.Rent(size);
        var next = arena.Rent(JsonMemory.ArenaBlockSize);

        // assert
        Assert.Equal(16 * 1024, segment.Offset);
        Assert.Equal(JsonMemory.BufferSize, competing.Buffer.Length);
        Assert.Same(competing.Buffer, next.Buffer);
        Assert.Equal(size, next.Offset);
        Assert.Equal(6, arena.RentedPageCount);
    }

    [Fact]
    public void Rent_Should_RentSkippedBlockOnce_When_CompetingSlabsFitTogether()
    {
        // arrange
        // both rentals find the block skipped and then wait for the arena lock
        const int size = 1024;
        var timeout = TimeSpan.FromSeconds(30);
        var arena = new MemoryArena();
        LeaveRoomInBlock(arena);
        arena.RentDetached(16 * 1024);
        var segments = new MemorySegment[2];
        var startedCount = 0;

        void RentSlab(int index)
        {
            Interlocked.Increment(ref startedCount);
            segments[index] = arena.Rent(size);
        }

        var first = new Thread(() => RentSlab(0)) { IsBackground = true };
        var second = new Thread(() => RentSlab(1)) { IsBackground = true };
        using var listener = new PageRentedListener(() => { });
        bool areBlocked;

        // act
        lock (GetLock(arena))
        {
            first.Start();
            second.Start();
            areBlocked = SpinWait.SpinUntil(
                () => Volatile.Read(ref startedCount) == 2
                    && first.ThreadState.HasFlag(ThreadState.WaitSleepJoin)
                    && second.ThreadState.HasFlag(ThreadState.WaitSleepJoin),
                timeout);
        }

        var areCompleted = first.Join(timeout) && second.Join(timeout);

        // assert
        Assert.True(areBlocked);
        Assert.True(areCompleted);
        Assert.Equal(1, listener.RentCount);
        Assert.Equal([16 * 1024, 17 * 1024], segments.Select(s => s.Offset).Order().ToArray());
        Assert.Equal(3, arena.RentedPageCount);

        // not reached while a rental is still running
        arena.Dispose();
    }

    [Fact]
    public void RentDetached_Should_NotRentPage_When_CompetingRentalRentsSkippedBlock()
    {
        // arrange
        // the detached rental finds no page and waits for the arena lock, and the competing rental
        // then rents the skipped fourth block, which has room for both
        const int size = 1024;
        var timeout = TimeSpan.FromSeconds(30);
        var arena = new MemoryArena();
        arena.Rent(JsonMemory.ArenaBlockSize);
        arena.Rent(JsonMemory.ArenaBlockSize);
        LeaveRoomInBlock(arena);
        arena.RentDetached(16 * 1024);
        var segment = default(MemorySegment);
        var isStarted = false;

        void RentSlab()
        {
            Volatile.Write(ref isStarted, true);
            segment = arena.RentDetached(size);
        }

        var rental = new Thread(RentSlab) { IsBackground = true };
        using var listener = new PageRentedListener(() => { });
        MemorySegment competing;
        bool isBlocked;

        // act
        lock (GetLock(arena))
        {
            rental.Start();
            isBlocked = SpinWait.SpinUntil(
                () => Volatile.Read(ref isStarted)
                    && rental.ThreadState.HasFlag(ThreadState.WaitSleepJoin),
                timeout);
            competing = arena.Rent(size);
        }

        var isCompleted = rental.Join(timeout);

        // assert
        Assert.True(isBlocked);
        Assert.True(isCompleted);
        Assert.Equal(1, listener.RentCount);
        Assert.Same(competing.Buffer, segment.Buffer);
        Assert.Equal(17 * 1024, segment.Offset);

        // not reached while the rental is still running
        arena.Dispose();
    }

    [Fact]
    public void Rent_Should_ReturnSkippedBlockToPool_When_PoolListenerWaitsForDispose()
    {
        // arrange
        // the listener waits for a thread that needs the arena lock
        using var bufferListener = new BufferEventListener();
        var inUseBefore = bufferListener.MeasureInUse();
        using var arena = new MemoryArena();
        LeaveRoomInBlock(arena);
        arena.RentDetached(16 * 1024);
        var dispose = new Thread(arena.Dispose) { IsBackground = true };
        var isDisposed = false;
        using var listener = new PageRentedListener(
            () =>
            {
                arena.Seal();
                dispose.Start();
                isDisposed = dispose.Join(TimeSpan.FromSeconds(30));
            });
        listener.ThreadId = Environment.CurrentManagedThreadId;

        // act
        var exception = Record.Exception(() => arena.Rent(1024));
        listener.ThreadId = 0;
        var inUseAfter = bufferListener.MeasureInUse();

        // assert
        Assert.True(isDisposed);
        Assert.IsType<ObjectDisposedException>(exception);
        Assert.Equal(inUseBefore, inUseAfter);
    }

    [Fact]
    public void Rent_Should_ReportSkippedBlockBeforeItsReturn_When_ArenaListenerWaitsForDispose()
    {
        // arrange
        // the listener waits for a thread that needs the arena lock and returns the block
        using var arena = new MemoryArena();
        LeaveRoomInBlock(arena);
        arena.RentDetached(16 * 1024);
        var dispose = new Thread(arena.Dispose) { IsBackground = true };
        var isDisposed = false;
        using var listener = new BufferEventListener();
        listener.MemoryRented = () =>
        {
            arena.Seal();
            dispose.Start();
            isDisposed = dispose.Join(TimeSpan.FromSeconds(30));
        };

        // act
        var exception = Record.Exception(() => arena.Rent(1024));

        // assert
        Assert.True(isDisposed);
        Assert.IsType<ObjectDisposedException>(exception);
        Assert.Equal(["BufferRented", "BufferReturned"], listener.GetEventsOfLastRentedBlock());
    }

    [Fact]
    public void Rent_Should_RentSkippedBlock_When_ArenaListenerWaitsForRental()
    {
        // arrange
        // the large page has no room left, so the arena stays on the skipped block
        var arena = new MemoryArena();
        LeaveRoomInBlock(arena);
        arena.RentDetached(16 * 1024);
        var segment = default(MemorySegment);
        var rental = new Thread(() => segment = arena.Rent(1)) { IsBackground = true };
        var isCompleted = false;
        using var listener = new BufferEventListener();
        listener.MemoryRented = () =>
        {
            listener.MemoryRented = null;
            rental.Start();
            isCompleted = rental.Join(TimeSpan.FromSeconds(30));
        };

        // act
        arena.Rent(JsonMemory.BufferSize);

        // assert
        Assert.True(isCompleted);
        Assert.Equal(JsonMemory.ArenaBlockSize, segment.Buffer.Length);
        Assert.Equal(16 * 1024, segment.Offset);
        Assert.Equal(4, arena.RentedPageCount);

        // not reached while the rental is still running
        arena.Dispose();
    }

    [Fact]
    public void Rent_Should_NotWaitForLock_When_CurrentPageHasRoom()
    {
        // arrange
        var arena = new MemoryArena();
        var first = arena.Rent(1);
        var segment = default(MemorySegment);
        var rental = new Thread(() => segment = arena.Rent(1)) { IsBackground = true };
        bool isCompletedUnderLock;

        // act
        lock (GetLock(arena))
        {
            rental.Start();
            isCompletedUnderLock = rental.Join(TimeSpan.FromSeconds(30));
        }

        // assert
        Assert.True(isCompletedUnderLock);
        Assert.Same(first.Buffer, segment.Buffer);
        Assert.Equal(1, segment.Offset);

        // not reached while the rental is still running
        arena.Dispose();
    }

    [Fact]
    public void RentDetached_Should_TakeLargePage_When_ArenaHoldsFourBlocks()
    {
        // arrange
        using var arena = new MemoryArena();
        LeaveRoomInBlock(arena);
        arena.Rent(JsonMemory.ArenaBlockSize);
        arena.Rent(JsonMemory.ArenaBlockSize);
        arena.Rent(JsonMemory.ArenaBlockSize);

        // act
        var segment = arena.RentDetached(16 * 1024);

        // assert
        Assert.Equal(JsonMemory.BufferSize, segment.Buffer.Length);
        Assert.Equal(0, segment.Offset);
        Assert.Equal(6, arena.RentedPageCount);
    }

    [Fact]
    public void RentDetached_Should_FillBlockLeftBehind_When_CurrentPageHasNoRoom()
    {
        // arrange
        using var arena = new MemoryArena();
        var block = LeaveRoomInBlock(arena);

        // act
        var first = arena.RentDetached(16 * 1024);
        var second = arena.RentDetached(8 * 1024);

        // assert
        Assert.Same(block, first.Buffer);
        Assert.Equal(8 * 1024, first.Offset);
        Assert.Same(block, second.Buffer);
        Assert.Equal(24 * 1024, second.Offset);
        Assert.Equal(2, arena.RentedPageCount);
    }

    [Fact]
    public void RentDetached_Should_FillLargePage_When_ArenaStayedOnBlock()
    {
        // arrange
        // the large page has less room left than the block, so the block stays the current page
        const int size = 16 * 1024;
        using var arena = new MemoryArena();
        arena.Rent(100);
        var large = arena.Rent(JsonMemory.BufferSize - size);
        arena.Rent(JsonMemory.ArenaBlockSize - 1024);

        // act
        var segment = arena.RentDetached(size);

        // assert
        Assert.Same(large.Buffer, segment.Buffer);
        Assert.Equal(JsonMemory.BufferSize - size, segment.Offset);
        Assert.Equal(2, arena.RentedPageCount);
    }

    [Fact]
    public void RentDetached_Should_FillLargestRest_When_SmallerRestFollows()
    {
        // arrange
        // the second block has 2 KB of room left, which is less than the first block has
        using var arena = new MemoryArena();
        var block = LeaveRoomInBlock(arena);
        arena.Rent(30 * 1024);

        // act
        var segment = arena.RentDetached(24 * 1024);

        // assert
        Assert.Same(block, segment.Buffer);
        Assert.Equal(8 * 1024, segment.Offset);
        Assert.Equal(3, arena.RentedPageCount);
    }

    [Theory]
    [InlineData(255, true)]
    [InlineData(256, false)]
    public void RentDetached_Should_UseRestOfPage_When_PageIndexFitsIntoByte(
        int pageIndex,
        bool expected)
    {
        // arrange
        // all pages before the given index are full, and that page has 28 KB of room left
        using var arena = new MemoryArena();
        var firstPage = arena.Rent(JsonMemory.BufferSize);
        firstPage.Span.Fill(1);

        for (var i = 1; i < pageIndex; i++)
        {
            arena.Rent(JsonMemory.BufferSize);
        }

        var page = arena.Rent(100 * 1024);
        arena.Rent(74 * 1024);
        arena.Rent(54 * 1024);

        // act
        var segment = arena.RentDetached(16 * 1024);
        segment.Span.Fill(2);

        // assert
        Assert.Equal(expected, ReferenceEquals(page.Buffer, segment.Buffer));
        Assert.Equal(expected ? 100 * 1024 : 0, segment.Offset);
        Assert.False(firstPage.Span.ContainsAnyExcept((byte)1));
        Assert.Equal(pageIndex + (expected ? 2 : 3), arena.RentedPageCount);
    }

    [Fact]
    public void RentDetached_Should_KeepCurrentPage_When_NewBlockWouldHaveLessRoom()
    {
        // arrange
        // the large page has 12 KB of room left, a new block would have 8 KB
        using var arena = new MemoryArena();
        var block = arena.Rent(8 * 1024);
        var large = arena.Rent(74 * 1024);
        arena.Rent(42 * 1024);

        // act
        var detached = arena.RentDetached(24 * 1024);
        var next = arena.Rent(1024);

        // assert
        Assert.Same(block.Buffer, detached.Buffer);
        Assert.Same(large.Buffer, next.Buffer);
        Assert.Equal(116 * 1024, next.Offset);
        Assert.Equal(2, arena.RentedPageCount);
    }

    [Fact]
    public void RentDetached_Should_FillSpareRoom_When_CompetingRentalsLeaveRoomInBlock()
    {
        // arrange
        // the competing rentals run after the first one has found no room and before it gets a page
        using var arena = new MemoryArena();
        byte[]? block = null;
        using var listener = new PageRentedListener(
            () =>
            {
                if (block is null)
                {
                    block = [];
                    block = LeaveRoomInBlock(arena);
                }
            });
        listener.ThreadId = Environment.CurrentManagedThreadId;

        // act
        var segment = arena.RentDetached(16 * 1024);

        // assert
        Assert.Same(block, segment.Buffer);
        Assert.Equal(8 * 1024, segment.Offset);
        Assert.Equal(2, arena.RentedPageCount);
    }

    [Fact]
    public void Rent_Should_UseNewBlock_When_ListenerRentsDuringMemoryRented()
    {
        // arrange
        using var listener = new BufferEventListener();
        using var arena = new MemoryArena();
        var nested = default(MemorySegment);
        listener.MemoryRented = () =>
        {
            listener.MemoryRented = null;
            nested = arena.Rent(1);
        };

        // act
        var outer = arena.Rent(1);

        // assert
        Assert.Same(outer.Buffer, nested.Buffer);
        Assert.Equal(0, outer.Offset);
        Assert.Equal(1, nested.Offset);
        Assert.Equal(1, arena.RentedPageCount);
    }

    [Fact]
    public void Rent_Should_PackSlabsIntoSamePage_When_TheyFit()
    {
        // arrange
        using var arena = new MemoryArena();

        // act
        var first = arena.Rent(100);
        var second = arena.Rent(200);

        // assert
        Assert.Same(first.Buffer, second.Buffer);
        Assert.Equal(0, first.Offset);
        Assert.Equal(100, second.Offset);
        Assert.Equal(1, arena.RentedPageCount);
    }

    [Fact]
    public void Rent_Should_RollToNewPage_When_SlabDoesNotFit()
    {
        // arrange
        using var arena = new MemoryArena();

        // act
        var first = arena.Rent(JsonMemory.BufferSize);
        var second = arena.Rent(1);

        // assert
        Assert.NotSame(first.Buffer, second.Buffer);
        Assert.Equal(0, second.Offset);
        Assert.Equal(2, arena.RentedPageCount);
    }

    [Theory]
    [InlineData(0, JsonMemory.BufferSize, true)]
    [InlineData(60 * 1024, 68 * 1024, true)]
    [InlineData(60 * 1024, (68 * 1024) + 1, false)]
    [InlineData(60 * 1024, 74 * 1024, false)]
    public void TryRentWithoutLeavingLargePage_Should_RentOnlyRestOfPage_When_PageIsLarge(
        int rentedBytes,
        int size,
        bool expected)
    {
        // arrange
        using var arena = new MemoryArena();

        if (rentedBytes > 0)
        {
            arena.Rent(rentedBytes);
        }

        // act
        var isRented = arena.TryRentWithoutLeavingLargePage(size, out var segment);

        // assert
        Assert.Equal(expected, isRented);
        Assert.Equal(expected ? size : 0, segment.Length);
        Assert.Equal(1, arena.RentedPageCount);
    }

    [Fact]
    public void TryRentWithoutLeavingLargePage_Should_Decline_When_OnlySpareRoomIsLeft()
    {
        // arrange
        using var arena = new MemoryArena();
        LeaveRoomInBlock(arena);

        // act
        var isRented = arena.TryRentWithoutLeavingLargePage(20 * 1024, out var segment);

        // assert
        Assert.False(isRented);
        Assert.Null(segment.Buffer);
        Assert.Equal(2, arena.RentedPageCount);
    }

    [Fact]
    public void TryRentWithoutLeavingLargePage_Should_StartOnePage_When_DetachedSlabReplacedBlock()
    {
        // arrange
        const int size = 74 * 1024;
        using var arena = new MemoryArena();
        LeaveRoomInBlock(arena);
        arena.RentDetached(16 * 1024);

        // act
        var isFirstRented = arena.TryRentWithoutLeavingLargePage(size, out var first);
        var isSecondRented = arena.TryRentWithoutLeavingLargePage(size, out _);

        // assert
        Assert.True(isFirstRented);
        Assert.Equal(0, first.Offset);
        Assert.Equal(size, first.Length);
        Assert.False(isSecondRented);
        Assert.Equal(3, arena.RentedPageCount);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(JsonMemory.BufferSize + 1)]
    public void TryRentWithoutLeavingLargePage_Should_KeepCursor_When_SizeIsInvalid(int size)
    {
        // arrange
        using var arena = new MemoryArena();
        arena.Rent(100);

        // act
        void Act() => arena.TryRentWithoutLeavingLargePage(size, out _);

        // assert
        Assert.Throws<ArgumentOutOfRangeException>(Act);
        Assert.Equal(100, arena.Rent(1).Offset);
    }

    [Fact]
    public void TryRentWithoutLeavingLargePage_Should_StartLargePage_When_BlockHasNoRoom()
    {
        // arrange
        const int size = 74 * 1024;
        using var arena = new MemoryArena();
        arena.Rent(100);

        // act
        var isRented = arena.TryRentWithoutLeavingLargePage(size, out var segment);

        // assert
        Assert.True(isRented);
        Assert.Equal(JsonMemory.BufferSize, segment.Buffer.Length);
        Assert.Equal(0, segment.Offset);
        Assert.Equal(size, segment.Length);
        Assert.Equal(2, arena.RentedPageCount);
    }

    [Fact]
    public void TryRentWithoutLeavingLargePage_Should_StartLargePage_When_ArenaStayedOnBlock()
    {
        // arrange
        // the large page has less room left than the block, so the block stays the current page
        using var arena = new MemoryArena();
        arena.Rent(100);
        var fullPage = arena.Rent(JsonMemory.BufferSize - 200);

        // act
        var isRented = arena.TryRentWithoutLeavingLargePage(74 * 1024, out var segment);

        // assert
        Assert.True(isRented);
        Assert.NotSame(fullPage.Buffer, segment.Buffer);
        Assert.Equal(0, segment.Offset);
        Assert.Equal(3, arena.RentedPageCount);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(100, 2)]
    public void TryRentWithoutLeavingLargePage_Should_Decline_When_CompetingRentalTakesTheRoom(
        int rentedBytes,
        int expectedPageCount)
    {
        // arrange
        // the competing rental runs after the first one has found no room and before it gets a page
        const int size = 74 * 1024;
        using var bufferListener = new BufferEventListener();
        var inUseBefore = bufferListener.MeasureInUse();
        using var arena = new MemoryArena();

        if (rentedBytes > 0)
        {
            arena.Rent(rentedBytes);
        }

        bool? isCompetingRented = null;
        using var listener = new PageRentedListener(
            () =>
            {
                if (isCompetingRented is null)
                {
                    isCompetingRented = false;
                    isCompetingRented = arena.TryRentWithoutLeavingLargePage(size, out _);
                }
            });
        listener.ThreadId = Environment.CurrentManagedThreadId;

        // act
        var isRented = arena.TryRentWithoutLeavingLargePage(size, out _);
        var pageCount = arena.RentedPageCount;
        arena.Seal();
        arena.Dispose();
        var inUseAfter = bufferListener.MeasureInUse();

        // assert
        Assert.True(isCompetingRented);
        Assert.False(isRented);
        Assert.Equal(expectedPageCount, pageCount);
        Assert.Equal(inUseBefore, inUseAfter);
    }

    [Fact]
    public void TryRentWithoutLeavingLargePage_Should_NotExposePage_When_DisposedDuringRental()
    {
        // arrange
        // the arena returns the new page to the pool before the rental ends
        using var listener = new BufferEventListener();
        using var arena = new MemoryArena();
        listener.MemoryRented = () =>
        {
            arena.Seal();
            arena.Dispose();
        };
        var segment = default(MemorySegment);

        // act
        void Act() => arena.TryRentWithoutLeavingLargePage(74 * 1024, out segment);
        var exception = Record.Exception(Act);

        // assert
        Assert.IsType<ObjectDisposedException>(exception);
        Assert.Null(segment.Buffer);
    }

    [Fact]
    public void TryRentWithoutLeavingLargePage_Should_FillOnePage_When_Concurrent()
    {
        // arrange
        const int size = 1000;
        const int rentedBytes = JsonMemory.ArenaBlockSize + 1;
        using var arena = new MemoryArena();
        arena.Rent(rentedBytes);
        var rentedCount = 0;

        // act
        Parallel.For(
            0,
            4000,
            _ =>
            {
                if (arena.TryRentWithoutLeavingLargePage(size, out var _))
                {
                    Interlocked.Increment(ref rentedCount);
                }
            });

        // assert
        Assert.Equal((JsonMemory.BufferSize - rentedBytes) / size, rentedCount);
        Assert.Equal(1, arena.RentedPageCount);
    }

    [Fact]
    public void Rent_Should_Throw_When_SizeExceedsPage()
    {
        // arrange
        using var arena = new MemoryArena();

        // act
        void Act() => arena.Rent(JsonMemory.BufferSize + 1);

        // assert
        Assert.Throws<ArgumentOutOfRangeException>(Act);
    }

    [Fact]
    public void Rent_Should_Throw_When_ArenaIsDisposed()
    {
        // arrange
        var arena = new MemoryArena();
        arena.Dispose();

        // act
        void Act() => arena.Rent(1);

        // assert
        Assert.Throws<ObjectDisposedException>(Act);
    }

    [Fact]
    public async Task Rent_Should_Throw_When_ArenaIsDisposedDuringRental()
    {
        // arrange
        // the arena is disposed after the rental has passed its first check and rents a page
        var arena = new MemoryArena();
        using var listener = new PageRentedListener(arena.Dispose);

        // act
        var rental = Task.Run(
            () =>
            {
                listener.ThreadId = Environment.CurrentManagedThreadId;
                return arena.Rent(1);
            },
            TestContext.Current.CancellationToken);

        // assert
        await Assert.ThrowsAsync<ObjectDisposedException>(
            () => rental.WaitAsync(
                TimeSpan.FromSeconds(30),
                TestContext.Current.CancellationToken));
        Assert.Equal(0, arena.RentedPageCount);
    }

    [Fact]
    public void Rent_Should_Throw_When_ArenaIsSealed()
    {
        // arrange
        using var arena = new MemoryArena();
        arena.Rent(1);
        arena.Seal();

        // act
        void Act() => arena.Rent(1);

        // assert
        Assert.Throws<InvalidOperationException>(Act);
    }

    [Fact]
    public void Rent_Should_Throw_When_ArenaIsSealedDuringRental()
    {
        // arrange
        // the arena is sealed after the rental has passed its first check and rents a page
        using var bufferListener = new BufferEventListener();
        var inUseBefore = bufferListener.MeasureInUse();
        using var arena = new MemoryArena();
        using var listener = new PageRentedListener(arena.Seal);
        listener.ThreadId = Environment.CurrentManagedThreadId;

        // act
        void Act() => arena.Rent(1);
        var exception = Record.Exception(Act);
        var inUseAfter = bufferListener.MeasureInUse();

        // assert
        Assert.IsType<InvalidOperationException>(exception);
        Assert.Equal(0, arena.RentedPageCount);
        Assert.Equal(inUseBefore, inUseAfter);
    }

    [Fact]
    public void Rent_Should_Throw_When_ArenaIsSealedAfterPageIsAdded()
    {
        // arrange
        // the event is raised within the rental, after its page was added to the arena.
        using var listener = new BufferEventListener();
        using var arena = new MemoryArena();
        listener.MemoryRented = arena.Seal;

        // act
        void Act() => arena.Rent(1);

        // assert
        Assert.Throws<InvalidOperationException>(Act);
        Assert.Equal(1, arena.RentedPageCount);
    }

    [Fact]
    public void TryRentWithoutLeavingLargePage_Should_Throw_When_ArenaIsSealedAfterPageIsAdded()
    {
        // arrange
        // the event is raised within the rental, after its page was added to the arena.
        using var listener = new BufferEventListener();
        using var arena = new MemoryArena();
        listener.MemoryRented = arena.Seal;
        var segment = default(MemorySegment);

        // act
        void Act() => arena.TryRentWithoutLeavingLargePage(74 * 1024, out segment);

        // assert
        Assert.Throws<InvalidOperationException>(Act);
        Assert.Null(segment.Buffer);
        Assert.Equal(1, arena.RentedPageCount);
    }

    [Theory]
    [InlineData(true, false, typeof(InvalidOperationException))]
    [InlineData(true, true, typeof(ObjectDisposedException))]
    [InlineData(false, true, typeof(ObjectDisposedException))]
    public void RentDetached_Should_Throw_When_ArenaIsClosedWhileLockIsHeld(
        bool isSealed,
        bool isDisposed,
        Type expectedException)
    {
        // arrange
        // the rental finds the spare room and then waits for the arena lock
        using var arena = new MemoryArena();
        LeaveRoomInBlock(arena);
        var segment = default(MemorySegment);
        Exception? exception = null;
        var isStarted = false;
        bool isBlocked;

        void RentSpareRoom()
        {
            Volatile.Write(ref isStarted, true);
            segment = arena.RentDetached(16 * 1024);
        }

        var rental = new Thread(() => exception = Record.Exception(RentSpareRoom))
        {
            IsBackground = true
        };

        // act
        lock (GetLock(arena))
        {
            rental.Start();
            isBlocked = SpinWait.SpinUntil(
                () => Volatile.Read(ref isStarted)
                    && rental.ThreadState.HasFlag(ThreadState.WaitSleepJoin),
                TimeSpan.FromSeconds(30));

            if (isSealed)
            {
                arena.Seal();
            }

            if (isDisposed)
            {
                arena.Dispose();
            }
        }

        var isCompleted = rental.Join(TimeSpan.FromSeconds(30));

        // assert
        Assert.True(isBlocked);
        Assert.True(isCompleted);
        Assert.IsType(expectedException, exception);
        Assert.Null(segment.Buffer);
    }

    [Fact]
    public void Dispose_Should_ReturnBlocksAndPagesToTheirPools_When_Sealed()
    {
        // arrange
        // the fixed-size pools hand buffers back in LIFO order, so the arrays returned on dispose
        // are the next arrays handed out, which proves they were recycled.
        using var listener = new BufferEventListener();
        var inUseBefore = listener.MeasureInUse();
        var first = new MemoryArena();
        var firstId = listener.LastArenaId;
        var arrays = RentThreeBlocksAndOnePage(first);
        first.Seal();

        // act
        first.Dispose();
        var inUseAfter = listener.MeasureInUse();
        using var second = new MemoryArena();
        var recycled = RentThreeBlocksAndOnePage(second);

        // assert
        Assert.Equal(4, arrays.Intersect(recycled).Count());
        Assert.Equal(inUseBefore, inUseAfter);
        listener.GetMemoryEvents(firstId).MatchInlineSnapshots(
        [
            "MemoryRented 32768",
            "MemoryRented 131072",
            "MemoryRented 32768",
            "MemoryRented 32768",
            "ArenaSealed 4 229376 0 4 229376"
        ]);
    }

    [Fact]
    public void Dispose_Should_ReportEveryRental_When_SlabsShareBlockAndPage()
    {
        // arrange
        using var listener = new BufferEventListener();
        var arena = new MemoryArena();
        var arenaId = listener.LastArenaId;
        arena.Rent(100);
        arena.Rent(200);
        arena.TryRentWithoutLeavingLargePage(74 * 1024, out _);
        arena.Rent(300);
        arena.Seal();

        // act
        arena.Dispose();

        // assert
        listener.GetMemoryEvents(arenaId).MatchInlineSnapshots(
        [
            "MemoryRented 32768",
            "MemoryRented 131072",
            "ArenaSealed 2 163840 0 4 76376"
        ]);
    }

    [Fact]
    public void Dispose_Should_ReturnBlockAndPage_When_DetachedSlabFillsSpareRoom()
    {
        // arrange
        using var listener = new BufferEventListener();
        var inUseBefore = listener.MeasureInUse();
        var arena = new MemoryArena();
        var arenaId = listener.LastArenaId;
        LeaveRoomInBlock(arena);
        arena.RentDetached(16 * 1024);
        arena.Seal();

        // act
        arena.Dispose();
        var inUseAfter = listener.MeasureInUse();

        // assert
        Assert.Equal(inUseBefore, inUseAfter);
        listener.GetMemoryEvents(arenaId).MatchInlineSnapshots(
        [
            "MemoryRented 32768",
            "MemoryRented 131072",
            "ArenaSealed 2 163840 0 4 151552"
        ]);
    }

    [Fact]
    public void Dispose_Should_AbandonBlocksAndPages_When_NotSealed()
    {
        // arrange
        // an unsealed dispose abandons its arrays, so none of them can ever be handed out again.
        using var listener = new BufferEventListener();
        var inUseBefore = listener.MeasureInUse();
        var first = new MemoryArena();
        var firstId = listener.LastArenaId;
        var arrays = RentThreeBlocksAndOnePage(first);

        // act
        first.Dispose();
        var inUseAfter = listener.MeasureInUse();
        using var second = new MemoryArena();
        var rented = RentThreeBlocksAndOnePage(second);

        // assert
        Assert.Empty(arrays.Intersect(rented));
        Assert.Equal(inUseBefore, inUseAfter);
        listener.GetMemoryEvents(firstId).MatchInlineSnapshots(
        [
            "MemoryRented 32768",
            "MemoryRented 131072",
            "MemoryRented 32768",
            "MemoryRented 32768",
            "ArenaAbandoned 4 229376 0 0"
        ]);
    }

    [Fact]
    public void Dispose_Should_AbandonOnlyRentedPages_When_BlockIsSkipped()
    {
        // arrange
        using var listener = new BufferEventListener();
        var inUseBefore = listener.MeasureInUse();
        var arena = new MemoryArena();
        var arenaId = listener.LastArenaId;
        LeaveRoomInBlock(arena);
        arena.RentDetached(16 * 1024);

        // act
        arena.Dispose();
        var inUseAfter = listener.MeasureInUse();

        // assert
        Assert.Equal(inUseBefore, inUseAfter);
        listener.GetMemoryEvents(arenaId).MatchInlineSnapshots(
        [
            "MemoryRented 32768",
            "MemoryRented 131072",
            "ArenaAbandoned 2 163840 0 0"
        ]);
    }

    [Fact]
    public void Finalizer_Should_AbandonOnlyRentedPages_When_BlockIsSkipped()
    {
        // arrange
        using var listener = new BufferEventListener();
        var inUseBefore = listener.MeasureInUse();
        var arenaId = SkipBlockWithoutDispose(listener);

        // act
        // measuring runs the finalizers of all unreachable arenas first.
        var inUseAfter = listener.MeasureInUse();

        // assert
        Assert.Equal(inUseBefore, inUseAfter);
        listener.GetMemoryEvents(arenaId).MatchInlineSnapshots(
        [
            "MemoryRented 32768",
            "MemoryRented 131072",
            "ArenaAbandoned 2 163840 0 1"
        ]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Finalizer_Should_AbandonBlocksAndPages_When_ArenaWasNotDisposed(bool isSealed)
    {
        // arrange
        // a segment can outlive its arena, so the finalizer never recycles an array.
        using var listener = new BufferEventListener();
        var inUseBefore = listener.MeasureInUse();
        var (arenaId, arrays) = RentWithoutDispose(listener, isSealed);

        // act
        // measuring runs the finalizers of all unreachable arenas first.
        var inUseAfter = listener.MeasureInUse();
        using var second = new MemoryArena();
        var rented = RentThreeBlocksAndOnePage(second);

        // assert
        Assert.Empty(arrays.Intersect(rented));
        Assert.Equal(inUseBefore, inUseAfter);
        listener.GetMemoryEvents(arenaId).MatchInlineSnapshots(
        [
            "MemoryRented 32768",
            "MemoryRented 131072",
            "MemoryRented 32768",
            "MemoryRented 32768",
            "ArenaAbandoned 4 229376 0 1"
        ]);
    }

    [Fact]
    public void Return_Should_ReturnBuffersToTheirPools_When_ListHoldsBlockAndPage()
    {
        // arrange
        using var listener = new BufferEventListener();
        var inUseBefore = listener.MeasureInUse();
        List<byte[]> buffers =
        [
            JsonMemory.RentArenaBlock(),
            JsonMemory.Rent(JsonMemoryKind.Arena)
        ];

        // act
        JsonMemory.Return(JsonMemoryKind.Arena, buffers);
        var inUseAfter = listener.MeasureInUse();

        // assert
        Assert.Equal(inUseBefore, inUseAfter);
    }

    [Fact]
    public void Dispose_Should_Succeed_When_SealedWithoutRentals()
    {
        // arrange
        var arena = new MemoryArena();
        arena.Seal();

        // act
        var ex = Record.Exception(arena.Dispose);

        // assert
        Assert.Null(ex);
        Assert.True(arena.IsDisposed);
        Assert.Equal(0, arena.RentedPageCount);
    }

    [Fact]
    public void Dispose_Should_BeIdempotent_When_Sealed()
    {
        // arrange
        var arena = new MemoryArena();
        arena.Rent(1);
        arena.Seal();

        // act
        arena.Dispose();
        var ex = Record.Exception(arena.Dispose);

        // assert
        Assert.Null(ex);
    }

    [Fact]
    public void Dispose_Should_BeIdempotent_When_NotSealed()
    {
        // arrange
        var arena = new MemoryArena();
        arena.Rent(1);

        // act
        arena.Dispose();
        var ex = Record.Exception(arena.Dispose);

        // assert
        Assert.Null(ex);
    }

    [Fact]
    public void RentSegmentTable_Should_TrackTable_When_Rented()
    {
        // arrange
        using var arena = new MemoryArena();

        // act
        var table = arena.RentSegmentTable(16);

        // assert
        Assert.True(table.Length >= 16);
        Assert.Equal(1, arena.RentedTableCount);
    }

    [Fact]
    public void GrowSegmentTable_Should_CopyEntriesAndKeepSingleTracked_When_Grown()
    {
        // arrange
        // growing must not leave the old table tracked, otherwise dispose would return it twice.
        using var arena = new MemoryArena();
        var table = arena.RentSegmentTable(4);
        var originalLength = table.Length;
        table[0] = new MemorySegment(new byte[8], 1, 2);

        // act
        arena.GrowSegmentTable(ref table);

        // assert
        Assert.True(table.Length >= originalLength * 2);
        Assert.Equal(1, table[0].Offset);
        Assert.Equal(1, arena.RentedTableCount);
    }

    [Fact]
    public void Dispose_Should_ReturnTablesToPool_When_Sealed()
    {
        // arrange
        // the table pool hands tables back in LIFO order, so a sealed table returned on dispose is
        // the next table of that length handed out, which proves it was recycled.
        var first = new MemoryArena();
        var table = first.RentSegmentTable(16);
        first.Seal();

        // act
        first.Dispose();
        var recycled = MemorySegmentTablePool.Rent(16);

        // assert
        Assert.Same(table, recycled);
    }

    [Fact]
    public void Dispose_Should_AbandonTables_When_NotSealed()
    {
        // arrange
        // an unsealed dispose abandons its tables, so a live document may still index them safely.
        var first = new MemoryArena();
        var table = first.RentSegmentTable(16);

        // act
        first.Dispose();
        var rented = MemorySegmentTablePool.Rent(16);

        // assert
        Assert.NotSame(table, rented);
    }

    [Fact]
    public void RentSegmentTable_Should_TrackAllTables_When_ExceedingTrackerCapacity()
    {
        // arrange
        // renting past the pooled tracker capacity grows the tracker into a larger fallback array;
        // every table must stay tracked across the grow.
        using var arena = new MemoryArena();
        var count = MemorySegmentTableTrackerPool.Capacity + 4;

        // act
        for (var i = 0; i < count; i++)
        {
            arena.RentSegmentTable(16);
        }

        // assert
        Assert.Equal(count, arena.RentedTableCount);
    }

    [Fact]
    public void Dispose_Should_ReturnTablesToPool_When_SealedAfterTrackerGrew()
    {
        // arrange
        // after the tracker grows past its pooled capacity, a sealed dispose must still return every
        // tracked table exactly once; the last table returned is the next one handed out.
        var first = new MemoryArena();
        var count = MemorySegmentTableTrackerPool.Capacity + 1;
        MemorySegment[] last = null!;
        for (var i = 0; i < count; i++)
        {
            last = first.RentSegmentTable(16);
        }
        first.Seal();

        // act
        first.Dispose();
        var recycled = MemorySegmentTablePool.Rent(16);

        // assert
        Assert.Same(last, recycled);
    }

    [Fact]
    public void Dispose_Should_ClearTableTracking_When_Disposed()
    {
        // arrange
        var arena = new MemoryArena();
        arena.RentSegmentTable(16);
        arena.Seal();

        // act
        arena.Dispose();

        // assert
        Assert.Equal(0, arena.RentedTableCount);
    }

    [Fact]
    public void Rent_Should_ProduceNonOverlappingSegments_When_Concurrent()
    {
        // arrange
        using var arena = new MemoryArena();
        const int count = 4000;
        const int size = 64;
        var segments = new MemorySegment[count];

        // act
        Parallel.For(0, count, i => segments[i] = arena.Rent(size));

        // assert
        Assert.False(HasOverlaps(segments));
    }

    [Fact]
    public void Rent_Should_ProduceNonOverlappingSegments_When_ConcurrentSizesNeedBlocksAndPages()
    {
        // arrange
        // an arena rents only a few blocks, so many arenas are needed.
        const int arenaCount = 100;
        int[] sizes =
        [
            1024,
            JsonMemory.ArenaBlockSize / 2,
            JsonMemory.ArenaBlockSize - 1,
            JsonMemory.ArenaBlockSize,
            JsonMemory.ArenaBlockSize + 1,
            JsonMemory.BufferSize / 2,
            JsonMemory.BufferSize
        ];
        var results = new List<(bool HasOverlaps, bool HasInvalidBounds, int PagesWithoutSlab)>();

        // act
        for (var i = 0; i < arenaCount; i++)
        {
            using var arena = new MemoryArena();
            var segments = new MemorySegment[28];
            Parallel.For(
                0,
                segments.Length,
                j => segments[j] = arena.Rent(sizes[j % sizes.Length]));
            var hasInvalidBounds = Enumerable
                .Range(0, segments.Length)
                .Any(j => segments[j].Length != sizes[j % sizes.Length]
                    || segments[j].Offset < 0
                    || segments[j].Offset + segments[j].Length > segments[j].Buffer.Length);
            var usedPageCount = segments.DistinctBy(s => s.Buffer).Count();
            results.Add((
                HasOverlaps(segments),
                hasInvalidBounds,
                arena.RentedPageCount - usedPageCount));
            arena.Seal();
        }

        // assert
        // every page starts with the slab it was rented for, so no page is without a slab.
        Assert.Equal(arenaCount, results.Count);
        Assert.All(results, result => Assert.Equal((false, false, 0), result));
    }

    [Fact]
    public void RentDetached_Should_KeepBytesOfEverySlab_When_RentalsAreConcurrent()
    {
        // arrange
        const int arenaCount = 100;
        int[] sizes = [1000, 8 * 1024, 74 * 1024, 500, 16 * 1024, 50 * 1024, 24 * 1024, 3000, 700];
        var overwrittenCount = 0;

        // act
        for (var i = 0; i < arenaCount; i++)
        {
            using var arena = new MemoryArena();
            var segments = new MemorySegment[64];
            Parallel.For(
                0,
                segments.Length,
                j =>
                {
                    var size = sizes[j % sizes.Length];
                    segments[j] = j % 2 == 0 ? arena.Rent(size) : arena.RentDetached(size);
                    segments[j].Span.Fill((byte)(j + 1));
                });
            overwrittenCount += Enumerable
                .Range(0, segments.Length)
                .Count(j => segments[j].Span.ContainsAnyExcept((byte)(j + 1)));
            arena.Seal();
        }

        // assert
        Assert.Equal(0, overwrittenCount);
    }

    [Fact]
    public void RentDetached_Should_FillSpareRoomExactly_When_RentalsCompeteForIt()
    {
        // arrange
        // the current page is full, and the spare room of 24 KB holds half of the slabs
        const int arenaCount = 100;
        const int size = 1024;
        var results = new List<(int SlabsInSpareRoom, int OverwrittenSlabs)>();

        // act
        for (var i = 0; i < arenaCount; i++)
        {
            using var arena = new MemoryArena();
            var block = LeaveRoomInBlock(arena);
            block.AsSpan(0, 8 * 1024).Fill(byte.MaxValue);
            arena.Rent(4 * 1024);
            var segments = new MemorySegment[48];
            Parallel.For(
                0,
                segments.Length,
                j =>
                {
                    segments[j] = arena.RentDetached(size);
                    segments[j].Span.Fill((byte)(j + 1));
                });
            var overwrittenSlabs = Enumerable
                .Range(0, segments.Length)
                .Count(j => segments[j].Span.ContainsAnyExcept((byte)(j + 1)));

            if (block.AsSpan(0, 8 * 1024).ContainsAnyExcept(byte.MaxValue))
            {
                overwrittenSlabs++;
            }

            results.Add((segments.Count(s => s.Buffer == block), overwrittenSlabs));
            arena.Seal();
        }

        // assert
        Assert.Equal(arenaCount, results.Count);
        Assert.All(results, result => Assert.Equal((24, 0), result));
    }

    [Fact]
    public async Task Rent_Should_Throw_When_ArenaIsDisposedAfterBlockIsAdded()
    {
        // arrange
        // the event is raised within the rental, after its block was added to the arena.
        var timeout = TimeSpan.FromSeconds(30);
        var cancellationToken = TestContext.Current.CancellationToken;
        using var listener = new BufferEventListener();
        var arena = new MemoryArena();
        var arenaId = listener.LastArenaId;
        var disposedDuringRental = false;
        var dispose = Task.CompletedTask;
        listener.MemoryRented = () =>
        {
            arena.Seal();
            dispose = Task.Run(arena.Dispose, cancellationToken);
            disposedDuringRental = SpinWait.SpinUntil(() => arena.IsDisposed, timeout);
        };

        // act
        var exception = Record.Exception(() => arena.Rent(1));
        await dispose.WaitAsync(timeout, cancellationToken);

        // assert
        Assert.True(disposedDuringRental);
        Assert.IsType<ObjectDisposedException>(exception);
        listener.GetMemoryEvents(arenaId).MatchInlineSnapshots(
        [
            "MemoryRented 32768",
            "ArenaSealed 1 32768 0 0 0"
        ]);
    }

    [Fact]
    public async Task Rent_Should_ThrowObjectDisposedException_When_RacingWithDispose()
    {
        // arrange
        const int arenaCount = 50;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        var cancellationToken = timeout.Token;
        var exceptions = new List<Exception?>();

        // act
        for (var i = 0; i < arenaCount; i++)
        {
            var arena = new MemoryArena();
            using var start = new Barrier(participantCount: 3);
            using var disposed = new ManualResetEventSlim();
            var first = StartRenting(arena, start, disposed, cancellationToken);
            var second = StartRenting(arena, start, disposed, cancellationToken);

            try
            {
                start.SignalAndWait(cancellationToken);
            }
            finally
            {
                arena.Dispose();
                disposed.Set();
            }

            exceptions.AddRange(await Task.WhenAll(first, second).WaitAsync(cancellationToken));
        }

        // assert
        Assert.Equal(2 * arenaCount, exceptions.Count);
        Assert.All(exceptions, exception => Assert.IsType<ObjectDisposedException>(exception));
    }

    private static byte[][] RentThreeBlocksAndOnePage(MemoryArena arena)
    {
        return
        [
            arena.Rent(JsonMemory.ArenaBlockSize).Buffer,
            arena.Rent(JsonMemory.BufferSize).Buffer,
            arena.Rent(JsonMemory.ArenaBlockSize).Buffer,
            arena.Rent(JsonMemory.ArenaBlockSize).Buffer
        ];
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_lock")]
    private static extern ref Lock GetLock(MemoryArena arena);

    // Leaves 24 KB of room in the returned block and 4 KB in the large page the arena stands on.
    private static byte[] LeaveRoomInBlock(MemoryArena arena)
    {
        var block = arena.Rent(8 * 1024).Buffer;
        arena.Rent(74 * 1024);
        arena.Rent(50 * 1024);
        return block;
    }

    // Not inlined, so the arena is unreachable once the method returns.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long SkipBlockWithoutDispose(BufferEventListener listener)
    {
        var arena = new MemoryArena();
        LeaveRoomInBlock(arena);
        arena.RentDetached(16 * 1024);
        return listener.LastArenaId;
    }

    // Not inlined, so the arena is unreachable once the method returns.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (long ArenaId, byte[][] Arrays) RentWithoutDispose(
        BufferEventListener listener,
        bool isSealed)
    {
        var arena = new MemoryArena();
        var arrays = RentThreeBlocksAndOnePage(arena);

        if (isSealed)
        {
            arena.Seal();
        }

        return (listener.LastArenaId, arrays);
    }

    private static Task<Exception?> StartRenting(
        MemoryArena arena,
        Barrier start,
        ManualResetEventSlim disposed,
        CancellationToken cancellationToken)
        => Task.Factory.StartNew(
            () => RentUntilRentThrows(arena, start, disposed, cancellationToken),
            cancellationToken,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);

    private static Exception? RentUntilRentThrows(
        MemoryArena arena,
        Barrier start,
        ManualResetEventSlim disposed,
        CancellationToken cancellationToken)
    {
        start.SignalAndWait(cancellationToken);

        void RentMany()
        {
            for (var i = 0; i < 4096; i++)
            {
                arena.Rent(4096);
            }

            // dispose came after all rentals, so one more rental follows it.
            disposed.Wait(cancellationToken);
            arena.Rent(4096);
        }

        return Record.Exception(RentMany);
    }

    // Within every page, ordering by offset must yield strictly non-overlapping slabs.
    private static bool HasOverlaps(MemorySegment[] segments)
        => segments
            .GroupBy(s => s.Buffer)
            .Any(page =>
            {
                var ordered = page.OrderBy(s => s.Offset).ToArray();
                for (var i = 1; i < ordered.Length; i++)
                {
                    if (ordered[i - 1].Offset + ordered[i - 1].Length > ordered[i].Offset)
                    {
                        return true;
                    }
                }

                return false;
            });

    private sealed class BufferEventListener : EventListener
    {
        private const string ArenaSourceName = "HotChocolate-Buffers-MemoryArena";
        private const string PoolSourceName = "HotChocolate-Buffers-FixedSizeArrayPool";

        private readonly ConcurrentQueue<(string? Name, object?[] Payload)> _arenaEvents = [];
        private readonly ConcurrentQueue<(string? Name, object?[] Payload)> _poolEvents = [];
        private readonly List<EventSource> _sources = [];

        // The number of arrays in use by pool ID.
        private readonly int[] _inUse = new int[3];

        /// <summary>
        /// Gets or sets the action that runs on the renting thread when an arena adds a page.
        /// </summary>
        public Action? MemoryRented { get; set; }

        /// <summary>
        /// Gets the ID of the arena that was created last.
        /// </summary>
        public long LastArenaId
            => (long)_arenaEvents.Last(e => e.Name == "ArenaCreated").Payload[0]!;

        /// <summary>
        /// Gets how many blocks and pages are in use after all pending finalizers ran.
        /// </summary>
        public (int Blocks, int Pages) MeasureInUse()
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();

            JsonMemory.Return(JsonMemoryKind.Arena, JsonMemory.RentArenaBlock());
            JsonMemory.Return(JsonMemoryKind.Arena, JsonMemory.Rent(JsonMemoryKind.Arena));

            return (
                _inUse[FixedSizeArrayPoolKinds.ArenaBlock],
                _inUse[FixedSizeArrayPoolKinds.JsonMemory]);
        }

        /// <summary>
        /// Gets the rent, seal and abandon events of an arena without the arena ID.
        /// </summary>
        public string[] GetMemoryEvents(long arenaId)
            => _arenaEvents
                .Where(e => e.Name is "MemoryRented" or "ArenaSealed" or "ArenaAbandoned"
                    && (long)e.Payload[0]! == arenaId)
                .Select(e => $"{e.Name} {string.Join(' ', e.Payload.Skip(1))}")
                .ToArray();

        /// <summary>
        /// Gets the names of the rent and return events of the block that was rented last.
        /// </summary>
        public string?[] GetEventsOfLastRentedBlock()
        {
            var blockId = _poolEvents
                .Last(e => e.Name == "BufferRented"
                    && (int)e.Payload[2]! == FixedSizeArrayPoolKinds.ArenaBlock)
                .Payload[0];

            return _poolEvents
                .Where(e => e.Name is "BufferRented" or "BufferReturned"
                    && Equals(e.Payload[0], blockId))
                .Select(e => e.Name)
                .ToArray();
        }

        protected override void OnEventSourceCreated(EventSource eventSource)
        {
            if (eventSource.Name is ArenaSourceName or PoolSourceName)
            {
                _sources.Add(eventSource);
                EnableEvents(eventSource, EventLevel.Verbose, EventKeywords.All);
            }
        }

        protected override void OnEventWritten(EventWrittenEventArgs eventData)
        {
            var payload = eventData.Payload?.ToArray() ?? [];

            if (eventData.EventSource.Name == ArenaSourceName)
            {
                _arenaEvents.Enqueue((eventData.EventName, payload));

                if (eventData.EventName == "MemoryRented")
                {
                    MemoryRented?.Invoke();
                }
            }
            else
            {
                _poolEvents.Enqueue((eventData.EventName, payload));

                if (eventData.EventName == "BufferReturned")
                {
                    _inUse[(int)payload[2]!] = (int)payload[3]!;
                }
            }
        }

        public override void Dispose()
        {
            foreach (var source in _sources)
            {
                DisableEvents(source);
            }

            base.Dispose();
        }
    }

    /// <summary>
    /// Runs an action whenever the pool reports a page that the thread <see cref="ThreadId"/> has
    /// rented.
    /// </summary>
    private sealed class PageRentedListener : EventListener
    {
        private readonly Action _onPageRented;
        private int _rentCount;

        public PageRentedListener(Action onPageRented)
        {
            _onPageRented = onPageRented;
            EnableEvents(JsonMemoryEventSource.Log, EventLevel.Verbose);
        }

        public int ThreadId { get; set; }

        /// <summary>
        /// Gets how many pages all threads have rented from the pool.
        /// </summary>
        public int RentCount => Volatile.Read(ref _rentCount);

        protected override void OnEventWritten(EventWrittenEventArgs eventData)
        {
            if (eventData.EventName != nameof(JsonMemoryEventSource.BufferRented))
            {
                return;
            }

            Interlocked.Increment(ref _rentCount);

            if (Environment.CurrentManagedThreadId == ThreadId)
            {
                _onPageRented();
            }
        }
    }
}
