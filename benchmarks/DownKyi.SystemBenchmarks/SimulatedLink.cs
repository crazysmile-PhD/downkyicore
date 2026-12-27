using System.Diagnostics;

namespace DownKyi.SystemBenchmarks;

internal sealed class SimulatedLink(int megabitsPerSecond)
{
    public static readonly TimeSpan HeaderLatency = TimeSpan.FromMilliseconds(25);
    private readonly Lock _gate = new();
    private readonly long _bytesPerSecond = megabitsPerSecond * 125_000L;
    private long _next;

    public int MaximumBlockBytes => (int)(_bytesPerSecond / 125);

    public Task PaceAsync(int count, CancellationToken cancellationToken)
    {
        TimeSpan delay;
        lock (_gate)
        {
            var now = Stopwatch.GetTimestamp();
            var cost = (long)Math.Ceiling(count * (double)Stopwatch.Frequency / _bytesPerSecond);
            var cursor = _next == 0 ? now : Math.Max(_next, now - Stopwatch.Frequency / 50);
            _next = cursor + cost;
            delay = Stopwatch.GetElapsedTime(now, _next);
        }

        return delay.TotalMilliseconds >= 1 ? Task.Delay(delay, cancellationToken) : Task.CompletedTask;
    }
}
