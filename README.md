![timing-wheel — O(1) hashed timing wheel for .NET](https://raw.githubusercontent.com/konstantinsartinin/timing-wheel/main/docs/hero.svg)

A timing wheel for .NET: holds many items that expire at different times, and makes scheduling, moving, and removing them **O(1)**. One file (`TimingWheel.cs`, 440 lines), zero dependencies.

The namespace, `Escapement`, is the part of a mechanical clock that lets its wheel turn one tick at a time.

`PriorityQueue` is great at *"what expires next"*, and terrible at *"actually, push that summon back 10 seconds"*—removing or moving an entry means searching for it. If your timers only ever get **extended**, skip straight to [the simpler trick that beat the wheel in one benchmark](#without-the-search).

> **Backstory:** [The summon expired on time. That was the bug](https://sartin.in/posts/timing-wheel.html)

## How it works

![Two-level hashed timing wheel: fine and coarse rings](https://raw.githubusercontent.com/konstantinsartinin/timing-wheel/main/docs/wheel.svg)

- **Rounded up to whole ticks:** due times never fire early, and fire at most one tick late (plus however long you take to call `Advance`).
- **Fine wheel:** holds the next `slots` ticks. Everything in a slot is due on the same tick, so the entire slot fires with zero sorting or comparison.
- **Coarse wheel:** holds everything further out, one slot per fine revolution. When a turn starts, its coarse slot cascades down into exact fine ticks.
- **Occupancy bitmasks:** empty ticks and empty revolutions are skipped instead of walked (an idle map waking up an hour later doesn't loop 180,000 times).
- **Zero steady-state allocations:** nodes live in pooled parallel arrays linked by 1-based index. Once the pool grows, nothing hits the GC.

With 20 ms ticks and 256 slots, the fine wheel covers **5.12 s** and the coarse wheel covers **~22 minutes**. Longer timers still work—they just ride around again until their revolution arrives.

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

The wheel has no background thread or timer of its own. You pass your own clock (`Stopwatch.Elapsed`, game tick, fake test clock) to `Advance`—which also makes testing delightfully deterministic.

## Benchmarks

![TimingWheel vs PriorityQueue benchmarks](https://raw.githubusercontent.com/konstantinsartinin/timing-wheel/main/docs/benchmarks.svg)

Against `PriorityQueue`, with items expiring 20–300 s ahead. Mean times; neither side allocates.

| Operation | Items | PriorityQueue | TimingWheel |
|---|--:|--:|--:|
| Extend an item | 100 | 285 ns | **12 ns** |
| | 10,000 | 21,333 ns | **15 ns** |
| Remove an item and add it back | 100 | 53 ns | **24 ns** |
| | 10,000 | 3,183 ns | **46 ns** |
| Advance one 60 Hz frame | 100 | **3.9 ns** | 4.4 ns |
| | 10,000 | 122 ns | **85 ns** |

*.NET 10.0.14, Core i9-11900K, Ubuntu on WSL 2.* Run them yourself:

```bash
dotnet run -c Release --project benchmarks/Escapement.Benchmarks
```

If you never remove or move items, `PriorityQueue` is simpler and just as fast.

### Without the search

A queue can also avoid the linear search in two ways:

- **Leave stale entries:** enqueue a new entry on every change, skip the old one when it surfaces. *(Watch your RAM.)*
- **Re-queue:** keep one entry per item and the real due time in a dictionary. When an entry pops early, push it back in for the real time.

10,000 sessions with a 30 s timeout, some extended every 60 Hz frame. Mean time per frame:

| Strategy | 100 extensions | 1,000 extensions | Entries held | Memory held |
|---|--:|--:|--:|--:|
| Queue, searching | 284 µs | 3,192 µs | 10,000 | not measured |
| Queue, stale entries | 10.5 µs | 132 µs | 1,800,019 | 32.5 MB |
| Queue, re-queue | **2.8 µs** | **22 µs** | 10,000 | **0.7 MB** |
| TimingWheel | 3.0 µs | 28 µs | 10,000 | 1.1 MB |

*(Entries and memory are for 1,000 extensions/frame; pass `-- memory` to print them.)*

**Honest rule of thumb:** if due times only ever move **later**, use the re-queue trick—it's ~20 lines and slightly faster. Use `TimingWheel` when items also leave early or move **earlier**.

## Limits

- **Not thread-safe.** Drive it from one thread, or lock around it.
- **Tick granularity.** Never fires early; can fire up to one tick late, plus your `Advance` interval.
- **Unordered within a tick.** Items from different ticks always fire in order.
- **Items are their own keys**, so each item can be scheduled once at a time.

## Tests

```bash
dotnet test
```

Includes a randomized model test that fires 20,000 random schedules, moves, removals, and clock jumps against a plain dictionary and verifies every single item comes out on the exact right call.

## Licence

MIT

---

*By [Kostya Sartinin](https://sartin.in) · Writeup: [The summon expired on time. That was the bug](https://sartin.in/posts/timing-wheel.html) · Canonical mirror on [git.sartin.in](https://git.sartin.in/timing-wheel/about/)*
