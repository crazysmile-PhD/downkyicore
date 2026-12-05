using System.Globalization;
using System.Text;

namespace DownKyi.Infrastructure.FFmpeg;

public readonly record struct WatermarkPosition(int X, int Y);

public enum WatermarkFrameState
{
    Tracked,
    Uncertain,
    Absent
}

public readonly record struct WatermarkFrame(WatermarkPosition Position, int Width, int Height, WatermarkFrameState State);

internal readonly record struct WatermarkSourceIdentity(long Length, long LastWriteUtcTicks)
{
    internal static WatermarkSourceIdentity Read(string path)
    {
        var file = new FileInfo(path);
        return new WatermarkSourceIdentity(file.Length, file.LastWriteTimeUtc.Ticks);
    }
}

public sealed class WatermarkTrack
{
    private readonly WatermarkFrame[] _frames;
    private readonly double[] _times;
    private readonly TimeSpan[] _issueTimes;
    private readonly bool _firstIssueIsBeforeTrack;
    private readonly int _firstIssueIndex;
    private readonly WatermarkSourceIdentity? _sourceIdentity;

    public WatermarkTrack(IReadOnlyList<WatermarkPosition> positions, IReadOnlyList<double> times, int width, int height)
        : this(positions.Select(position => new WatermarkFrame(position, width, height, WatermarkFrameState.Tracked)).ToArray(), times)
    {
    }

    public WatermarkTrack(IReadOnlyList<WatermarkFrame> frames, IReadOnlyList<double> times)
    {
        ArgumentNullException.ThrowIfNull(frames);
        ArgumentNullException.ThrowIfNull(times);
        if (frames.Count == 0 || frames.Count != times.Count)
            throw new ArgumentException("Every tracked frame must have a timestamp.");
        for (var i = 0; i < times.Count; i++)
        {
            if (!double.IsFinite(times[i]) || times[i] < 0 || (i > 0 && times[i] < times[i - 1]))
                throw new ArgumentException("Frame timestamps must be finite and ordered.", nameof(times));
            if (frames[i].Width <= 0 || frames[i].Height <= 0 || !Enum.IsDefined(frames[i].State))
                throw new ArgumentException("Each watermark frame must have a valid size and state.", nameof(frames));
        }
        _frames = frames.ToArray();
        _times = times.ToArray();
        var issues = new List<TimeSpan>();
        for (var i = 0; i < _frames.Length; i++)
        {
            if (_frames[i].State != WatermarkFrameState.Uncertain ||
                (i > 0 && _frames[i - 1].State == WatermarkFrameState.Uncertain)) continue;
            var end = i;
            while (end + 1 < _frames.Length && _frames[end + 1].State == WatermarkFrameState.Uncertain) end++;
            var beforeTrack = i == 0 && end < _frames.Length - 1;
            var marker = beforeTrack ? end : i;
            if (issues.Count == 0)
            {
                _firstIssueIsBeforeTrack = beforeTrack;
                _firstIssueIndex = marker;
            }
            issues.Add(TimeSpan.FromSeconds(_times[marker]));
        }
        _issueTimes = issues.ToArray();
    }

    private WatermarkTrack(IReadOnlyList<WatermarkFrame> frames, IReadOnlyList<double> times, WatermarkSourceIdentity? identity)
        : this(frames, times) => _sourceIdentity = identity;

    internal WatermarkTrack WithSourceIdentity(WatermarkSourceIdentity identity) => new(_frames, _times, identity);
    internal bool MatchesSource(WatermarkSourceIdentity identity) => _sourceIdentity == null || _sourceIdentity == identity;
    internal bool HasSourceIdentity => _sourceIdentity.HasValue;

    public int Width => _frames[0].Width;
    public int Height => _frames[0].Height;
    public int FrameCount => _frames.Length;
    public bool IsComplete => _issueTimes.Length == 0;
    public IReadOnlyList<TimeSpan> IssueTimes => _issueTimes;
    public TimeSpan? FirstIssueTime => IsComplete ? null : _issueTimes[0];
    public bool FirstIssueIsBeforeTrack => !IsComplete && _firstIssueIsBeforeTrack;
    public WatermarkPosition At(TimeSpan time) => FrameAt(time).Position;
    public WatermarkFrame FrameAt(TimeSpan time) => _frames[FindAtOrBefore(time.TotalSeconds)];
    public WatermarkFrame FrameAtOrAfter(TimeSpan time) => _frames[FindAtOrAfter(time.TotalSeconds)];

    public IEnumerable<(double Timestamp, WatermarkFrame Frame)> EnumerateFrames()
    {
        for (var i = 0; i < _frames.Length; i++) yield return (_times[i], _frames[i]);
    }

    internal (int Start, int End) ResumeWindow(TimeSpan selectionTime, bool absentUntilSelection)
    {
        if (!CanResumeAt(selectionTime)) throw new InvalidOperationException("Select a frame in the direction of the unresolved interval.");
        if (absentUntilSelection && !CanMarkGapAbsentUntil(selectionTime))
            throw new InvalidOperationException("The selected gap crosses previously resolved frames.");
        var selected = FindAtOrAfter(selectionTime.TotalSeconds);
        var start = selected;
        var end = selected;
        if (!absentUntilSelection || FirstIssueIsBeforeTrack)
            while (start > 0 && _frames[start - 1].State == WatermarkFrameState.Uncertain) start--;
        if (!absentUntilSelection || !FirstIssueIsBeforeTrack)
            while (end + 1 < _frames.Length && _frames[end + 1].State == WatermarkFrameState.Uncertain) end++;
        while (start > 0 && _times[start - 1] == _times[start]) start--;
        while (end + 1 < _times.Length && _times[end + 1] == _times[end]) end++;
        return (start, end);
    }

    internal double FrameTime(int index) => _times[index];

    internal WatermarkTrack WithResumeWindow(int start, IReadOnlyList<WatermarkFrame> replacement, IReadOnlyList<double> times)
    {
        if (replacement.Count != times.Count || start < 0 || start + replacement.Count > _frames.Length)
            throw new InvalidOperationException("The resumed frame range no longer matches the video.");
        var frames = _frames.Select(frame => frame with { State = WatermarkFrameState.Uncertain }).ToArray();
        for (var i = 0; i < replacement.Count; i++)
        {
            if (Math.Abs(_times[start + i] - times[i]) > 0.000001)
                throw new InvalidOperationException("The resumed frame timestamps no longer match the video.");
            frames[start + i] = replacement[i];
        }
        return new WatermarkTrack(frames, _times, _sourceIdentity);
    }

    public TimeSpan AdjacentFrameTime(TimeSpan time, int direction)
    {
        if (direction is not (-1 or 1)) throw new ArgumentOutOfRangeException(nameof(direction));
        var index = Math.Clamp(FindAtOrAfter(time.TotalSeconds) + direction, 0, _frames.Length - 1);
        // The preview seeks in milliseconds and extracts the first frame at or after the target.
        return TimeSpan.FromMilliseconds(Math.Floor(_times[index] * 1000));
    }

    public bool CanResumeAt(TimeSpan time)
    {
        if (IsComplete) return false;
        var selected = FindAtOrAfter(time.TotalSeconds);
        if (FirstIssueIsBeforeTrack ? selected > _firstIssueIndex : selected < _firstIssueIndex) return false;
        return _frames[selected].State == WatermarkFrameState.Uncertain ||
               (selected > 0 && _frames[selected - 1].State == WatermarkFrameState.Uncertain) ||
               (selected + 1 < _frames.Length && _frames[selected + 1].State == WatermarkFrameState.Uncertain);
    }

    public bool CanMarkGapAbsentUntil(TimeSpan selectionTime)
    {
        if (!CanResumeAt(selectionTime)) return false;
        var selected = FindAtOrAfter(selectionTime.TotalSeconds);
        var first = Array.FindIndex(_frames, frame => frame.State == WatermarkFrameState.Uncertain);
        var start = FirstIssueIsBeforeTrack ? selected + 1 : first;
        var end = FirstIssueIsBeforeTrack ? _firstIssueIndex + 1 : selected;
        for (var index = start; index < end; index++)
            if (_frames[index].State != WatermarkFrameState.Uncertain) return false;
        return true;
    }

    public WatermarkTrack MarkUncertainFrom(TimeSpan time) => MarkUncertainFrom(time, includeAbsent: false);

    public WatermarkTrack MarkAllUncertainFrom(TimeSpan time) => MarkUncertainFrom(time, includeAbsent: true);

    private WatermarkTrack MarkUncertainFrom(TimeSpan time, bool includeAbsent)
    {
        var first = FindAtOrAfter(time.TotalSeconds);
        var frames = (WatermarkFrame[])_frames.Clone();
        for (var i = first; i < frames.Length; i++)
            if (includeAbsent || i == first || frames[i].State != WatermarkFrameState.Absent)
                frames[i] = frames[i] with { State = WatermarkFrameState.Uncertain };
        return new WatermarkTrack(frames, _times, _sourceIdentity);
    }

    public WatermarkTrack MarkFrameUncertainAt(TimeSpan time)
    {
        var selected = FindAtOrAfter(time.TotalSeconds);
        var frames = (WatermarkFrame[])_frames.Clone();
        frames[selected] = frames[selected] with { State = WatermarkFrameState.Uncertain };
        return new WatermarkTrack(frames, _times, _sourceIdentity);
    }

    public WatermarkTrack MarkAbsentFromFirstIssue()
    {
        var first = Array.FindIndex(_frames, frame => frame.State == WatermarkFrameState.Uncertain);
        if (first < 0) throw new InvalidOperationException("There is no unresolved interval to mark absent.");
        var frames = (WatermarkFrame[])_frames.Clone();
        if (FirstIssueIsBeforeTrack)
        {
            for (var i = 0; i <= _firstIssueIndex; i++) frames[i] = frames[i] with { State = WatermarkFrameState.Absent };
        }
        else
        {
            for (var i = first; i < frames.Length; i++) frames[i] = frames[i] with { State = WatermarkFrameState.Absent };
        }
        return new WatermarkTrack(frames, _times, _sourceIdentity);
    }

    public WatermarkTrack ResumeWith(WatermarkTrack resumed, TimeSpan selectionTime, bool absentUntilSelection)
    {
        ArgumentNullException.ThrowIfNull(resumed);
        if (_frames.Length != resumed._frames.Length || !_times.SequenceEqual(resumed._times))
            throw new InvalidOperationException("The tracked video frames no longer match.");
        var first = Array.FindIndex(_frames, frame => frame.State == WatermarkFrameState.Uncertain);
        if (first < 0) throw new InvalidOperationException("There is no unresolved interval to resume.");
        var selected = FindAtOrAfter(selectionTime.TotalSeconds);
        if (!CanResumeAt(selectionTime))
            throw new InvalidOperationException("Select a frame in the direction of the unresolved interval.");
        if (absentUntilSelection && !CanMarkGapAbsentUntil(selectionTime))
            throw new InvalidOperationException("The selected gap crosses previously resolved frames.");
        if (resumed._frames[selected].State != WatermarkFrameState.Tracked)
            throw new InvalidOperationException("The selected frame could not be tracked.");
        var frames = (WatermarkFrame[])_frames.Clone();
        frames[selected] = resumed._frames[selected];
        if (absentUntilSelection)
        {
            var start = FirstIssueIsBeforeTrack ? selected + 1 : first;
            var end = FirstIssueIsBeforeTrack ? _firstIssueIndex + 1 : selected;
            for (var i = start; i < end; i++) frames[i] = frames[i] with { State = WatermarkFrameState.Absent };
        }
        var firstInSection = selected;
        while (firstInSection > 0 && frames[firstInSection - 1].State != WatermarkFrameState.Absent) firstInSection--;
        var endOfSection = selected + 1;
        while (endOfSection < frames.Length && frames[endOfSection].State != WatermarkFrameState.Absent) endOfSection++;
        for (var i = firstInSection; i < endOfSection; i++)
            if (frames[i].State == WatermarkFrameState.Uncertain && resumed._frames[i].State == WatermarkFrameState.Tracked)
                frames[i] = resumed._frames[i];
        return new WatermarkTrack(frames, _times, _sourceIdentity);
    }

    internal string ToFilter()
    {
        if (!IsComplete) throw new InvalidOperationException("Resolve every uncertain watermark interval before exporting.");
        var x = BuildExpression(static frame => frame.Position.X);
        var y = BuildExpression(static frame => frame.Position.Y);
        var width = BuildExpression(static frame => frame.Width);
        var height = BuildExpression(static frame => frame.Height);
        var enabled = BuildExpression(static frame => frame.State == WatermarkFrameState.Tracked ? 1 : 0);
        return "pad=iw+4:ih+4:2:2,fillborders=left=2:right=2:top=2:bottom=2:mode=smear," +
            $"delogo=x='2+({x})':y='2+({y})':w='{width}':h='{height}':show=0:enable='{enabled}',crop=iw-4:ih-4:2:2";
    }

    private int FindAtOrBefore(double time)
    {
        var index = Array.BinarySearch(_times, Math.Max(0, time));
        if (index < 0) index = Math.Max(0, ~index - 1);
        return Math.Min(index, _frames.Length - 1);
    }

    private int FindAtOrAfter(double time)
    {
        return WatermarkTrajectory.FindAnchor(_times, Math.Max(0, time));
    }

    private string BuildExpression(Func<WatermarkFrame, int> valueSelector)
    {
        var starts = new List<(int Frame, int Value)>();
        for (var i = 0; i < _frames.Length; i++)
        {
            var value = valueSelector(_frames[i]);
            if (starts.Count == 0 || starts[^1].Value != value) starts.Add((i, value));
        }
        var result = new StringBuilder();
        AppendBranch(result, starts, 0, starts.Count);
        return result.ToString();
    }

    private static void AppendBranch(StringBuilder result, List<(int Frame, int Value)> starts, int first, int end)
    {
        if (end - first == 1)
        {
            result.Append(starts[first].Value.ToString(CultureInfo.InvariantCulture));
            return;
        }
        var middle = first + ((end - first) / 2);
        result.Append("if(lt(n,").Append(starts[middle].Frame.ToString(CultureInfo.InvariantCulture)).Append("),");
        AppendBranch(result, starts, first, middle);
        result.Append(',');
        AppendBranch(result, starts, middle, end);
        result.Append(')');
    }
}

public sealed class WatermarkTrackingException : Exception
{
    public WatermarkTrackingException() { }
    public WatermarkTrackingException(string message) : base(message) { }
    public WatermarkTrackingException(string message, Exception innerException) : base(message, innerException) { }
    public WatermarkTrackingException(string message, int frameNumber) : base(message) => FrameNumber = frameNumber;
    public int? FrameNumber { get; }
}
