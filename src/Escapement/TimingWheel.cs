using System.Numerics;
using System.Runtime.InteropServices;

namespace Escapement;

// A two-level hashed timing wheel.
// Due times are quantized up to whole ticks: an item fires on the first Advance whose tick reaches its due tick, never
// early and at most a tick late. A fine wheel holds the next revolution (slots ticks), so a fine slot holds only items
// due at the tick it is visited at and fires whole, with no comparison or sort. A coarse wheel holds later items by
// fine revolution and cascades a slot into the fine wheel when that revolution starts: an item moves about twice in
// its life, and Advance skips empty ticks and empty revolutions via occupancy bitmasks.
// Nodes live in parallel arrays (unmanaged metadata + items), linked by 1-based index into per-bucket FIFO lists with
// a free list: allocated lazily on first Schedule, no allocation once the pool has grown, and moving an item relinks
// its node in place.
/// <summary>
/// Holds items that fall due at given times, with O(1) schedule, move and remove. The owner supplies the clock by
/// calling <see cref="Advance"/>. Items fire in whole ticks: never early, and on the first call to reach their tick.
/// Not thread-safe.
/// </summary>
/// <typeparam name="T">The item, which is also its key: each can be scheduled once at a time.</typeparam>
public sealed class TimingWheel<T> where T : notnull
{
    private struct Bucket
    {
        public int Head;
        public int Tail;
    }

    private struct Node
    {
        public TimeSpan Due; // exact, for DueOf; firing goes by DueTick
        public long DueTick;
        public int Next;
        public int Prev;
        public int Bucket; // fine slots [0, slots), coarse slots [slots, 2 * slots)
    }

    private const int None = 0;

    private readonly int _slots;
    private readonly int _mask; // slots - 1: slots is a power of two, so slot and revolution are a mask and a shift
    private readonly int _shift;
    private readonly int _maskWords;
    private readonly long _tickLength;
    private readonly long _maxTick;
    private readonly Dictionary<T, int> _index;
    private Bucket[]? _buckets;
    private ulong[]? _occupied; // [0.._maskWords) fine, [_maskWords..2*_maskWords) coarse
    private Node[]? _nodes;
    private T[]? _items;
    private int _free = None;
    private int _used = 1; // 0 is None so freshly allocated buckets are zero-initialized empty
    private long _tick = -1; // the last tick Advance processed
    private long _nextTickAt; // (_tick + 1) * _tickLength, clamped to long.MaxValue

    /// <param name="tick">The resolution: due times are rounded up to a multiple of it.</param>
    /// <param name="slots">Ticks per revolution, a power of two. Items due within one revolution skip the coarse wheel.</param>
    /// <param name="comparer">Compares items; the default comparer if null.</param>
    public TimingWheel(TimeSpan tick, int slots, IEqualityComparer<T>? comparer = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(tick, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThan(slots, 2);
        if (!int.IsPow2(slots))
            throw new ArgumentOutOfRangeException(nameof(slots), slots, "a power of two");
        _tickLength = tick.Ticks;
        _maxTick = long.MaxValue / _tickLength;
        _slots = slots;
        _mask = slots - 1;
        _shift = int.Log2(slots);
        _maskWords = (slots + 63) >> 6;
        _index = new Dictionary<T, int>(comparer);
    }

    /// <summary>The number of items scheduled.</summary>
    public int Count => _index.Count;

    /// <summary>
    /// Schedules an item, or moves it if it is already scheduled. One that is already due fires when the clock reaches
    /// the next tick.
    /// </summary>
    public void Schedule(T item, TimeSpan due)
    {
        var dueTick = DueTickOf(due);
        ref var nodeRef = ref CollectionsMarshal.GetValueRefOrAddDefault(_index, item, out var exists);
        if (exists)
        {
            MoveNode(nodeRef, due, dueTick);
            return;
        }

        var node = Allocate();
        nodeRef = node;
        _items![node] = item;
        ref var n = ref _nodes![node];
        n.Due = due;
        n.DueTick = dueTick;
        Link(node, ref n, BucketOf(dueTick));
    }

    /// <summary>Moves an item; returns false if it is not scheduled.</summary>
    public bool TryReschedule(T item, TimeSpan due)
    {
        if (!_index.TryGetValue(item, out var node))
            return false;
        MoveNode(node, due, DueTickOf(due));
        return true;
    }

    /// <summary>Shifts an item's due time by <paramref name="delta"/>; returns false if it is not scheduled.</summary>
    public bool TryExtend(T item, TimeSpan delta)
    {
        if (!_index.TryGetValue(item, out var node))
            return false;
        var due = _nodes![node].Due + delta;
        MoveNode(node, due, DueTickOf(due));
        return true;
    }

    /// <summary>Removes an item before it fires; returns false if it is not scheduled.</summary>
    public bool Remove(T item) => Remove(item, out _);

    /// <summary>Removes an item and returns the due time it had, unrounded.</summary>
    public bool Remove(T item, out TimeSpan due)
    {
        if (!_index.Remove(item, out var node))
        {
            due = default;
            return false;
        }

        ref var n = ref _nodes![node];
        due = n.Due;
        Unlink(node, ref n);
        _items![node] = default!; // let the item go for the GC
        n.Next = _free;
        _free = node;
        return true;
    }

    /// <summary>The due time of an item, unrounded, or null if it is not scheduled.</summary>
    public TimeSpan? DueOf(T item) => _index.TryGetValue(item, out var node) ? _nodes![node].Due : null;

    /// <summary>Gets the due time of an item, unrounded.</summary>
    public bool TryGetDue(T item, out TimeSpan due)
    {
        if (_index.TryGetValue(item, out var node))
        {
            due = _nodes![node].Due;
            return true;
        }

        due = default;
        return false;
    }

    /// <summary>
    /// Moves the clock to <paramref name="now"/>, removes every item that fell due and appends them to
    /// <paramref name="due"/>, which is not cleared. Items come out tick by tick; order within a tick is usually
    /// scheduling order but is not guaranteed. A clock that goes backwards does nothing.
    /// </summary>
    public void Advance(TimeSpan now, List<T> due)
    {
        var nowTicks = now.Ticks;
        if (nowTicks < _nextTickAt)
            return;

        // Common case, a caller polling about once a tick: single tick step without 64-bit division
        if (nowTicks - _nextTickAt < _tickLength)
        {
            var tick = _tick + 1;
            if (_index.Count != 0)
            {
                if ((tick & _mask) == 0)
                {
                    var cSlot = (int)((tick >> _shift) & _mask);
                    if ((_occupied![_maskWords + (cSlot >> 6)] & (1UL << cSlot)) != 0)
                        Cascade(tick);
                }

                var bucket = (int)(tick & _mask);
                if ((_occupied![bucket >> 6] & (1UL << bucket)) != 0)
                    DrainFineBucket(bucket, due);
            }

            _tick = tick;
            _nextTickAt = tick < _maxTick ? (tick + 1) * _tickLength : long.MaxValue;
            return;
        }

        var nowTick = nowTicks / _tickLength;
        while (_tick < nowTick)
        {
            // nothing in either wheel, so no cascade can be missed by jumping
            if (_index.Count == 0)
            {
                _tick = nowTick;
                break;
            }

            var nextTick = _tick + 1;
            if ((nextTick & _mask) == 0)
            {
                var fullRevs = (nowTick - nextTick) >> _shift;
                if (fullRevs > 0 && IsFineEmpty())
                {
                    var skipRevs = NextOccupiedCoarseOffset((int)((nextTick >> _shift) & _mask));
                    if (skipRevs > 0)
                    {
                        var skip = Math.Min(fullRevs, skipRevs);
                        _tick += skip << _shift;
                        nextTick = _tick + 1;
                    }
                }

                var cSlot = (int)((nextTick >> _shift) & _mask);
                if ((_occupied![_maskWords + (cSlot >> 6)] & (1UL << cSlot)) != 0)
                    Cascade(nextTick);
            }

            var revBase = nextTick & ~_mask;
            var startSlot = (int)(nextTick & _mask);
            var remainingInRev = _mask - startSlot;
            var endSlot = nowTick - nextTick < remainingInRev
                ? (int)(nowTick & _mask)
                : _mask;

            DrainFineRange(revBase, startSlot, endSlot, due);
            _tick = revBase + endSlot;
        }

        _nextTickAt = _tick < _maxTick ? (_tick + 1) * _tickLength : long.MaxValue;
    }

    private void DrainFineRange(long revBase, int startSlot, int endSlot, List<T> due)
    {
        var wordIdx = startSlot >> 6;
        var endWord = endSlot >> 6;
        var word = _occupied![wordIdx] & (~0UL << startSlot);
        while (true)
        {
            if (wordIdx == endWord)
                word &= ~0UL >>> (63 - endSlot);

            while (word != 0)
            {
                var bit = BitOperations.TrailingZeroCount(word);
                word &= word - 1;
                var slot = (wordIdx << 6) + bit;
                _tick = revBase + slot;
                DrainFineBucket(slot, due);
            }

            if (wordIdx == endWord)
                break;
            word = _occupied[++wordIdx];
        }
    }

    private void DrainFineBucket(int bucket, List<T> due)
    {
        ref var b = ref _buckets![bucket];
        var node = b.Head;
        b.Head = None;
        b.Tail = None;
        _occupied![bucket >> 6] &= ~(1UL << bucket);
        while (node != None)
        {
            ref var n = ref _nodes![node];
            var next = n.Next;
            var item = _items![node];
            due.Add(item);
            _index.Remove(item);
            _items[node] = default!;
            n.Next = _free;
            _free = node;
            node = next;
        }
    }

    private bool IsFineEmpty()
    {
        for (var i = 0; i < _maskWords; i++)
            if (_occupied![i] != 0)
                return false;
        return true;
    }

    private int NextOccupiedCoarseOffset(int cSlot)
    {
        var startWord = cSlot >> 6;
        var word = _occupied![_maskWords + startWord] & (~0UL << cSlot);
        if (word != 0)
            return ((startWord << 6) + BitOperations.TrailingZeroCount(word)) - cSlot;

        var wordMask = _maskWords - 1;
        for (var k = 1; k <= _maskWords; k++)
        {
            var w = (startWord + k) & wordMask;
            word = _occupied[_maskWords + w];
            if (word != 0)
            {
                var foundSlot = (w << 6) + BitOperations.TrailingZeroCount(word);
                return foundSlot >= cSlot ? foundSlot - cSlot : (_slots - cSlot) + foundSlot;
            }
        }

        return _slots;
    }

    // the fine wheel starts the revolution beginning at tick: its coarse slot moves down
    private void Cascade(long tick)
    {
        var cSlot = (int)((tick >> _shift) & _mask);
        var bucket = _slots + cSlot;
        ref var b = ref _buckets![bucket];
        var node = b.Head;
        b.Head = None;
        b.Tail = None;
        _occupied![_maskWords + (cSlot >> 6)] &= ~(1UL << cSlot);
        while (node != None)
        {
            ref var n = ref _nodes![node];
            var next = n.Next;
            Link(node, ref n, BucketOf(n.DueTick));
            node = next;
        }
    }

    private long DueTickOf(TimeSpan due) =>
        due.Ticks <= 0 ? 0 : (due.Ticks - 1) / _tickLength + 1;

    private void MoveNode(int node, TimeSpan due, long dueTick)
    {
        ref var n = ref _nodes![node];
        n.Due = due;
        if (n.DueTick == dueTick)
            return; // same tick: same bucket, and its place in the bucket's order kept
        n.DueTick = dueTick;
        var bucket = BucketOf(dueTick);
        if (bucket == n.Bucket)
            return; // the same coarse slot: it is placed again when it cascades
        Unlink(node, ref n);
        Link(node, ref n, bucket);
    }

    // From next, the tick Advance processes next: due by then, next's own slot; due within the revolution from next, the
    // due tick's fine slot (visited first at that very tick); later, the coarse slot of its revolution, which cascades
    // before it is due. Cascade runs with _tick one before the revolution's first tick, so next is that tick.
    private int BucketOf(long dueTick)
    {
        var next = _tick + 1;
        return dueTick <= next ? (int)(next & _mask)
            : dueTick - next < _slots ? (int)(dueTick & _mask)
            : _slots + (int)((dueTick >> _shift) & _mask);
    }

    private void Link(int node, ref Node n, int bucket)
    {
        n.Bucket = bucket;
        n.Next = None;
        ref var b = ref _buckets![bucket];
        var tail = b.Tail;
        n.Prev = tail;
        if (tail == None)
        {
            b.Head = node;
            SetOccupied(bucket);
        }
        else
        {
            _nodes![tail].Next = node;
        }
        b.Tail = node;
    }

    private void Unlink(int node, ref Node n)
    {
        var bucket = n.Bucket;
        ref var b = ref _buckets![bucket];
        if (n.Prev == None)
            b.Head = n.Next;
        else
            _nodes![n.Prev].Next = n.Next;
        if (n.Next == None)
            b.Tail = n.Prev;
        else
            _nodes![n.Next].Prev = n.Prev;

        if (b.Head == None)
            ClearOccupied(bucket);
    }

    private void SetOccupied(int bucket)
    {
        if (bucket < _slots)
            _occupied![bucket >> 6] |= 1UL << bucket;
        else
        {
            var c = bucket - _slots;
            _occupied![_maskWords + (c >> 6)] |= 1UL << c;
        }
    }

    private void ClearOccupied(int bucket)
    {
        if (bucket < _slots)
            _occupied![bucket >> 6] &= ~(1UL << bucket);
        else
        {
            var c = bucket - _slots;
            _occupied![_maskWords + (c >> 6)] &= ~(1UL << c);
        }
    }

    private int Allocate()
    {
        if (_free != None)
        {
            var node = _free;
            _free = _nodes![node].Next;
            return node;
        }

        if (_nodes is null)
        {
            _buckets = new Bucket[2 * _slots];
            _occupied = new ulong[2 * _maskWords];
            _nodes = new Node[16];
            _items = new T[16];
        }
        else if (_used == _nodes.Length)
        {
            var newSize = _nodes.Length * 2;
            Array.Resize(ref _nodes, newSize);
            Array.Resize(ref _items, newSize);
        }

        return _used++;
    }
}
