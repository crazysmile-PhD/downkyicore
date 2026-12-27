using DownKyi.Services.Download;

namespace DownKyi.Tests;

public sealed class AdaptiveDownloadSessionTests
{
    private const int MiB = 1024 * 1024;

    [Fact]
    public async Task MeasuredGoodputExpandsCapacityThenPressureDrainsWorkersWithoutRevokingRanges()
    {
        var token = TestContext.Current.CancellationToken;
        var clock = new Clock();
        var session = new AdaptiveDownloadSession(8, clock);
        var file = CreateQueue();
        var first = await session.TakeAsync(file, token);
        Assert.NotNull(first);
        var firstEnd = first.End;
        for (var index = 1; index < 4; index++) Assert.NotNull(await session.TakeAsync(file, token));
        var fifth = session.TakeAsync(file, token).AsTask();
        Assert.False(fifth.IsCompleted);
        clock.Advance();
        session.RecordBytes(24 * MiB);
        var next = await fifth.WaitAsync(TimeSpan.FromSeconds(5), token);
        Assert.NotNull(next);
        Assert.True(next.End - next.Start > firstEnd);
        Assert.Equal(firstEnd, first.End);
        Assert.InRange(session.TargetWorkers, 5, 8);
        while (file.Active < session.TargetWorkers) Assert.NotNull(await session.TakeAsync(file, token));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var waiting = session.TakeAsync(file, stop.Token).AsTask();
        clock.Advance();
        session.RecordBytes(MiB);
        Assert.InRange(session.TargetWorkers, 1, 4);
        Assert.False(waiting.IsCompleted);
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        while (file.Active > 0) session.Release(file);
        session.Detach(file);
        var replacement = CreateQueue();
        Assert.NotNull(await session.TakeAsync(replacement, token));
        session.Release(replacement);
        session.Detach(replacement);
    }

    [Fact]
    public async Task BackOffExcludesIdleRetryDelayFromTheNextThroughputSample()
    {
        var token = TestContext.Current.CancellationToken;
        var clock = new Clock();
        var session = new AdaptiveDownloadSession(8, clock);
        var first = CreateQueue();
        Assert.NotNull(await session.TakeAsync(first, token));
        session.Release(first);
        session.Detach(first);
        session.BackOff();
        clock.Advance(60);

        var retry = CreateQueue();
        Assert.NotNull(await session.TakeAsync(retry, token));
        Assert.NotNull(await session.TakeAsync(retry, token));
        clock.Advance();
        session.RecordBytes(8 * MiB);

        // Two workers at 8 MiB/s combined should each receive 1.5 seconds of payload.
        Assert.Equal(6L * MiB, session.SegmentBytes);
        session.Release(retry);
        session.Release(retry);
        session.Detach(retry);
    }

    [Fact]
    public async Task PairedFilesShareWorkerCapacityAndOneRateLimitEvenDuringBackoff()
    {
        var token = TestContext.Current.CancellationToken;
        var session = new AdaptiveDownloadSession(2, TimeProvider.System, paired: true);
        var limiter = new DownloadBandwidthLimiter(() => new DownloadBandwidthLimits(0, MiB), TimeProvider.System);
        Assert.Same(session.GetLease(limiter), session.GetLease(limiter));
        var audio = CreateQueue();
        var video = CreateQueue();
        Assert.NotNull(await session.TakeAsync(audio, token));
        var secondAudio = session.TakeAsync(audio, token).AsTask();
        Assert.False(secondAudio.IsCompleted);
        Assert.NotNull(await session.TakeAsync(video, token));
        session.BackOff();
        Assert.False(secondAudio.IsCompleted);
        session.Release(video);
        session.Detach(video);
        Assert.NotNull(await secondAudio.WaitAsync(TimeSpan.FromSeconds(5), token));
        session.Release(audio);
        session.Release(audio);
        session.Detach(audio);
    }

    [Fact]
    public async Task SequentialFallbackWaitsForASharedSlotAndReleasesItToThePeer()
    {
        var token = TestContext.Current.CancellationToken;
        var session = new AdaptiveDownloadSession(2, TimeProvider.System);
        var file = CreateQueue();
        Assert.NotNull(await session.TakeAsync(file, token));
        Assert.NotNull(await session.TakeAsync(file, token));
        var fallback = session.EnterSequentialAsync(token).AsTask();
        Assert.False(fallback.IsCompleted);
        session.Release(file);
        await fallback.WaitAsync(TimeSpan.FromSeconds(5), token);
        var next = session.TakeAsync(file, token).AsTask();
        Assert.False(next.IsCompleted);
        session.Release(null);
        Assert.NotNull(await next.WaitAsync(TimeSpan.FromSeconds(5), token));
        session.Release(file);
        session.Release(file);
        session.Detach(file);
    }

    [Fact]
    public void RepartitionKeepsOpenedAndPartiallyWrittenBytesAndCompactsOnlyCompletedRuns()
    {
        var open = new BuiltinRangeChunk(0, MiB - 1, 123);
        var partial = new BuiltinRangeChunk(2 * MiB, 8 * MiB - 1, 37);
        var queue = new AdaptiveRangeQueue(
            [open, new BuiltinRangeChunk(MiB, 2 * MiB - 1, MiB), partial],
            canSplit: true, openingEnd: open.End);
        Assert.Same(open, queue.Take(MiB / 2, 2));
        var range = queue.Take(MiB, 2);
        Assert.Equal(37, range.Position);
        Assert.Equal(3 * MiB + 36, range.End);
        open.Advance(MiB - 123);
        var snapshot = queue.Snapshot();
        Assert.Equal(3, snapshot.Length);
        Assert.True(snapshot[0].IsComplete);
        Assert.Same(range, snapshot[1]);
        Assert.Equal(2 * MiB + 37, snapshot.Sum(static r => r.Position));
        Assert.Equal(0, snapshot[0].Start);
        Assert.Equal(snapshot[0].End + 1, range.Start);
        Assert.Equal(range.End + 1, snapshot[2].Start);
        Assert.Equal(8 * MiB - 1, snapshot[2].End);
    }

    private static AdaptiveRangeQueue CreateQueue() =>
        new([new BuiltinRangeChunk(0, 128 * MiB - 1, 0)], canSplit: true, openingEnd: null);

    private sealed class Clock : TimeProvider
    {
        private long _now;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref _now);
        public void Advance(int seconds = 1) => Interlocked.Add(ref _now, seconds * TimeSpan.TicksPerSecond);
    }
}
