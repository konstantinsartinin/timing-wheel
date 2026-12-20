# timing-wheel

A timing wheel for .NET: holds many items that expire at different times, and makes scheduling, moving and removing
them O(1). One file, no dependencies.

The namespace, `Escapement`, is the part of a mechanical clock that lets its wheel turn one tick at a time.

`PriorityQueue` is good at "what expires next", but removing or moving an entry means searching for it. That hurts when
many items leave early or have their time changed. If yours only ever get extended, there is
[a simpler way](#without-the-search).

## Usage

```csharp
using Escapement;

var wheel = new TimingWheel<string>(tick: TimeSpan.FromMilliseconds(20), slots: 256);

wheel.Schedule("session-1", TimeSpan.FromSeconds(30));
wheel.Schedule("session-2", TimeSpan.FromSeconds(30));

wheel.TryExtend("session-1", TimeSpan.FromSeconds(10)); // now due at 40 s
wheel.Remove("session-2");

var due = new List<string>();
wheel.Advance(TimeSpan.FromSeconds(40), due); // due: session-1
```

The wheel has no thread or timer of its own. Call `Advance` with your own clock, such as `Stopwatch.Elapsed`, which also
makes it easy to test.

## Benchmarks

Against `PriorityQueue`, with items expiring 20-300 s ahead. Mean times; neither side allocates.

| Operation | Items | PriorityQueue | TimingWheel |
|---|--:|--:|--:|
| Extend an item | 100 | 285 ns | 12 ns |
| | 10,000 | 21,333 ns | 15 ns |
| Remove an item and add it back | 100 | 53 ns | 24 ns |
| | 10,000 | 3,183 ns | 46 ns |
| Advance one 60 Hz frame | 100 | 3.9 ns | 4.4 ns |
| | 10,000 | 122 ns | 85 ns |

.NET 10.0.14, Core i9-11900K, Ubuntu on WSL 2. Run them with
`dotnet run -c Release --project benchmarks/Escapement.Benchmarks`.

If you never remove or move items, `PriorityQueue` is simpler and about as fast.

### Without the search

A queue can also avoid the search, in two ways:

- **Leave stale entries:** queue a new entry on every change, and skip the old one when it comes up.
- **Re-queue:** keep one entry per item and the real due time in a dictionary. When an entry comes up early, queue it
  again for the real time.

10,000 sessions with a 30 s timeout, some of them extended every 60 Hz frame. Mean time per frame:

| | 100 extensions | 1,000 extensions | Entries held | Memory held |
|---|--:|--:|--:|--:|
| Queue, searching | 284 µs | 3,192 µs | 10,000 | not measured |
| Queue, stale entries | 10.5 µs | 132 µs | 1,800,019 | 32.5 MB |
| Queue, re-queue | 2.8 µs | 22 µs | 10,000 | 0.7 MB |
| TimingWheel | 3.0 µs | 28 µs | 10,000 | 1.1 MB |

Entries and memory are for 1,000 extensions a frame (`-- memory` prints them).

**If due times only ever move later, use the re-queue version.** It is as fast as the wheel and about 20 lines. It
cannot move an item earlier, and a removed item's entry stays queued until its old time. Use the wheel when items also
leave early or move earlier.

## How it works

- Due times are rounded up to whole ticks, and each tick maps to a slot.
- A **fine** wheel holds the next `slots` ticks. Every item in a slot is due at the same tick, so the whole slot fires
  without comparing or sorting.
- A **coarse** wheel holds everything later, one slot per turn of the fine wheel. When a turn starts, its coarse slot
  moves down into the fine wheel. Items further out than the coarse wheel covers stay in it until their turn comes.
- Bitmasks mark the occupied slots, so long idle gaps are skipped instead of walked.
- Items live in pooled arrays linked by index. Once the arrays have grown, nothing allocates.

With 20 ms ticks and 256 slots, the fine wheel covers 5.12 s and the coarse wheel about 22 minutes. Later times still
work; those items are just moved again on each coarse turn.

## Limits

- **Not thread-safe.** Use it from one thread, or lock around it.
- **Rounded to ticks.** An item never fires early, but can fire up to one tick late, plus however long you take to call
  `Advance`.
- **Order within a tick is not guaranteed.** Items from different ticks always come out in order.
- **Items are their own keys**, so each can be scheduled only once at a time.

## Tests

`dotnet test`. One test runs 20,000 random operations against a simple model and checks that each item fires on exactly
the right call.

## Licence

MIT
