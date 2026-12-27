using System;
using System.Threading;
using System.Threading.Tasks;

namespace DownKyi.Services.Download;

internal sealed class AdaptiveDownloadSession
{
    private const long Unit = 64 * 1024;
    private const long MinimumSegment = 4 * Unit;
    private const long MaximumSegment = 64 * 1024 * 1024;
    private static readonly TimeSpan SampleInterval = TimeSpan.FromMilliseconds(300);
    private readonly Lock _gate = new();
    private readonly TimeProvider _clock;
    private readonly int _minimumWorkers;
    private readonly HashSet<AdaptiveRangeQueue> _waiting = [];
    private TaskCompletionSource? _changed;
    private DownloadBandwidthLimiter.TransferLease? _lease;
    private AdaptiveRangeQueue? _first;
    private bool _reserveSecond;
    private int _active;
    private int _peak;
    private long? _started;
    private long _bytes;
    private double _previousRate;
    private double _averageRate;
    private int _previousWorkers;
    private int _stableWindows;
    private int _cooldown;
    private int _sequentialWaiters;

    public AdaptiveDownloadSession(int maximumWorkers, TimeProvider clock, bool paired = false)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumWorkers, 1);
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        MaximumWorkers = maximumWorkers;
        TargetWorkers = Math.Min(maximumWorkers, 4);
        _minimumWorkers = Math.Min(maximumWorkers, paired ? 2 : 1);
        _reserveSecond = paired && maximumWorkers > 1;
    }

    public int MaximumWorkers { get; }
    public int TargetWorkers { get; private set; }
    public long SegmentBytes { get; private set; } = 512 * 1024;
    public int WorkerChanges { get; private set; }
    public int SegmentChanges { get; private set; }

    public DownloadBandwidthLimiter.TransferLease GetLease(DownloadBandwidthLimiter limiter)
    {
        lock (_gate)
        {
            return _lease ??= limiter.CreateTransferLease();
        }
    }

    public async ValueTask<BuiltinRangeChunk?> TakeAsync(AdaptiveRangeQueue ranges, CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            Task signal;
            lock (_gate)
            {
                if (!ranges.HasWork) return null;
                _first ??= ranges;
                if (!ReferenceEquals(_first, ranges)) _reserveSecond = false;
                var capacity = TargetWorkers - (_reserveSecond ? 1 : 0);
                if (_sequentialWaiters == 0 && _active < capacity && (ranges.Active == 0 ||
                    !_waiting.Any(other => other != ranges && other.Active < ranges.Active)))
                {
                    var chunk = ranges.Take(SegmentBytes, TargetWorkers);
                    _waiting.Remove(ranges);
                    _started ??= _clock.GetTimestamp();
                    _active++;
                    ranges.Active++;
                    _peak = Math.Max(_active, _peak);
                    if (!ranges.HasWork || _active < capacity) Wake();
                    return chunk;
                }

                _waiting.Add(ranges);
                _changed ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                signal = _changed.Task;
            }

            await signal.WaitAsync(token).ConfigureAwait(false);
        }
    }

    public async ValueTask EnterSequentialAsync(CancellationToken token)
    {
        lock (_gate) _sequentialWaiters++;
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                Task signal;
                lock (_gate)
                {
                    _reserveSecond = false;
                    if (_active < TargetWorkers)
                    {
                        _active++;
                        _peak = Math.Max(_active, _peak);
                        _started ??= _clock.GetTimestamp();
                        return;
                    }

                    _changed ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    signal = _changed.Task;
                }

                await signal.WaitAsync(token).ConfigureAwait(false);
            }
        }
        finally
        {
            lock (_gate)
            {
                _sequentialWaiters--;
                Wake();
            }
        }
    }

    public void Release(AdaptiveRangeQueue? ranges)
    {
        lock (_gate)
        {
            _active--;
            if (ranges != null) ranges.Active--;
            Wake();
        }
    }

    public void Detach(AdaptiveRangeQueue ranges)
    {
        lock (_gate)
        {
            _waiting.Remove(ranges);
            _reserveSecond = false;
            if (_first == ranges) _first = null;
            if (_active == 0)
            {
                _started = null;
                _bytes = 0;
                _peak = 0;
            }
            Wake();
        }
    }

    public void BackOff()
    {
        lock (_gate)
        {
            SetWorkers(TargetWorkers / 2);
            _cooldown = 4;
            _stableWindows = 0;
            _previousRate = 0;
            _averageRate = 0;
            _started = _active == 0 ? null : _clock.GetTimestamp();
            _peak = _active;
            _bytes = 0;
        }
    }

    public void RecordBytes(int count)
    {
        lock (_gate)
        {
            _bytes += count;
            if (_started is not { } started) return;
            var now = _clock.GetTimestamp();
            var elapsed = _clock.GetElapsedTime(started, now);
            var earlySample = _previousRate == 0 && _bytes >= 1024 * 1024 &&
                elapsed >= TimeSpan.FromMilliseconds(15);
            if (!earlySample && elapsed < SampleInterval) return;

            var rate = _bytes / elapsed.TotalSeconds;
            var workers = Math.Max(1, _peak);
            var previousCapacity = TargetWorkers - (_reserveSecond ? 1 : 0);
            _reserveSecond = false;
            _averageRate = _averageRate == 0 ? rate : 0.6 * rate + 0.4 * _averageRate;
            if (_cooldown > 0)
            {
                _cooldown--;
            }
            else if (workers >= TargetWorkers && (_waiting.Count > 0 || workers == MaximumWorkers))
            {
                AdjustConcurrency(rate, workers);
            }

            // Size a request for roughly 1.5 seconds of useful payload per worker.
            var target = (long)Math.Clamp(1.5 * _averageRate / TargetWorkers, MinimumSegment, MaximumSegment);
            target = (target + Unit - 1) / Unit * Unit;
            if (Math.Abs(target - SegmentBytes) >= SegmentBytes / 5)
            {
                SegmentBytes = target;
                SegmentChanges++;
            }

            _previousRate = rate;
            _previousWorkers = workers;
            _started = now;
            _bytes = 0;
            _peak = _active;
            if (TargetWorkers > previousCapacity) Wake();
        }
    }

    private void AdjustConcurrency(double rate, int workers)
    {
        if (rate < _previousRate * 0.7)
        {
            SetWorkers(TargetWorkers / 2);
            _cooldown = 2;
        }
        else if (workers > _previousWorkers && _previousRate > 0 && rate < _previousRate * 1.08)
        {
            SetWorkers(_previousWorkers);
            _cooldown = 3;
        }
        else if (_lease?.IsLimited != true &&
            (_previousRate == 0 || rate > _previousRate * 1.12 || ++_stableWindows >= 5))
        {
            SetWorkers(rate > 16 * 1024 * 1024 ? TargetWorkers * 2 : TargetWorkers + 1);
            _stableWindows = 0;
        }
    }

    private void SetWorkers(int value)
    {
        var next = Math.Clamp(value, _minimumWorkers, MaximumWorkers);
        if (next == TargetWorkers) return;
        TargetWorkers = next;
        WorkerChanges++;
    }

    private void Wake()
    {
        _changed?.TrySetResult();
        _changed = null;
    }
}
