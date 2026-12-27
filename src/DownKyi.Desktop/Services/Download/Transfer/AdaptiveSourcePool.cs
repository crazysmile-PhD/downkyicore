using System;
using System.Threading;
using DownKyi.Infrastructure.Downloads;

namespace DownKyi.Services.Download;

internal sealed record BuiltinRangeSource(Uri Address, DownloadRequestHeaders Headers)
{
    public override string ToString() => nameof(BuiltinRangeSource);
}

internal sealed class AdaptiveSourcePool
{
    private const long Unit = 64 * 1024;
    private readonly Lock _gate = new();
    private readonly TimeProvider _clock;
    private readonly Lane[] _lanes;
    private Phase _phase;
    private long? _started;
    private long _bytes;
    public double SingleRate { get; private set; }
    public double TrialRate { get; private set; }
    private int _cursor;

    private enum Phase { MeasuringPrimary, TestingMirrors, Multi, Single }

    public bool MultiSourceActive
    {
        get { lock (_gate) return _phase is Phase.TestingMirrors or Phase.Multi; }
    }

    public bool PrimaryFailed
    {
        get { lock (_gate) return _lanes[0].Failed; }
    }

    public AdaptiveSourcePool(TimeProvider clock, IReadOnlyList<BuiltinRangeSource> mirrors)
    {
        _clock = clock;
        _lanes = [new Lane(null), .. mirrors.Take(2).Select(static source => new Lane(source))];
    }

    internal sealed class Lane(BuiltinRangeSource? mirror)
    {
        public BuiltinRangeSource? Mirror { get; } = mirror;
        public int Active { get; set; }
        public double Rate { get; set; }
        public bool Failed { get; set; }
        public bool Sampled { get; set; }
    }

    public sealed class Assignment(AdaptiveSourcePool pool, Lane lane, long started, long segmentBytes)
    {
        private long _bytes;
        public BuiltinRangeSource? Mirror => lane.Mirror;
        public long SegmentBytes { get; } = segmentBytes;

        public void Record(int bytes)
        {
            _bytes += bytes;
            pool.Observe(bytes, lane);
        }

        public Assignment? Replace() => pool.Replace(lane);

        public void Finish()
        {
            lock (pool._gate)
            {
                lane.Active--;
                var seconds = pool._clock.GetElapsedTime(started).TotalSeconds;
                if (seconds <= 0 || _bytes == 0 || lane.Failed) return;
                var rate = _bytes / seconds;
                lane.Rate = lane.Rate == 0 ? rate : 0.6 * rate + 0.4 * lane.Rate;
            }
        }
    }

    public Assignment Assign(bool opening, long segmentBytes)
    {
        lock (_gate)
        {
            var lane = opening || _phase is Phase.MeasuringPrimary or Phase.Single
                ? _lanes[0] : SelectLane();
            return Reserve(lane, segmentBytes);
        }
    }

    private Assignment Reserve(Lane lane, long segmentBytes)
    {
        lane.Active++;
        if (_phase == Phase.MeasuringPrimary)
        {
            segmentBytes = Math.Min(segmentBytes, 8 * Unit);
        }
        else if (_phase != Phase.Single)
        {
            var perReader = lane.Rate > 0 ? (long)Math.Ceiling(0.4 * lane.Rate / Unit) * Unit : 8 * Unit;
            segmentBytes = Math.Min(segmentBytes, Math.Max(4 * Unit, perReader));
        }
        return new Assignment(this, lane, _clock.GetTimestamp(), segmentBytes);
    }

    private Lane SelectLane()
    {
        var best = double.PositiveInfinity;
        var selected = 0;
        for (var i = 0; i < _lanes.Length; i++)
        {
            var index = (_cursor + i) % _lanes.Length;
            var lane = _lanes[index];
            if (lane.Failed) continue;
            var load = lane.Active / Math.Sqrt(lane.Rate > 0 ? lane.Rate : _lanes.Max(static peer => Math.Max(Unit, peer.Rate)));
            if (load >= best) continue;
            best = load;
            selected = index;
        }
        _cursor = (selected + 1) % _lanes.Length;
        return _lanes[selected];
    }

    private Assignment? Replace(Lane failed)
    {
        lock (_gate)
        {
            failed.Failed = true;
            if (_lanes.All(static lane => lane.Failed)) return null;
            if (_lanes[0].Failed || _lanes.Skip(1).All(static lane => lane.Failed))
            {
                _phase = _lanes[0].Failed ? Phase.Multi : Phase.Single;
                _started = null;
            }
            return Reserve(_phase == Phase.Single ? _lanes[0] : SelectLane(), 0);
        }
    }

    private void Observe(int count, Lane lane)
    {
        lock (_gate)
        {
            var now = _clock.GetTimestamp();
            if (_phase is Phase.Single or Phase.Multi)
            {
                if (_started == null || _clock.GetElapsedTime(_started.Value, now) < TimeSpan.FromSeconds(20))
                    return;
                _phase = Phase.MeasuringPrimary;
                _started = null;
            }

            if (_phase == Phase.MeasuringPrimary && _lanes.Skip(1).Any(static other => other.Active != 0)) return;
            if (_phase == Phase.TestingMirrors && _started == null && lane.Mirror == null) return;
            lane.Sampled = true;
            if (_started == null)
            {
                _started = now;
                _bytes = 0;
                return;
            }

            _bytes += count;
            var seconds = _clock.GetElapsedTime(_started.Value, now).TotalSeconds;
            if (_phase == Phase.MeasuringPrimary)
            {
                if (seconds < 0.25 && _bytes < 4 * 1024 * 1024) return;
                SingleRate = seconds > 0 ? _bytes / seconds : 0;
                foreach (var other in _lanes) other.Sampled = other.Mirror == null;
                _phase = Phase.TestingMirrors;
                _started = null;
            }
            else if (seconds >= 0.6)
            {
                if (seconds < 2 && _lanes.Any(static other => !other.Failed && !other.Sampled)) return;
                TrialRate = _bytes / seconds;
                _phase = TrialRate >= 1.15 * SingleRate ? Phase.Multi : Phase.Single;
                _started = now;
            }
        }
    }
}
