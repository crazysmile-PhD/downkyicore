using System.Diagnostics;

namespace DownKyi.SystemBenchmarks;

internal sealed class SimulatedLink(int megabitsPerSecond, SimulatedLink? clientLink = null)
{
    public static readonly TimeSpan HeaderLatency = TimeSpan.FromMilliseconds(25);
    private readonly Lock _gate = new();
    private readonly long _bytesPerSecond = megabitsPerSecond * 125_000L;
    private long _next;

    public int MaximumBlockBytes => Math.Min((int)(_bytesPerSecond / 125), clientLink?.MaximumBlockBytes ?? int.MaxValue);

    public Task PaceAsync(int count, CancellationToken cancellationToken)
    {
        var now = Stopwatch.GetTimestamp();
        var deadline = Reserve(count, now);
        if (clientLink != null)
        {
            deadline = Math.Max(deadline, clientLink.Reserve(count, now));
        }

        var delay = Stopwatch.GetElapsedTime(now, deadline);
        return delay.TotalMilliseconds >= 1 ? Task.Delay(delay, cancellationToken) : Task.CompletedTask;
    }

    private long Reserve(int count, long now)
    {
        lock (_gate)
        {
            var cost = (long)Math.Ceiling(count * (double)Stopwatch.Frequency / _bytesPerSecond);
            var cursor = _next == 0 ? now : Math.Max(_next, now - Stopwatch.Frequency / 50);
            _next = cursor + cost;
            return _next;
        }
    }
}
