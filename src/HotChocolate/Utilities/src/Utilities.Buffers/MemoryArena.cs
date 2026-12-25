using static HotChocolate.Buffers.MemoryArenaEventSource;

namespace HotChocolate.Buffers;

/// <summary>
/// A scope-bound bump allocator that carves <see cref="MemorySegment"/> slabs out of pages rented
/// from <see cref="JsonMemory"/>. Pages are released in a single operation when the arena is disposed.
/// </summary>
/// <remarks>
/// <para>
/// A page is a block of <see cref="JsonMemory.ArenaBlockSize"/> bytes. It is a large page of
/// <see cref="JsonMemory.BufferSize"/> bytes when the slab does not fit into a block, or when the
/// arena has already rented or skipped as many blocks as fit into a large page.
/// </para>
/// <para>
/// The arena remembers the rest of one page it does not stand on, the spare room. It is replaced
/// when the arena leaves or adds a page with a larger rest, and only <see cref="RentDetached"/>
/// rents from it. A slab from the spare room can take the place of a slab in a new block. The arena
/// then skips that block, and rents it once another slab needs its room.
/// </para>
/// <para>
/// An arena is bound to a single execution scope, for example a request or a single subscription
/// event. <see cref="Rent(int)"/> is thread-safe while the arena is open, and the memory it hands out
/// stays valid until the arena is disposed.
/// </para>
/// <para>
/// The lifecycle is open, then sealed, then disposed. <see cref="Seal"/> marks the transition from
/// the writer phase to a stable reader phase: no further rentals are accepted, but the memory
/// already handed out stays valid. <see cref="Dispose()"/> after <see cref="Seal"/> returns the pages
/// to the pool for reuse. <see cref="Dispose()"/> without a prior <see cref="Seal"/> intentionally
/// abandons the pages instead of returning them, so abandoned work that may still read or write
/// them cannot collide with another scope that reuses a pooled array. An arena must not be used
/// after it has been disposed.
/// </para>
/// </remarks>
internal sealed class MemoryArena : IMemoryArena, IDisposable
{
    // The cursor packs (pageIndex, offset) into a single word so the pair advances atomically:
    // the high 32 bits are the current page index, the low 32 bits the bump offset into that page.
    // A page index of -1 means the arena stands on no page, or on a skipped block when the offset
    // is greater than 0. The page index changes only under the lock and only to -1 or to the index
    // of a page that was just added, so no state with a page ever occurs again after the arena has
    // left that page.
    private const long InitialState = -1L << 32;

    // An arena that has rented or skipped this many blocks rents only large pages.
    private const int BlockLimit = JsonMemory.BufferSize / JsonMemory.ArenaBlockSize;

    // The arena advances through these phases. Open accepts rentals; sealed stops new rentals but
    // keeps handed-out memory valid; disposed has released its pages. The phase only moves forward.
    private const int Open = 0;
    private const int Sealed = 1;
    private const int Disposed = 2;

    // A process-wide counter assigns each arena a stable ID so the lifecycle ledger can correlate
    // every rent, grow, seal and abandon back to the arena that performed it.
    private static long s_nextId;

#if NET10_0_OR_GREATER
    private readonly Lock _lock = new();
#else
    private readonly object _lock = new();
#endif
    private MemorySegment[][]? _tables;
    private int _tableCount;
    private readonly long _id = Interlocked.Increment(ref s_nextId);
    private byte[][] _pages = new byte[4][];
    private long _state = InitialState;
    private int _pageCount;
    private int _phase;
    private long _rentCount;
    private long _rentBytes;

    // Counts the rented and the skipped blocks up to the block limit.
    private byte _blockCount;

    // The spare room is the last _spareRoom bytes of the page at _sparePageIndex, which is never
    // the current page. Both fields are written only under the lock.
    private byte _sparePageIndex;
    private ushort _spareRoom;

    /// <summary>
    /// Initializes a new instance of <see cref="MemoryArena"/>.
    /// </summary>
    public MemoryArena()
    {
        if (Log.IsEnabled())
        {
            Log.ArenaCreated(_id);
        }
    }

    /// <summary>
    /// Gets the number of pages this arena currently holds.
    /// </summary>
    internal int RentedPageCount => _pageCount;

    /// <summary>
    /// Gets the number of segment tables this arena currently tracks.
    /// </summary>
    internal int RentedTableCount
    {
        get
        {
            lock (_lock)
            {
                return _tableCount;
            }
        }
    }

    /// <summary>
    /// Gets a value indicating whether this arena has been disposed.
    /// </summary>
    internal bool IsDisposed => Volatile.Read(ref _phase) == Disposed;

    /// <summary>
    /// Gets a value indicating whether this arena has been sealed.
    /// </summary>
    internal bool IsSealed => Volatile.Read(ref _phase) == Sealed;

    /// <summary>
    /// Rents a slab of <paramref name="size"/> bytes carved from one of the arena's pages.
    /// </summary>
    /// <remarks>
    /// This method is safe to call concurrently while the arena is open. The returned memory
    /// remains valid until the arena is disposed. Calling it after the arena has been sealed or
    /// disposed throws.
    /// </remarks>
    /// <param name="size">
    /// The number of bytes to rent. Must not exceed <see cref="JsonMemory.BufferSize"/>.
    /// </param>
    /// <returns>A segment of exactly <paramref name="size"/> bytes.</returns>
    public MemorySegment Rent(int size)
    {
        TryRent(size, canLeaveLargePage: true, canUseSpareRoom: false, out var segment);
        return segment;
    }

    /// <summary>
    /// Rents a slab of <paramref name="size"/> bytes like <see cref="Rent(int)"/>, but takes it
    /// from the spare room when it fits there and would otherwise lie in a new or a skipped block.
    /// The slabs rented before and after it can lie on another page.
    /// </summary>
    /// <param name="size">
    /// The number of bytes to rent. Must not exceed <see cref="JsonMemory.BufferSize"/>.
    /// </param>
    /// <returns>A segment of exactly <paramref name="size"/> bytes.</returns>
    internal MemorySegment RentDetached(int size)
    {
        TryRent(size, canLeaveLargePage: true, canUseSpareRoom: true, out var segment);
        return segment;
    }

    /// <summary>
    /// Rents a slab of <paramref name="size"/> bytes like <see cref="Rent(int)"/>, but returns
    /// <c>false</c> when the current page is a large page that has no room for the slab.
    /// </summary>
    /// <param name="size">
    /// The number of bytes to rent. Must not exceed <see cref="JsonMemory.BufferSize"/>.
    /// </param>
    /// <param name="segment">The rented slab, or the default value when nothing was rented.</param>
    internal bool TryRentWithoutLeavingLargePage(int size, out MemorySegment segment)
        => TryRent(size, canLeaveLargePage: false, canUseSpareRoom: false, out segment);

    private bool TryRent(
        int size,
        bool canLeaveLargePage,
        bool canUseSpareRoom,
        out MemorySegment segment)
    {
        if (size < 0 || size > JsonMemory.BufferSize)
        {
            throw new ArgumentOutOfRangeException(
                nameof(size),
                size,
                $"The size must be between 0 and {JsonMemory.BufferSize}.");
        }

        MemorySegment rented;

        while (!TryRentFromCurrentPage(size, out rented, out var pageLength))
        {
            if (canUseSpareRoom && TryRentFromSpareRoom(size, out rented))
            {
                break;
            }

            if (!canLeaveLargePage && pageLength == JsonMemory.BufferSize)
            {
                segment = default;
                return false;
            }

            if (TryRentFromNewPage(
                size,
                foundPage: pageLength > 0,
                canLeaveLargePage,
                canUseSpareRoom,
                out rented))
            {
                break;
            }

            // The arena is no longer open, or another thread has changed its pages.
        }

        // The arena may have been sealed or disposed during the rental, and a dispose may already
        // have released the page of the slab, so the caller gets the slab only after this check.
        ThrowIfNotOpen();

        // Count this rental for the seal-time summary. The plain static flag keeps the disabled
        // path to a single field read and a not-taken branch; the counters are interlocked because
        // concurrent threads bump the same arena.
        if (IsTracingEnabled)
        {
            Interlocked.Increment(ref _rentCount);
            Interlocked.Add(ref _rentBytes, size);
        }

        segment = rented;
        return true;
    }

    /// <summary>
    /// Claims a slab of the current page. Returns <c>false</c> when that page has no room for it.
    /// The <paramref name="pageLength"/> is 0 when the arena stands on no page or a skipped block.
    /// </summary>
    private bool TryRentFromCurrentPage(int size, out MemorySegment segment, out int pageLength)
    {
        while (true)
        {
            // The phase is read on every attempt, so a rental that loses against a concurrent seal
            // or dispose throws instead of retrying.
            ThrowIfNotOpen();

            // The state is read before the page. A page is added before the state refers to it, so
            // it is missing only when the page index is -1 or the arena was disposed.
            var state = Volatile.Read(ref _state);
            var pageIndex = (int)(state >> 32);
            var offset = (int)state;
            var page = GetPage(pageIndex);

            if (page is null)
            {
                segment = default;
                pageLength = 0;
                return false;
            }

            pageLength = page.Length;

            if (size > pageLength - offset)
            {
                segment = default;
                return false;
            }

            // claim [offset, offset + size) by advancing the cursor atomically.
            var next = ((long)pageIndex << 32) | (uint)(offset + size);

            if (Interlocked.CompareExchange(ref _state, next, state) == state)
            {
                segment = new MemorySegment(page, offset, size);
                return true;
            }

            // another thread advanced the cursor first; retry.
        }
    }

    /// <summary>
    /// Claims a slab of the spare room. Returns <c>false</c> when the slab does not fit into it or
    /// would not lie in a block without the spare room.
    /// </summary>
    private bool TryRentFromSpareRoom(int size, out MemorySegment segment)
    {
        // The answer is only a hint here, it is checked again under the lock.
        if (CanUseSpareRoom(size))
        {
            lock (_lock)
            {
                ThrowIfNotOpen();
                return TryClaimSpareRoom(size, out segment);
            }
        }

        segment = default;
        return false;
    }

    // Claims a slab of the spare room and changes the cursor and the block count as if the slab had
    // been rented without the spare room. Called under the arena lock.
    private bool TryClaimSpareRoom(int size, out MemorySegment segment)
    {
        if (!CanUseSpareRoom(size))
        {
            segment = default;
            return false;
        }

        var state = Volatile.Read(ref _state);
        var currentPage = GetPage((int)(state >> 32));
        var room = GetRoom(currentPage, state);
        var page = _pages[_sparePageIndex];
        segment = new MemorySegment(page, page.Length - _spareRoom, size);
        _spareRoom = (ushort)(_spareRoom - size);

        if (size <= room)
        {
            // The slab takes the place of a slab in the skipped block.
            Interlocked.Exchange(ref _state, state + size);
            return true;
        }

        CountBlock();

        if (JsonMemory.ArenaBlockSize - size >= room)
        {
            LeaveCurrentPage(currentPage, InitialState | (uint)size);
        }

        return true;
    }

    // Tells whether the slab fits into the spare room and would otherwise lie in a new or the
    // skipped block. A slab of 0 bytes never does, because there may be no page yet.
    private bool CanUseSpareRoom(int size)
    {
        if (size == 0 || size > Volatile.Read(ref _spareRoom))
        {
            return false;
        }

        var state = Volatile.Read(ref _state);

        return size > GetRoom(GetPage((int)(state >> 32)), state)
            ? GetNewPageLength(size) == JsonMemory.ArenaBlockSize
            : state < 0;
    }

    /// <summary>
    /// Rents the skipped block and claims a slab of it. Returns <c>false</c> when the arena is not
    /// open or does not stand on a skipped block with room for the slab.
    /// </summary>
    private bool TryRentFromSkippedBlock(int size, out MemorySegment segment)
    {
        int? pageId;
        FixedSizeArrayPool.ArraySource source;

        // The block is rented under the lock, so of all threads that need it only one rents it.
        lock (_lock)
        {
            var state = Volatile.Read(ref _state);

            if (Volatile.Read(ref _phase) != Open || state >= 0 || size > GetRoom(null, state))
            {
                segment = default;
                return false;
            }

            var page = JsonMemory.RentArenaBlockWithoutEvents(out pageId, out source);
            var offset = (int)state;
            var newState = ((long)AddPage(page) << 32) | (uint)(offset + size);
            Interlocked.Exchange(ref _state, newState);
            segment = new MemorySegment(page, offset, size);
        }

        // A listener may close the arena or wait for a thread that needs the lock, so the events
        // follow the release of the lock and do not use the page.
        JsonMemory.ReportArenaBlockRental(pageId, source);

        if (Log.IsEnabled())
        {
            Log.MemoryRented(_id, JsonMemory.ArenaBlockSize);
        }

        return true;
    }

    /// <summary>
    /// Adds a page to the arena and rents the slab from it. The page takes the place of the skipped
    /// block when that block has room for the slab. Returns <c>false</c> without adding a page when
    /// the arena is not open, when its current page has room for the slab, or when that page is a
    /// large page and <paramref name="canLeaveLargePage"/> is <c>false</c>. Also returns
    /// <c>false</c> when the arena stands on a page although <paramref name="foundPage"/> is
    /// <c>false</c>, because that page was not tried yet.
    /// </summary>
    private bool TryRentFromNewPage(
        int size,
        bool foundPage,
        bool canLeaveLargePage,
        bool canUseSpareRoom,
        out MemorySegment segment)
    {
        var cursor = Volatile.Read(ref _state);

        if (cursor < 0)
        {
            if (size <= GetRoom(null, cursor))
            {
                return TryRentFromSkippedBlock(size, out segment);
            }
        }
        else if (!foundPage)
        {
            segment = default;
            return false;
        }

        // Rent the page outside the lock, so other rentals do not wait while it is allocated.
        // Concurrent rentals can therefore exceed the block limit.
        var pageLength = GetNewPageLength(size);
        var page = pageLength == JsonMemory.ArenaBlockSize
            ? JsonMemory.RentArenaBlock()
            : JsonMemory.Rent(JsonMemoryKind.Arena);
        var added = false;
        var claimed = false;
        segment = default;

        lock (_lock)
        {
            if (Volatile.Read(ref _phase) == Open)
            {
                // Other threads may still claim slabs of the current page, so its room can shrink
                // while the lock is held, but it cannot grow.
                var state = Volatile.Read(ref _state);
                var currentPage = GetPage((int)(state >> 32));
                var room = GetRoom(currentPage, state);

                if (canUseSpareRoom && TryClaimSpareRoom(size, out segment))
                {
                    claimed = true;
                }
                else if (size > room
                    && (canLeaveLargePage || currentPage?.Length != JsonMemory.BufferSize))
                {
                    var newIndex = AddPage(page);
                    var newRoom = pageLength - size;

                    if (pageLength == JsonMemory.ArenaBlockSize)
                    {
                        CountBlock();
                    }

                    // The arena stays in the current page when that page has more room left.
                    if (newRoom >= room)
                    {
                        LeaveCurrentPage(currentPage, ((long)newIndex << 32) | (uint)size);
                    }
                    else
                    {
                        KeepSpareRoom(newIndex, newRoom);
                    }

                    segment = new MemorySegment(page, 0, size);
                    added = true;
                }
            }
        }

        if (!added)
        {
            // No slab of the page was handed out, so it can go back to the pool.
            JsonMemory.Return(JsonMemoryKind.Arena, page);
            return claimed;
        }

        // A listener may close the arena or wait for a thread that needs the lock, so the event
        // follows the release of the lock and does not use the page.
        if (Log.IsEnabled())
        {
            Log.MemoryRented(_id, pageLength);
        }

        return true;
    }

    // Returns the length of the page that a slab gets when it does not fit into the current page.
    private int GetNewPageLength(int size)
        => size <= JsonMemory.ArenaBlockSize && _blockCount < BlockLimit
            ? JsonMemory.ArenaBlockSize
            : JsonMemory.BufferSize;

    // Returns the room left in the current page, which is null when the arena stands on no page.
    // The room is then that of the skipped block, or -1 when there is none.
    private static int GetRoom(byte[]? currentPage, long state)
    {
        var offset = (int)state;

        if (currentPage is not null)
        {
            return currentPage.Length - offset;
        }

        return offset > 0 ? JsonMemory.ArenaBlockSize - offset : -1;
    }

    // Changes the state and keeps the rest of the current page, which is null when the arena stands
    // on no page. Called under the arena lock.
    private void LeaveCurrentPage(byte[]? currentPage, long newState)
    {
        // Other threads can claim slabs of the page until the exchange, so only the exchanged
        // state tells how much room is left there.
        var oldState = Interlocked.Exchange(ref _state, newState);

        if (currentPage is not null)
        {
            KeepSpareRoom((int)(oldState >> 32), currentPage.Length - (int)oldState);
        }
    }

    // Makes the last bytes of a page the spare room when they are more than the arena already
    // keeps. Pages with an index above 255 are not kept. Called under the arena lock.
    private void KeepSpareRoom(int pageIndex, int room)
    {
        if (room > _spareRoom && pageIndex <= byte.MaxValue)
        {
            // The room is less than half a large page, because a slab that was larger than the room
            // had to fit into a page together with it.
            _sparePageIndex = (byte)pageIndex;
            _spareRoom = (ushort)room;
        }
    }

    // Called under the arena lock.
    private void CountBlock()
    {
        if (_blockCount < BlockLimit)
        {
            _blockCount++;
        }
    }

    // Returns null when the page index is -1 or when the arena has released its pages.
    private byte[]? GetPage(int pageIndex)
    {
        var pages = Volatile.Read(ref _pages);
        return (uint)pageIndex < (uint)pages.Length ? pages[pageIndex] : null;
    }

    // Adds the page to the arena and returns its index. Called under the arena lock.
    private int AddPage(byte[] page)
    {
        var newIndex = _pageCount;

        if (newIndex == _pages.Length)
        {
            var grown = new byte[_pages.Length * 2][];
            Array.Copy(_pages, grown, _pageCount);
            Volatile.Write(ref _pages, grown);
        }

        _pages[newIndex] = page;
        _pageCount = newIndex + 1;

        return newIndex;
    }

    private void ThrowIfNotOpen()
    {
        var phase = Volatile.Read(ref _phase);

#if NET10_0_OR_GREATER
        ObjectDisposedException.ThrowIf(phase == Disposed, this);
#else
        if (phase == Disposed)
        {
            throw new ObjectDisposedException(nameof(MemoryArena));
        }
#endif

        if (phase == Sealed)
        {
            throw new InvalidOperationException(
                "The memory arena has been sealed and no longer accepts rentals.");
        }
    }

    /// <summary>
    /// Rents a cleared <see cref="MemorySegment"/> table of at least
    /// <paramref name="minLength"/> entries.
    /// The table's lifetime is bound to the arena: the arena reclaims it when it is disposed, so the
    /// caller must not return the table itself.
    /// </summary>
    /// <param name="minLength">The minimum number of entries the table must hold.</param>
    /// <returns>
    /// A table of at least <paramref name="minLength"/> entries, all initialized to their default
    /// value.
    /// </returns>
    public MemorySegment[] RentSegmentTable(int minLength)
    {
        var table = MemorySegmentTablePool.Rent(minLength);

        lock (_lock)
        {
            // Rent the tracker on the first table. Each arena keeps one tracker for its lifetime and
            // returns it on seal, so tracking adds no per-request allocation once the pool is warm.
            _tables ??= MemorySegmentTableTrackerPool.Rent();

            if (_tableCount == _tables.Length)
            {
                GrowTracker();
            }

            _tables[_tableCount++] = table;
        }

        if (Log.IsEnabled())
        {
            Log.ArrayRented(_id, table.Length);
        }

        return table;
    }

    // Grows the tracker when a request rents more tables than the current tracker holds. The old
    // tracker is returned once its entries are copied (the pool parks a pooled-capacity one and
    // drops an already-grown one), so growing past a pooled tracker does not drain the pool. The
    // grown array is a plain allocation that the pool drops on its next return. Rare cold path,
    // called under the arena lock.
    private void GrowTracker()
    {
        var old = _tables!;
        var grown = new MemorySegment[old.Length * 2][];
        Array.Copy(old, grown, _tableCount);
        _tables = grown;

        MemorySegmentTableTrackerPool.Return(old, _tableCount);
    }

    /// <summary>
    /// Grows the given <see cref="MemorySegment"/> table to twice its current length, copying the
    /// existing entries into the new table. The new table's lifetime is bound to the arena just like
    /// the original, so the caller must not return either table itself.
    /// </summary>
    /// <param name="table">The table to grow. On return it references the larger table.</param>
    public void GrowSegmentTable(ref MemorySegment[] table)
    {
        var grown = MemorySegmentTablePool.Rent(table.Length * 2);
        Array.Copy(table, grown, table.Length);

        var old = table;

        lock (_lock)
        {
            // Replace the tracked table in place: the old array is no longer tracked, the new one is,
            // so a later dispose does not return either array twice.
            var tables = _tables;
            for (var i = 0; i < _tableCount; i++)
            {
                if (ReferenceEquals(tables![i], old))
                {
                    tables[i] = grown;
                    break;
                }
            }
        }

        // The old array is returned now: its entries have been copied into the grown table and no
        // tracking still references it, so there is no double-return on dispose.
        MemorySegmentTablePool.Return(old);

        if (Log.IsEnabled())
        {
            Log.ArrayGrown(_id, old.Length, grown.Length);
        }

        table = grown;
    }

    /// <summary>
    /// Seals the arena so that no further <see cref="Rent(int)"/> calls are accepted. The memory already
    /// handed out stays valid. Sealing marks the transition from the writer phase to a stable reader
    /// phase and is what makes a later <see cref="Dispose()"/> safe to return pages to the pool.
    /// Sealing is idempotent.
    /// </summary>
    public void Seal() => Interlocked.CompareExchange(ref _phase, Sealed, Open);

    /// <summary>
    /// Releases the arena's pages. If the arena was sealed the pages are returned to
    /// <see cref="JsonMemory"/> for reuse. If it was not sealed the pages are abandoned instead of
    /// returned, so abandoned work that may still hold a <see cref="MemorySegment"/> into them
    /// cannot collide with another scope that reuses a pooled array.
    /// </summary>
    public void Dispose()
    {
        GC.SuppressFinalize(this);
        Dispose(disposing: true);
    }

    private void Dispose(bool disposing)
    {
        // Move to the disposed phase exactly once. The previous phase tells us whether the arena
        // was sealed. A sealed arena returns its pages to the pool, but only on the deterministic
        // dispose path. The finalizer is a leak backstop and always abandons, because it cannot
        // prove that no handed-out segment still references a page.
        var previous = Interlocked.Exchange(ref _phase, Disposed);

        if (previous == Disposed)
        {
            return;
        }

        var reclaim = disposing && (previous == Sealed);

        byte[][] pages;
        int count;
        MemorySegment[][]? tables;
        int tableCount;

        lock (_lock)
        {
            pages = _pages;
            count = _pageCount;

            // Detach the tracker before clearing tracking so the reclaim path can return the tables
            // and the tracker outside the lock. The abandon path drops both on the floor for the GC.
            tables = _tables;
            tableCount = _tableCount;
            _tables = null;
            _tableCount = 0;

            // The state is reset before any page is released, so a concurrent rental can no longer
            // claim a slab and fails as disposed.
            Interlocked.Exchange(ref _state, InitialState);
            Volatile.Write(ref _pages, []);
            _pageCount = 0;
            _blockCount = 0;
            _spareRoom = 0;
        }

        if (reclaim)
        {
            // The pages belong to the pool once they are returned, so they are counted before.
            var isTraced = Log.IsEnabled();
            var byteCount = isTraced ? GetByteCount(count, CountBlocks(pages, count)) : 0;

            if (count > 0)
            {
                JsonMemory.Return(JsonMemoryKind.Arena, pages, count);
            }

            // The arena owns the tables, so on a sealed deterministic dispose it returns them to
            // the pool as one batch and then returns the tracker itself. The abandon path below
            // intentionally skips this, because a live document may still index into a table.
            if (tables is not null)
            {
                MemorySegmentTablePool.ReturnBatch(tables.AsSpan(0, tableCount));
                MemorySegmentTableTrackerPool.Return(tables, tableCount);
            }

            if (isTraced)
            {
                Log.ArenaSealed(
                    _id,
                    count,
                    byteCount,
                    tableCount,
                    Interlocked.Read(ref _rentCount),
                    Interlocked.Read(ref _rentBytes));
            }

            return;
        }

        var blockCount = CountBlocks(pages, count);
        var largePageCount = count - blockCount;

        // The abandon event is emitted before the count check so that tables rented without a page
        // are still recorded as abandoned.
        if (Log.IsEnabled())
        {
            Log.ArenaAbandoned(
                _id,
                count,
                GetByteCount(count, blockCount),
                tableCount,
                disposing ? 0 : 1);
        }

        if (blockCount > 0)
        {
            JsonMemory.AbandonArenaBlocks(blockCount);
        }

        if (largePageCount > 0)
        {
            JsonMemory.Abandon(JsonMemoryKind.Arena, largePageCount);
        }
    }

    private static int CountBlocks(byte[][] pages, int pageCount)
    {
        var blockCount = 0;

        foreach (var page in pages.AsSpan(0, pageCount))
        {
            if (page.Length == JsonMemory.ArenaBlockSize)
            {
                blockCount++;
            }
        }

        return blockCount;
    }

    private static long GetByteCount(int pageCount, int blockCount)
        => ((long)blockCount * JsonMemory.ArenaBlockSize)
            + ((long)(pageCount - blockCount) * JsonMemory.BufferSize);

    ~MemoryArena() => Dispose(disposing: false);
}
