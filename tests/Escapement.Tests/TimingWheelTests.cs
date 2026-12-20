using Xunit;

namespace Escapement.Tests;

public class TimingWheelTests
{
    private static TimeSpan Ms(double ms) => TimeSpan.FromMilliseconds(ms);

    // 10 ms ticks, 8 slots: the fine wheel covers 80 ms, the coarse one 640 ms
    private static TimingWheel<string> Wheel() => new(Ms(10), 8);

    private static List<string> Advance(TimingWheel<string> wheel, TimeSpan now)
    {
        var due = new List<string>();
        wheel.Advance(now, due);
        return due;
    }

    // due times round up to a tick: never early, at most a tick late
    [Fact]
    public void Advance_ItemDueInsideATick_FiresWhenTheClockReachesTheNextTick()
    {
        var wheel = Wheel();
        wheel.Schedule("job", Ms(15));

        Assert.Empty(Advance(wheel, Ms(15)));
        Assert.Empty(Advance(wheel, Ms(19)));
        Assert.Equal(["job"], Advance(wheel, Ms(20)));
        Assert.Equal(0, wheel.Count);
    }

    [Fact]
    public void Advance_SeveralDue_TickByTickThenSchedulingOrder()
    {
        var wheel = Wheel();
        wheel.Schedule("c", Ms(31)); // tick 4; b1 and b2 share tick 3
        wheel.Schedule("a", Ms(12));
        wheel.Schedule("b1", Ms(25));
        wheel.Schedule("b2", Ms(22));

        Assert.Equal(["a", "b1", "b2", "c"], Advance(wheel, Ms(50)));
    }

    [Fact]
    public void Remove_ScheduledItem_NeverFires()
    {
        var wheel = Wheel();
        wheel.Schedule("job", Ms(200));

        Assert.True(wheel.Remove("job"));

        Assert.Empty(Advance(wheel, Ms(1000)));
        Assert.False(wheel.Remove("job"));
        Assert.Equal(0, wheel.Count);
    }

    // scheduling again moves the item, later or sooner
    [Theory]
    [InlineData(50)]
    [InlineData(500)]
    [InlineData(5)]
    public void Schedule_Again_MovesTheExpiry(double to)
    {
        var wheel = Wheel();
        wheel.Schedule("job", Ms(200));

        wheel.Schedule("job", Ms(to));

        Assert.Equal(Ms(to), wheel.DueOf("job"));
        Assert.Equal(1, wheel.Count);
        Assert.Empty(Advance(wheel, Ms(Math.Ceiling(to / 10) * 10 - 1)));
        Assert.Equal(["job"], Advance(wheel, Ms(Math.Ceiling(to / 10) * 10)));
    }

    // past the fine wheel (cascaded from the coarse one) and past the coarse range (placed again each cascade)
    [Theory]
    [InlineData(300)]
    [InlineData(2_050)]
    public void Advance_ItemDueBeyondTheFineWheel_FiresAtItsTick(double at)
    {
        var wheel = Wheel();
        wheel.Schedule("job", Ms(at));

        for (var now = 0; now < at; now += 7)
            Assert.Empty(Advance(wheel, Ms(now)));
        Assert.Equal(["job"], Advance(wheel, Ms(at)));
    }

    // after a long gap between calls, everything due in it fires at once, in order
    [Fact]
    public void Advance_JumpPastSeveralRevolutions_FiresEverythingDueInOrder()
    {
        var wheel = Wheel();
        wheel.Schedule("late", Ms(5_000));
        wheel.Schedule("early", Ms(30));
        wheel.Schedule("later", Ms(9_000));

        Assert.Equal(["early", "late"], Advance(wheel, Ms(6_000)));
        Assert.Equal(["later"], Advance(wheel, Ms(9_000)));
    }

    [Fact]
    public void Schedule_AlreadyDue_FiresOnTheNextAdvance()
    {
        var wheel = Wheel();
        Advance(wheel, Ms(450));

        wheel.Schedule("expired", Ms(100));

        Assert.Empty(Advance(wheel, Ms(455))); // the clock has not reached the next tick
        Assert.Equal(["expired"], Advance(wheel, Ms(460)));
    }

    // random schedules, moves and removes against a model: each item fires on exactly the first Advance at or after
    // its due time rounded up to a tick, and at no other
    [Fact]
    public void Advance_RandomOperations_MatchTheModel()
    {
        var random = new Random(1);
        var wheel = Wheel();
        var model = new Dictionary<string, long>(); // item -> due tick
        var now = 0L; // ms
        for (var step = 0; step < 20_000; step++)
        {
            var item = $"i{random.Next(200)}";
            switch (random.Next(4))
            {
                case 0 or 1:
                    var due = now + random.Next(0, 3_000);
                    wheel.Schedule(item, Ms(due));
                    model[item] = (due + 9) / 10;
                    break;
                case 2:
                    Assert.Equal(model.Remove(item), wheel.Remove(item));
                    break;
                default:
                    now += random.Next(0, 120);
                    var expected = model.Where(kv => kv.Value <= now / 10).Select(kv => kv.Key).ToHashSet();
                    Assert.Equal(expected.Order(), Advance(wheel, Ms(now)).Order());
                    foreach (var fired in expected)
                        model.Remove(fired);
                    break;
            }
            Assert.Equal(model.Count, wheel.Count);
        }
    }

    // a refresh to the same tick keeps the item's place among the others due then
    [Fact]
    public void Schedule_AgainAtTheSameTick_KeepsItsPlace()
    {
        var wheel = Wheel();
        wheel.Schedule("first", Ms(21));
        wheel.Schedule("second", Ms(25));

        wheel.Schedule("first", Ms(29));

        Assert.Equal(Ms(29), wheel.DueOf("first"));
        Assert.Equal(["first", "second"], Advance(wheel, Ms(30)));
    }

    [Fact]
    public void Constructor_SlotsNotAPowerOfTwo_Throws()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new TimingWheel<string>(Ms(10), 10));
    }

    [Fact]
    public void TryExtend_And_TryReschedule_IgnoreUnscheduledItems()
    {
        var wheel = Wheel();

        Assert.False(wheel.TryExtend("missing", Ms(50)));
        Assert.False(wheel.TryReschedule("missing", Ms(50)));
        Assert.False(wheel.TryGetDue("missing", out _));
        Assert.Equal(0, wheel.Count);

        wheel.Schedule("job", Ms(100));
        Assert.True(wheel.TryExtend("job", Ms(50)));
        Assert.True(wheel.TryGetDue("job", out var due));
        Assert.Equal(Ms(150), due);

        Assert.True(wheel.TryReschedule("job", Ms(30)));
        Assert.Empty(Advance(wheel, Ms(29)));
        Assert.Equal(["job"], Advance(wheel, Ms(30)));
    }

    [Fact]
    public void Remove_WithOutDue_ReturnsOriginalDue()
    {
        var wheel = Wheel();
        wheel.Schedule("job", Ms(123));

        Assert.True(wheel.Remove("job", out var due));
        Assert.Equal(Ms(123), due);
        Assert.False(wheel.Remove("job", out _));
    }

    // 256 slots spans 4 bitmap words in both fine and coarse wheels: test skipping empty revolutions across words
    [Fact]
    public void Advance_MultiWordWheelLongIdleJump_FiresInOrderWithoutScanningEmptyTicks()
    {
        var wheel = new TimingWheel<string>(Ms(20), 256);
        wheel.Schedule("early", TimeSpan.FromMinutes(1));
        wheel.Schedule("late", TimeSpan.FromHours(2));
        wheel.Schedule("very-late", TimeSpan.FromHours(10));

        Assert.Equal(["early"], Advance(wheel, TimeSpan.FromMinutes(30)));
        Assert.Equal(["late"], Advance(wheel, TimeSpan.FromHours(3)));
        Assert.Equal(["very-late"], Advance(wheel, TimeSpan.FromHours(10)));
        Assert.Equal(0, wheel.Count);
    }

    [Fact]
    public void Schedule_TimeSpanMaxValue_DoesNotOverflow()
    {
        var wheel = Wheel();
        wheel.Schedule("forever", TimeSpan.MaxValue);

        Assert.Equal(TimeSpan.MaxValue, wheel.DueOf("forever"));
        Assert.Empty(Advance(wheel, TimeSpan.FromDays(1)));
        Assert.Equal(1, wheel.Count);
    }

    [Fact]
    public void Advance_ClockGoesBackwards_DoesNothing()
    {
        var wheel = Wheel();
        Advance(wheel, Ms(500));
        wheel.Schedule("job", Ms(600));

        Assert.Empty(Advance(wheel, Ms(100)));
        Assert.Equal(["job"], Advance(wheel, Ms(600)));
    }

    [Fact]
    public void SteadyState_AfterWarmUp_AllocatesNothing()
    {
        var wheel = new TimingWheel<int>(Ms(10), 8);
        var due = new List<int>(1_000);
        void Cycle(int start)
        {
            for (var i = 0; i < 1_000; i++)
                wheel.Schedule(i, Ms(start + i));
            for (var i = 0; i < 1_000; i += 2)
                wheel.Remove(i);
            due.Clear();
            wheel.Advance(Ms(start + 2_000), due);
        }
        Cycle(0);
        Cycle(3_000);

        var before = GC.GetAllocatedBytesForCurrentThread();
        Cycle(6_000);

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
        Assert.Equal(500, due.Count);
    }

    [Fact]
    public void ReadmeExample_Works()
    {
        var wheel = new TimingWheel<string>(tick: TimeSpan.FromMilliseconds(20), slots: 256);

        wheel.Schedule("session-1", TimeSpan.FromSeconds(30));
        wheel.Schedule("session-2", TimeSpan.FromSeconds(30));

        wheel.TryExtend("session-1", TimeSpan.FromSeconds(10)); // now due at 40 s
        wheel.Remove("session-2");

        var due = new List<string>();
        wheel.Advance(TimeSpan.FromSeconds(40), due); // due: session-1

        Assert.Equal(["session-1"], due);
    }
}
