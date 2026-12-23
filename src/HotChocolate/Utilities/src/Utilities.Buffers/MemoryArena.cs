#if NET10_0_OR_GREATER
using System.Runtime.CompilerServices;
#endif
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
/// arena already holds as many blocks as fit into a large page.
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
    // A page index of -1 means no page has been rented yet. The page index changes only under the
    // lock and only to the index of a page that was just added, so no state ever occurs again after
    // the arena has moved on to another page.
    private const long InitialState = -1L << 32;

    // An arena that holds this many blocks rents only large pages.
    private const int BlockLimit = JsonMemory.BufferSize / JsonMemory.ArenaBlockSize;

    // The arena itself holds this many pages in place of a page table.
    private const int InlinePageCount = 7;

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
    private InlinePages _inlinePages;
#else
    private readonly object _lock = new();
    private readonly byte[]?[] _inlinePages = new byte[InlinePageCount][];
#endif

    // Holds the pages after the inline ones: null when there are none, a byte[] when it is a single
    // page, and a byte[][] table when there are more.
    private object? _overflow;
    private MemorySegment[][]? _tables;
    private int _tableCount;
    private readonly long _id = Interlocked.Increment(ref s_nextId);
    private long _state = InitialState;
    private int _pageCount;
    private int _blockCount;
    private int _phase;
    private long _rentCount;
    private long _rentBytes;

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
        TryRent(size, canLeaveLargePage: true, out var segment);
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
        => TryRent(size, canLeaveLargePage: false, out segment);

    private bool TryRent(int size, bool canLeaveLargePage, out MemorySegment segment)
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
            if (!canLeaveLargePage && pageLength == JsonMemory.BufferSize)
            {
                segment = default;
                return false;
            }

            if (TryRentFromNewPage(size, canLeaveLargePage, out rented))
            {
                break;
            }

            // The arena is no longer open, or another thread has added a page.
        }

        // A dispose during the rental may already have released the page of the slab, so the caller
        // gets the slab only after this check.
        ThrowIfDisposed(Volatile.Read(ref _phase));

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
    /// The <paramref name="pageLength"/> is 0 when the arena has no page.
    /// </summary>
    private bool TryRentFromCurrentPage(int size, out MemorySegment segment, out int pageLength)
    {
        while (true)
        {
            // The phase is read on every attempt, so a rental that loses against a concurrent seal
            // or dispose throws instead of retrying.
            var phase = Volatile.Read(ref _phase);
            ThrowIfDisposed(phase);

            if (phase == Sealed)
            {
                throw new InvalidOperationException(
                    "The memory arena has been sealed and no longer accepts rentals.");
            }

            // The state is read before the page. A page is added before the state refers to it, so
            // it is missing only when no page has been rented yet or the arena was disposed.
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
    /// Adds a page to the arena and rents the slab from its start. Returns <c>false</c> without
    /// adding a page when the arena is not open, when its current page has room for the slab, when
    /// that page is a large page and <paramref name="canLeaveLargePage"/> is <c>false</c>, or when
    /// another thread has added the last block that the arena may hold.
    /// </summary>
    private bool TryRentFromNewPage(int size, bool canLeaveLargePage, out MemorySegment segment)
    {
        // Rent the page outside the lock: allocation must never happen while the lock is held.
        // The block limit is checked again under the lock.
        var page = size <= JsonMemory.ArenaBlockSize && _blockCount < BlockLimit
            ? JsonMemory.RentArenaBlock()
            : JsonMemory.Rent(JsonMemoryKind.Arena);
        var added = false;

        lock (_lock)
        {
            if (Volatile.Read(ref _phase) == Open)
            {
                // Other threads may still claim slabs of the current page, so its room can shrink
                // while the lock is held, but it cannot grow.
                var state = Volatile.Read(ref _state);
                var currentPage = GetPage((int)(state >> 32));
                var room = currentPage is null ? -1 : currentPage.Length - (int)state;

                if (size > room
                    && (canLeaveLargePage || currentPage?.Length != JsonMemory.BufferSize)
                    && (page.Length == JsonMemory.BufferSize || _blockCount < BlockLimit))
                {
                    var newIndex = AddPage(page);

                    // The arena stays in the current page when that page has more room left.
                    if (page.Length - size >= room)
                    {
                        Interlocked.Exchange(ref _state, ((long)newIndex << 32) | (uint)size);
                    }

                    added = true;

                    // A listener may rent from this arena, so the event follows the page change.
                    if (Log.IsEnabled())
                    {
                        Log.MemoryRented(_id, page.Length);
                    }
                }
            }
        }

        if (!added)
        {
            // No slab of the page was handed out, so it can go back to the pool.
            JsonMemory.Return(JsonMemoryKind.Arena, page);
            segment = default;
            return false;
        }

        segment = new MemorySegment(page, 0, size);
        return true;
    }

    // Returns null when the page index is -1 or when the arena has released its pages.
    private byte[]? GetPage(int pageIndex)
    {
        if (pageIndex < 0)
        {
            return null;
        }

        if (pageIndex < InlinePageCount)
        {
            return Volatile.Read(ref _inlinePages[pageIndex]);
        }

        var overflow = Volatile.Read(ref _overflow);
        return overflow is byte[][] table ? table[pageIndex - InlinePageCount] : (byte[]?)overflow;
    }

    // Adds the page to the arena and returns its index. Called under the arena lock.
    private int AddPage(byte[] page)
    {
        var newIndex = _pageCount;

        if (newIndex < InlinePageCount)
        {
            _inlinePages[newIndex] = page;
        }
        else if (newIndex == InlinePageCount)
        {
            Volatile.Write(ref _overflow, page);
        }
        else
        {
            AddPageToOverflowTable(page, newIndex - InlinePageCount);
        }

        _pageCount = newIndex + 1;

        if (page.Length == JsonMemory.ArenaBlockSize)
        {
            _blockCount++;
        }

        return newIndex;
    }

    private void AddPageToOverflowTable(byte[] page, int index)
    {
        if (_overflow is not byte[][] table)
        {
            table = new byte[8][];
            table[0] = (byte[])_overflow!;
        }
        else if (index == table.Length)
        {
            Array.Resize(ref table, index * 2);
        }

        table[index] = page;
        Volatile.Write(ref _overflow, table);
    }

    private void ThrowIfDisposed(int phase)
    {
#if NET10_0_OR_GREATER
        ObjectDisposedException.ThrowIf(phase == Disposed, this);
#else
        if (phase == Disposed)
        {
            throw new ObjectDisposedException(nameof(MemoryArena));
        }
#endif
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

        object? overflow;
        int count;
        int blockCount;
        MemorySegment[][]? tables;
        int tableCount;

        lock (_lock)
        {
            overflow = _overflow;
            count = _pageCount;
            blockCount = _blockCount;

            // Detach the tracker before clearing tracking so the reclaim path can return the tables
            // and the tracker outside the lock. The abandon path drops both on the floor for the GC.
            tables = _tables;
            tableCount = _tableCount;
            _tables = null;
            _tableCount = 0;

            // The state is reset before any page is released, so a concurrent rental can no longer
            // claim a slab and fails as disposed.
            Interlocked.Exchange(ref _state, InitialState);
            Volatile.Write(ref _overflow, null);
            _pageCount = 0;
            _blockCount = 0;
        }

        ReleaseInlinePages(Math.Min(count, InlinePageCount), reclaim);

        var largePageCount = count - blockCount;
        var byteCount = ((long)blockCount * JsonMemory.ArenaBlockSize)
            + ((long)largePageCount * JsonMemory.BufferSize);

        if (reclaim)
        {
            if (overflow is byte[][] table)
            {
                JsonMemory.Return(JsonMemoryKind.Arena, table, count - InlinePageCount);
            }
            else if (overflow is byte[] page)
            {
                JsonMemory.Return(JsonMemoryKind.Arena, page);
            }

            // The arena owns the tables, so on a sealed deterministic dispose it returns them to
            // the pool as one batch and then returns the tracker itself. The abandon path below
            // intentionally skips this, because a live document may still index into a table.
            if (tables is not null)
            {
                MemorySegmentTablePool.ReturnBatch(tables.AsSpan(0, tableCount));
                MemorySegmentTableTrackerPool.Return(tables, tableCount);
            }

            if (Log.IsEnabled())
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

        // The abandon event is emitted before the count check so that tables rented without a page
        // are still recorded as abandoned.
        if (Log.IsEnabled())
        {
            Log.ArenaAbandoned(
                _id,
                count,
                byteCount,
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

    // Removes the pages from the arena and returns them to the pool when they are reclaimed.
    private void ReleaseInlinePages(int count, bool reclaim)
    {
        for (var i = 0; i < count; i++)
        {
            var page = _inlinePages[i]!;
            _inlinePages[i] = null;

            if (reclaim)
            {
                JsonMemory.Return(JsonMemoryKind.Arena, page);
            }
        }
    }

    ~MemoryArena() => Dispose(disposing: false);

#if NET10_0_OR_GREATER
    [InlineArray(InlinePageCount)]
    private struct InlinePages
    {
        private byte[]? _element0;
    }
#endif
}
