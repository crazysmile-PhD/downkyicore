using DownKyi.Infrastructure.FFmpeg;

namespace DownKyi.Infrastructure.Tests;

public sealed class WatermarkTrajectoryTests
{
    [Fact]
    public void BriefLossAfterReliableTrackingIsMarkedForReview()
    {
        var positions = Follow(i => i < 30 || i >= 40);

        Assert.NotNull(positions[29]);
        Assert.Null(positions[30]);
        Assert.Null(positions[36]);
    }

    [Fact]
    public void AnInitiallyUnreliableMatchDoesNotTriggerAnEarlyFalseReview()
    {
        var positions = Follow(i => i < 12 || i >= 32);

        Assert.All(positions, position => Assert.NotNull(position));
    }

    [Fact]
    public void SuddenSustainedConfidenceDropAfterReliableTrackingRequiresReview()
    {
        var positions = FollowScores(i => i < 40 ? 0.95 : 0.62);

        Assert.NotNull(positions[39]);
        Assert.Null(positions[40]);
        Assert.Null(positions[60]);
    }

    [Fact]
    public void GradualConfidenceChangeDoesNotRequireReview()
    {
        var positions = FollowScores(i => i < 40 ? 0.95 : Math.Max(0.6, 0.95 - ((i - 39) * 0.025)));

        Assert.All(positions, position => Assert.NotNull(position));
    }

    [Fact]
    public void BriefConfidenceDropDoesNotRequireReview()
    {
        var positions = FollowScores(i => i is 40 or 41 ? 0.62 : 0.95);

        Assert.All(positions, position => Assert.NotNull(position));
    }

    [Fact]
    public void ConfidenceDropBeforeReliableTrackingDoesNotRequireReview()
    {
        var positions = FollowScores(i => i is >= 4 and <= 10 ? 0.62 : 0.95);

        Assert.All(positions, position => Assert.NotNull(position));
    }

    [Fact]
    public void SuddenConfidenceDropCanRequireReviewBeforeTheAnchor()
    {
        var positions = FollowScores(i => i <= 39 ? 0.62 : 0.95, anchor: 60);

        Assert.NotNull(positions[40]);
        Assert.Null(positions[39]);
        Assert.Null(positions[0]);
    }

    [Fact]
    public void RecoveredTemplateRetainsItsConservativeTrackingPolicy()
    {
        var positions = FollowScores(i => i < 40 ? 0.95 : 0.62, allowEarlyReview: false);

        Assert.All(positions, position => Assert.NotNull(position));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UnmatchedFramesAfterAConfidenceDropMarkTheFirstLowFrame(bool beforeAnchor)
    {
        var lowFrame = beforeAnchor ? 39 : 40;
        var frames = Enumerable.Range(0, 80).Select(i =>
        {
            var score = i == lowFrame ? 0.62 : 0.95;
            var missing = beforeAnchor ? i < 39 : i > 40;
            return missing ? Array.Empty<WatermarkCandidate>() : new[] { new WatermarkCandidate(10, 10, score, false) };
        }).ToArray();
        var times = Enumerable.Range(0, frames.Length).Select(i => i / 20.0).ToArray();
        var anchor = beforeAnchor ? 60 : 0;
        var positions = WatermarkTrajectory.Follow(frames, times, 10, 10, 200, 200, 1, 1, 200, 200,
            TimeSpan.FromSeconds(anchor / 20.0), 0, 0, 0.35, allowEarlyReview: true, TestContext.Current.CancellationToken);

        Assert.NotNull(positions[beforeAnchor ? 40 : 39]);
        Assert.Null(positions[beforeAnchor ? 39 : 40]);
    }

    private static WatermarkPosition?[] FollowScores(Func<int, double> score, int anchor = 0, bool allowEarlyReview = true)
    {
        var frames = Enumerable.Range(0, 80)
            .Select(i => new[] { new WatermarkCandidate(10, 10, score(i), false) })
            .ToArray();
        var times = Enumerable.Range(0, frames.Length).Select(i => i / 20.0).ToArray();
        return WatermarkTrajectory.Follow(frames, times, 10, 10, 200, 200, 1, 1, 200, 200,
            TimeSpan.FromSeconds(anchor / 20.0), 0, 0, 0.35, allowEarlyReview, TestContext.Current.CancellationToken);
    }

    private static WatermarkPosition?[] Follow(Func<int, bool> hasMatch)
    {
        var frames = Enumerable.Range(0, 80)
            .Select(i => hasMatch(i) ? new[] { new WatermarkCandidate(10, 10, 0.9, false) } : [])
            .ToArray();
        var times = Enumerable.Range(0, frames.Length).Select(i => i / 20.0).ToArray();
        return WatermarkTrajectory.Follow(frames, times, 10, 10, 200, 200, 1, 1, 200, 200,
            TimeSpan.Zero, 0, 0, 0.35, allowEarlyReview: true, TestContext.Current.CancellationToken);
    }
}
