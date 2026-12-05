namespace DownKyi.Infrastructure.FFmpeg;

internal readonly record struct WatermarkCandidate(double X, double Y, double Score, bool Dark);

internal static class WatermarkTrajectory
{
    private const double MaxUncertainSeconds = 5;
    private const double EarlyReviewSeconds = 0.35;
    private const double ConfidenceWindowSeconds = 2;
    private const double MinimumReliableWindowSeconds = 1;
    private const double MinimumMatchedFraction = 0.75;

    public static WatermarkPosition?[] Follow(
        IReadOnlyList<WatermarkCandidate[]> candidates, IReadOnlyList<double> times,
        int anchorX, int anchorY, int maxX, int maxY, double scaleX, double scaleY,
        int originalMaxX, int originalMaxY, TimeSpan anchorTime,
        double initialVelocityX, double initialVelocityY, double minimumAnchorScore, bool allowEarlyReview,
        CancellationToken cancellationToken)
    {
        var anchor = FindAnchor(times, anchorTime.TotalSeconds);
        if (!candidates[anchor].Any(candidate => candidate.Score >= minimumAnchorScore &&
            Distance(candidate.X, candidate.Y, anchorX, anchorY) <= 5))
            throw new WatermarkTrackingException("The selected frame did not match the watermark. Pause and select it again.", anchor + 1);

        var positions = new WatermarkPosition?[candidates.Count];
        positions[anchor] = ConvertPosition(anchorX, anchorY, scaleX, scaleY, originalMaxX, originalMaxY);
        FollowDirection(candidates, times, positions, anchor, 1, anchorX, anchorY, maxX, maxY,
            scaleX, scaleY, originalMaxX, originalMaxY, initialVelocityX, initialVelocityY, allowEarlyReview, cancellationToken);
        FollowDirection(candidates, times, positions, anchor, -1, anchorX, anchorY, maxX, maxY,
            scaleX, scaleY, originalMaxX, originalMaxY, -initialVelocityX, -initialVelocityY, allowEarlyReview, cancellationToken);
        return positions;
    }

    private static void FollowDirection(
        IReadOnlyList<WatermarkCandidate[]> frames, IReadOnlyList<double> times, WatermarkPosition?[] output,
        int anchor, int direction, double anchorX, double anchorY, int maxX, int maxY,
        double scaleX, double scaleY, int originalMaxX, int originalMaxY,
        double initialVelocityX, double initialVelocityY, bool allowEarlyReview, CancellationToken cancellationToken)
    {
        var x = anchorX;
        var y = anchorY;
        var velocityX = initialVelocityX;
        var velocityY = initialVelocityY;
        var elapsed = 0.0;
        var lastReliable = 0.0;
        var lastReliableIndex = anchor;
        var history = new Queue<(double Time, double X, double Y)>();
        history.Enqueue((0, x, y));
        var confidence = new Queue<(double Time, bool Matched)>();
        confidence.Enqueue((0, true));
        var scoreDrop = new ConfidenceDropMonitor();
        var matchedSamples = 1;
        var reliableBeforeLoss = false;
        for (var index = anchor + direction; index >= 0 && index < frames.Count; index += direction)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var delta = Math.Max(0.001, Math.Abs(times[index] - times[index - direction]));
            elapsed += delta;
            var predictedX = Math.Clamp(x + (velocityX * delta), 0, maxX);
            var predictedY = Math.Clamp(y + (velocityY * delta), 0, maxY);
            var chosen = ChooseNearby(frames[index], predictedX, predictedY);
            var jumped = false;
            if (chosen == null)
            {
                chosen = ChooseClearJump(frames[index], predictedX, predictedY);
                jumped = chosen != null;
            }

            var matched = chosen != null;
            confidence.Enqueue((elapsed, matched));
            if (matched) matchedSamples++;
            while (confidence.Count > 1 && elapsed - confidence.Peek().Time > ConfidenceWindowSeconds)
                if (confidence.Dequeue().Matched) matchedSamples--;

            if (chosen is { } match)
            {
                if (allowEarlyReview && scoreDrop.Observe(elapsed, index, match.Score, reliableBeforeLoss) is { } firstLow)
                {
                    ClearUncertain(output, firstLow, index, direction);
                    break;
                }
                x = match.X;
                y = match.Y;
                if (jumped || elapsed - lastReliable > 0.8) history.Clear();
                if (jumped) velocityX = velocityY = 0;
                lastReliable = elapsed;
                lastReliableIndex = index;
                reliableBeforeLoss = elapsed - confidence.Peek().Time >= MinimumReliableWindowSeconds &&
                                     matchedSamples >= confidence.Count * MinimumMatchedFraction;
                history.Enqueue((elapsed, x, y));
                while (history.Count > 2 && elapsed - history.Peek().Time > 2) history.Dequeue();
                if (history.Count > 1 && elapsed - history.Peek().Time >= 0.12)
                {
                    var first = history.Peek();
                    velocityX = (x - first.X) / (elapsed - first.Time);
                    velocityY = (y - first.Y) / (elapsed - first.Time);
                }
            }
            else
            {
                x = predictedX;
                y = predictedY;
                var limit = allowEarlyReview && reliableBeforeLoss ? EarlyReviewSeconds : MaxUncertainSeconds;
                if (elapsed - lastReliable > limit)
                {
                    ClearUncertain(output, scoreDrop.PendingIndex ?? lastReliableIndex + direction, index, direction);
                    break;
                }
            }

            output[index] = ConvertPosition(x, y, scaleX, scaleY, originalMaxX, originalMaxY);
        }
    }

    private static void ClearUncertain(WatermarkPosition?[] output, int first, int end, int direction)
    {
        for (var index = first; index != end; index += direction) output[index] = null;
    }

    private sealed class ConfidenceDropMonitor
    {
        private double _lastTime = -1;
        private double _lastScore;
        private double _dropTime;
        private int? _dropIndex;

        public int? PendingIndex => _dropIndex;

        public int? Observe(double time, int index, double score, bool reliableBeforeLoss)
        {
            if (_dropIndex is { } first)
            {
                if (score >= 0.7) _dropIndex = null;
                else if (time - _dropTime >= 0.12) return first;
            }
            if (_dropIndex == null && reliableBeforeLoss && _lastTime >= 0 && time - _lastTime <= 0.3 &&
                _lastScore >= 0.85 && score < 0.7 && _lastScore - score >= 0.25)
            {
                _dropTime = time;
                _dropIndex = index;
            }
            _lastTime = time;
            _lastScore = score;
            return null;
        }
    }

    private static WatermarkCandidate? ChooseNearby(WatermarkCandidate[] candidates, double x, double y)
    {
        WatermarkCandidate? best = null;
        var bestValue = double.NegativeInfinity;
        foreach (var candidate in candidates)
        {
            if (!double.IsFinite(candidate.Score)) continue;
            var distance = Distance(candidate.X, candidate.Y, x, y);
            if (distance >= 14 || (candidate.Score < 0.42 && (candidate.Score < 0.27 || distance > 5))) continue;
            var value = candidate.Score - (0.004 * distance);
            if (value <= bestValue) continue;
            best = candidate;
            bestValue = value;
        }
        return best;
    }

    private static WatermarkCandidate? ChooseClearJump(WatermarkCandidate[] candidates, double x, double y)
    {
        foreach (var candidate in candidates)
        {
            if (!double.IsFinite(candidate.Score) || candidate.Score < 0.7 ||
                Distance(candidate.X, candidate.Y, x, y) < 14) continue;
            if (candidates.Any(other => other.Dark != candidate.Dark && other.Score >= 0.7 &&
                Distance(other.X, other.Y, candidate.X, candidate.Y) <= 3)) return candidate;
        }
        return null;
    }

    internal static int FindAnchor(IReadOnlyList<double> times, double time)
    {
        var low = 0;
        var high = times.Count - 1;
        while (low < high)
        {
            var middle = low + ((high - low) / 2);
            if (times[middle] < time) low = middle + 1;
            else high = middle;
        }
        return low;
    }

    private static WatermarkPosition ConvertPosition(double x, double y, double scaleX, double scaleY, int maxX, int maxY) =>
        new(Math.Clamp((int)Math.Round(x / scaleX), 0, maxX), Math.Clamp((int)Math.Round(y / scaleY), 0, maxY));

    private static double Distance(double x1, double y1, double x2, double y2) =>
        Math.Sqrt(((x1 - x2) * (x1 - x2)) + ((y1 - y2) * (y1 - y2)));
}
