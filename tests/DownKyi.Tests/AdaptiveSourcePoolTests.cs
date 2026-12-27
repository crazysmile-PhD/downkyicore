using DownKyi.Infrastructure.Downloads;
using DownKyi.Services.Download;

namespace DownKyi.Tests;

public sealed class AdaptiveSourcePoolTests
{
    private const int KiB = 1024;
    private const long Target = 4096 * KiB;
    private static readonly DownloadRequestHeaders Headers = new([], "DownKyi-Test", false);
    private static readonly BuiltinRangeSource Second = new(new Uri("https://b.invalid/media"), Headers);
    private static readonly BuiltinRangeSource Third = new(new Uri("https://c.invalid/media"), Headers);

    [Fact]
    public void SharedBottleneckReturnsToPrimaryAndNewBandwidthReactivatesMirrors()
    {
        var clock = new Clock();
        var pool = new AdaptiveSourcePool(clock, [Second, Third]);
        MeasureAggregate(pool, clock, gain: 1);
        Assert.False(pool.MultiSourceActive);
        var first = pool.Assign(false, Target);
        var second = pool.Assign(false, Target);
        Assert.Null(first.Mirror);
        Assert.Null(second.Mirror);
        first.Finish();
        second.Finish();

        clock.Advance(21_000);
        MeasureAggregate(pool, clock, gain: 3);
        Assert.True(pool.MultiSourceActive);
        var active = Enumerable.Range(0, 3).Select(_ => pool.Assign(false, Target)).ToArray();
        Assert.Contains(active, static part => part.Mirror == Second);
        Assert.Contains(active, static part => part.Mirror == Third);
        Assert.Contains(active, static part => part.Mirror == null);
        foreach (var part in active) part.Finish();
    }

    [Fact]
    public void FasterMirrorReceivesLargerRangesAndTheNextAvailableWorker()
    {
        var clock = new Clock();
        var pool = new AdaptiveSourcePool(clock, [Second, Third]);
        var primary = StartTrial(pool, clock);
        var fast = pool.Assign(false, Target);
        var slow = pool.Assign(false, Target);
        fast.Record(32 * KiB);
        clock.Advance(200);
        fast.Record(384 * KiB);
        fast.Finish();
        clock.Advance(400);
        slow.Record(64 * KiB);
        primary.Finish();
        slow.Finish();

        var active = Enumerable.Range(0, 3).Select(_ => pool.Assign(false, Target)).ToArray();
        var larger = Assert.Single(active, part => part.Mirror == fast.Mirror);
        var smaller = Assert.Single(active, part => part.Mirror == slow.Mirror);
        Assert.True(larger.SegmentBytes > smaller.SegmentBytes);
        var extra = pool.Assign(false, Target);
        Assert.Same(fast.Mirror, extra.Mirror);
        extra.Finish();
        foreach (var part in active) part.Finish();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ReassessmentNeverReactivatesFailedSources(bool primaryFails)
    {
        var clock = new Clock();
        var pool = new AdaptiveSourcePool(clock, [Second]);
        var primary = StartTrial(pool, clock);
        var mirror = pool.Assign(false, Target);
        Assert.Same(Second, mirror.Mirror);
        mirror.Record(32 * KiB);
        clock.Advance(600);
        mirror.Record(384 * KiB);
        var failed = primaryFails ? primary : mirror;
        var replacement = failed.Replace();
        Assert.NotNull(replacement);
        Assert.NotSame(failed.Mirror, replacement.Mirror);
        primary.Finish();
        mirror.Finish();

        clock.Advance(21_000);
        replacement.Record(32 * KiB);
        clock.Advance(300);
        replacement.Record(64 * KiB);
        Assert.Equal(primaryFails, pool.MultiSourceActive);
        var next = pool.Assign(false, Target);
        Assert.Same(replacement.Mirror, next.Mirror);
        Assert.Null(next.Replace());
        replacement.Finish();
        next.Finish();
    }

    private static void MeasureAggregate(AdaptiveSourcePool pool, Clock clock, int gain)
    {
        var primary = StartTrial(pool, clock);
        var first = pool.Assign(false, Target);
        var second = pool.Assign(false, Target);
        Assert.NotNull(first.Mirror);
        Assert.NotNull(second.Mirror);
        Assert.NotSame(first.Mirror, second.Mirror);
        first.Record(16 * KiB);
        clock.Advance(200);
        first.Record(gain * 40 * KiB);
        clock.Advance(200);
        second.Record(gain * 40 * KiB);
        clock.Advance(200);
        primary.Record(gain * 48 * KiB);
        primary.Finish();
        first.Finish();
        second.Finish();
    }

    private static AdaptiveSourcePool.Assignment StartTrial(AdaptiveSourcePool pool, Clock clock)
    {
        var primary = pool.Assign(false, Target);
        Assert.Null(primary.Mirror);
        primary.Record(32 * KiB);
        clock.Advance(300);
        primary.Record(64 * KiB);
        Assert.True(pool.MultiSourceActive);
        return primary;
    }

    private sealed class Clock : TimeProvider
    {
        private long _now;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => _now;
        public void Advance(int milliseconds) => _now += milliseconds;
    }
}
