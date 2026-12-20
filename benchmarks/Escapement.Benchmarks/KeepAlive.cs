using System.Runtime.CompilerServices;
using BenchmarkDotNet.Attributes;
using Escapement;

// 10,000 sessions with a 30 s timeout. Each operation is one 60 Hz frame: some sessions show activity, which pushes
// their timeout back to 30 s from now, then the clock advances. Every store is first run for 35 s of frames, so stale
// entries have built up to their steady level.
[MemoryDiagnoser]
public class KeepAliveBenchmark
{
    private const int Sessions = 10_000;
    private static readonly TimeSpan Frame = TimeSpan.FromSeconds(1.0 / 60);
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    [Params(100, 1_000)]
    public int Touches;

    private IStore _store = null!;
    private Session[] _sessions = null!;
    private int[] _picks = null!;
    private readonly List<Session> _fired = [];
    private TimeSpan _now;
    private int _next;
    private int _expired; // during warm-up: the stores should agree, give or take the wheel's tick

    [GlobalSetup(Target = nameof(QueueSearch))] public void SetupSearch() => Setup(new SearchStore(), warmUp: false);
    [GlobalSetup(Target = nameof(QueueStale))] public void SetupStale() => Setup(new StaleStore());
    [GlobalSetup(Target = nameof(QueueRequeue))] public void SetupRequeue() => Setup(new RequeueStore());
    [GlobalSetup(Target = nameof(Wheel))] public void SetupWheel() => Setup(new WheelStore());

    [Benchmark(Baseline = true)] public int QueueSearch() => Step();
    [Benchmark] public int QueueStale() => Step();
    [Benchmark] public int QueueRequeue() => Step();
    [Benchmark] public int Wheel() => Step();

    private void Setup(IStore store, bool warmUp = true)
    {
        var random = new Random(1);
        _store = store;
        _sessions = new Session[Sessions];
        _picks = new int[1 << 16];
        for (var i = 0; i < _picks.Length; i++)
            _picks[i] = random.Next(Sessions);
        for (var i = 0; i < Sessions; i++)
            _store.Touch(_sessions[i] = new Session(), TimeSpan.FromMilliseconds(random.Next(1, 30_000)));
        // the searching queue holds no stale entries, so it has nothing to build up
        for (var i = 0; warmUp && i < 35 * 60; i++)
            _expired += Step();
    }

    private int Step()
    {
        for (var i = 0; i < Touches; i++)
            _store.Touch(_sessions[_picks[_next++ & 0xFFFF]], _now + Timeout);
        _now += Frame;
        _fired.Clear();
        _store.Advance(_now, _fired);
        foreach (var session in _fired)
            _store.Touch(session, _now + Timeout);
        return _fired.Count;
    }

    public static void PrintMemory()
    {
        foreach (var touches in (int[])[100, 1_000])
        foreach (var create in (Func<IStore>[])[() => new StaleStore(), () => new RequeueStore(), () => new WheelStore()])
        {
            var bench = new KeepAliveBenchmark { Touches = touches };
            var label = Fill(bench, create);
            var with = GC.GetTotalMemory(true);
            bench._store = null!;
            var without = GC.GetTotalMemory(true);
            GC.KeepAlive(bench);
            Console.WriteLine($"{label}, {(with - without) / 1024.0 / 1024:N1} MB");
        }
    }

    // its own method, so no local here keeps the store alive while it is measured
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static string Fill(KeepAliveBenchmark bench, Func<IStore> create)
    {
        bench.Setup(create());
        return $"{bench._store.GetType().Name,-13} touches {bench.Touches,5}: {bench._store.Entries,9:N0} entries, {bench._expired,6:N0} expired";
    }

    public sealed class Session;

    private interface IStore
    {
        int Entries { get; }
        void Touch(Session session, TimeSpan due);
        void Advance(TimeSpan now, List<Session> fired);
    }

    // finds and removes the old entry
    private sealed class SearchStore : IStore
    {
        private readonly PriorityQueue<Session, TimeSpan> _queue = new();
        public int Entries => _queue.Count;

        public void Touch(Session session, TimeSpan due)
        {
            _queue.Remove(session, out _, out _);
            _queue.Enqueue(session, due);
        }

        public void Advance(TimeSpan now, List<Session> fired)
        {
            while (_queue.TryPeek(out var session, out var due) && due <= now)
            {
                _queue.Dequeue();
                fired.Add(session);
            }
        }
    }

    // adds a new entry and leaves the old one, which is skipped when it comes up
    private sealed class StaleStore : IStore
    {
        private readonly PriorityQueue<Session, TimeSpan> _queue = new();
        private readonly Dictionary<Session, TimeSpan> _due = [];
        public int Entries => _queue.Count;

        public void Touch(Session session, TimeSpan due)
        {
            _due[session] = due;
            _queue.Enqueue(session, due);
        }

        public void Advance(TimeSpan now, List<Session> fired)
        {
            while (_queue.TryPeek(out var session, out var due) && due <= now)
            {
                _queue.Dequeue();
                if (_due.TryGetValue(session, out var current) && current == due)
                {
                    _due.Remove(session);
                    fired.Add(session);
                }
            }
        }
    }

    // keeps one entry per session: an extension only records the new time, and the entry is queued again when it comes
    // up early. Only works if due times never move earlier.
    private sealed class RequeueStore : IStore
    {
        private readonly PriorityQueue<Session, TimeSpan> _queue = new();
        private readonly Dictionary<Session, TimeSpan> _due = [];
        public int Entries => _queue.Count;

        public void Touch(Session session, TimeSpan due)
        {
            if (!_due.ContainsKey(session))
                _queue.Enqueue(session, due);
            _due[session] = due;
        }

        public void Advance(TimeSpan now, List<Session> fired)
        {
            while (_queue.TryPeek(out var session, out var due) && due <= now)
            {
                var current = _due[session];
                if (current > now)
                {
                    _queue.DequeueEnqueue(session, current);
                    continue;
                }
                _queue.Dequeue();
                _due.Remove(session);
                fired.Add(session);
            }
        }
    }

    private sealed class WheelStore : IStore
    {
        private readonly TimingWheel<Session> _wheel = new(TimeSpan.FromMilliseconds(20), 256);
        public int Entries => _wheel.Count;
        public void Touch(Session session, TimeSpan due) => _wheel.Schedule(session, due);
        public void Advance(TimeSpan now, List<Session> fired) => _wheel.Advance(now, fired);
    }
}
