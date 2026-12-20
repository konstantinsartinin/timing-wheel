using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Running;
using Escapement;

if (args is ["memory"])
    KeepAliveBenchmark.PrintMemory();
else
    BenchmarkSwitcher.FromAssembly(typeof(ExpiryBenchmark).Assembly).Run(args);

// Objects that expire 20-300 s from now, checked 60 times a second, against PriorityQueue. The queue cannot move an
// entry, so extending one means finding its due time, removing it and adding it back.
// Every operation leaves the population as it found it, so each iteration measures the same steady state.
[MemoryDiagnoser]
[GroupBenchmarksBy(BenchmarkLogicalGroupRule.ByCategory)]
[CategoriesColumn]
public class ExpiryBenchmark
{
    private sealed class Item;

    private static readonly TimeSpan Frame = TimeSpan.FromSeconds(1.0 / 60);
    private static readonly TimeSpan Extension = TimeSpan.FromSeconds(8);

    [Params(100, 10_000)]
    public int Items;

    private readonly List<Item> _fired = [];
    private readonly PriorityQueue<Item, TimeSpan> _queue = new();
    private readonly TimingWheel<Item> _wheel = new(TimeSpan.FromMilliseconds(20), 256);
    private readonly Random _random = new(1);
    private Item[] _items = null!;
    private TimeSpan _now;
    private int _next;

    [GlobalSetup]
    public void Setup()
    {
        _items = new Item[Items];
        for (var i = 0; i < Items; i++)
        {
            _items[i] = new Item();
            var due = Lifetime();
            _queue.Enqueue(_items[i], due);
            _wheel.Schedule(_items[i], due);
        }
    }

    private TimeSpan Lifetime() => TimeSpan.FromMilliseconds(_random.Next(20_000, 300_000));

    private Item Pick() => _items[_next++ % _items.Length];

    // advance one frame and put back whatever expired
    [Benchmark(Baseline = true), BenchmarkCategory("Frame")]
    public int Frame_Queue()
    {
        _now += Frame;
        _fired.Clear();
        while (_queue.TryPeek(out var item, out var due) && due <= _now)
        {
            _queue.Dequeue();
            _fired.Add(item);
        }
        foreach (var item in _fired)
            _queue.Enqueue(item, _now + Lifetime());
        return _fired.Count;
    }

    [Benchmark, BenchmarkCategory("Frame")]
    public int Frame_Wheel()
    {
        _now += Frame;
        _fired.Clear();
        _wheel.Advance(_now, _fired);
        foreach (var item in _fired)
            _wheel.Schedule(item, _now + Lifetime());
        return _fired.Count;
    }

    // take an item out early, then schedule it again
    [Benchmark(Baseline = true), BenchmarkCategory("Remove + add")]
    public void Replace_Queue()
    {
        var item = Pick();
        _queue.Remove(item, out _, out var due);
        _queue.Enqueue(item, due);
    }

    [Benchmark, BenchmarkCategory("Remove + add")]
    public void Replace_Wheel()
    {
        var item = Pick();
        _wheel.Remove(item, out var due);
        _wheel.Schedule(item, due);
    }

    // extend an item and put it back: two extensions, reported per extension
    [Benchmark(Baseline = true, OperationsPerInvoke = 2), BenchmarkCategory("Extend")]
    public void Extend_Queue()
    {
        var item = Pick();
        ExtendQueue(item, Extension);
        ExtendQueue(item, -Extension);
    }

    private void ExtendQueue(Item item, TimeSpan by)
    {
        foreach (var (queued, due) in _queue.UnorderedItems)
        {
            if (!ReferenceEquals(queued, item))
                continue;
            _queue.Remove(item, out _, out _);
            _queue.Enqueue(item, due + by);
            return;
        }
    }

    [Benchmark(OperationsPerInvoke = 2), BenchmarkCategory("Extend")]
    public void Extend_Wheel()
    {
        var item = Pick();
        _wheel.TryExtend(item, Extension);
        _wheel.TryExtend(item, -Extension);
    }
}
