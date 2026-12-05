using DownKyi.Infrastructure.FFmpeg;

namespace DownKyi.Infrastructure.Tests;

public sealed class WatermarkTrackRepairTests
{
    private static readonly double[] DuplicateFrameTimes = [0d, 0.9, 0.9, 1.1];
    private static readonly double[] ResumedFrameTimes = [2d, 3d];
    private static readonly double[] ResumeDuplicateTimes = [0d, 1d, 1d, 2d];
    private static readonly double[] MismatchedResumeTimes = [1d, 1.01d];

    [Fact]
    public void ResumingAfterAnAbsentIntervalPreservesBothTrackedSections()
    {
        var original = Track(WatermarkFrameState.Tracked, WatermarkFrameState.Uncertain,
            WatermarkFrameState.Uncertain, WatermarkFrameState.Uncertain, WatermarkFrameState.Uncertain);
        var resumed = Track(WatermarkFrameState.Uncertain, WatermarkFrameState.Uncertain,
            WatermarkFrameState.Uncertain, WatermarkFrameState.Tracked, WatermarkFrameState.Tracked);
        var repaired = original.ResumeWith(resumed, TimeSpan.FromSeconds(3), absentUntilSelection: true);

        Assert.True(repaired.IsComplete);
        Assert.Equal(WatermarkFrameState.Tracked, repaired.FrameAt(TimeSpan.Zero).State);
        Assert.Equal(WatermarkFrameState.Absent, repaired.FrameAt(TimeSpan.FromSeconds(1)).State);
        Assert.Equal(WatermarkFrameState.Absent, repaired.FrameAt(TimeSpan.FromSeconds(2)).State);
        Assert.Equal(WatermarkFrameState.Tracked, repaired.FrameAt(TimeSpan.FromSeconds(3)).State);
        Assert.Equal(WatermarkFrameState.Tracked, repaired.FrameAt(TimeSpan.FromSeconds(4)).State);
    }

    [Fact]
    public void ResumingWithoutMarkingAbsenceKeepsUnresolvedFrames()
    {
        var original = Track(WatermarkFrameState.Tracked, WatermarkFrameState.Uncertain,
            WatermarkFrameState.Uncertain, WatermarkFrameState.Uncertain, WatermarkFrameState.Uncertain);
        var resumed = Track(WatermarkFrameState.Uncertain, WatermarkFrameState.Uncertain,
            WatermarkFrameState.Uncertain, WatermarkFrameState.Tracked, WatermarkFrameState.Tracked);
        var repaired = original.ResumeWith(resumed, TimeSpan.FromSeconds(3), absentUntilSelection: false);

        Assert.False(repaired.IsComplete);
        Assert.Equal(TimeSpan.FromSeconds(1), repaired.FirstIssueTime);
        Assert.Throws<InvalidOperationException>(() => repaired.ToFilter());
    }

    [Fact]
    public void BackwardIssueMarksTheBoundaryAndCanBeResolvedWithoutErasingTheLaterTrack()
    {
        var original = Track(WatermarkFrameState.Uncertain, WatermarkFrameState.Uncertain,
            WatermarkFrameState.Uncertain, WatermarkFrameState.Tracked, WatermarkFrameState.Tracked);
        Assert.True(original.FirstIssueIsBeforeTrack);
        Assert.Equal(TimeSpan.FromSeconds(2), original.FirstIssueTime);
        var absent = original.MarkAbsentFromFirstIssue();
        Assert.True(absent.IsComplete);
        Assert.Equal(WatermarkFrameState.Absent, absent.FrameAt(TimeSpan.FromSeconds(2)).State);
        Assert.Equal(WatermarkFrameState.Tracked, absent.FrameAt(TimeSpan.FromSeconds(3)).State);

        var resumed = Track(WatermarkFrameState.Tracked, WatermarkFrameState.Uncertain,
            WatermarkFrameState.Uncertain, WatermarkFrameState.Uncertain, WatermarkFrameState.Uncertain);
        var repaired = original.ResumeWith(resumed, TimeSpan.Zero, absentUntilSelection: true);
        Assert.True(repaired.IsComplete);
        Assert.Equal(WatermarkFrameState.Tracked, repaired.FrameAt(TimeSpan.Zero).State);
        Assert.Equal(WatermarkFrameState.Absent, repaired.FrameAt(TimeSpan.FromSeconds(1)).State);
        Assert.Equal(WatermarkFrameState.Absent, repaired.FrameAt(TimeSpan.FromSeconds(2)).State);
        Assert.Equal(WatermarkFrameState.Tracked, repaired.FrameAt(TimeSpan.FromSeconds(3)).State);
    }

    [Fact]
    public void FractionalTimestampKeepsTheBackwardIssueOnTheCorrectFrame()
    {
        var frames = new[]
        {
            new WatermarkFrame(new WatermarkPosition(0, 0), 10, 8, WatermarkFrameState.Uncertain),
            new WatermarkFrame(new WatermarkPosition(1, 1), 10, 8, WatermarkFrameState.Uncertain),
            new WatermarkFrame(new WatermarkPosition(2, 2), 10, 8, WatermarkFrameState.Tracked)
        };
        var original = new WatermarkTrack(frames, new[] { 0d, 1d / 30, 2d / 30 });
        Assert.True(original.CanResumeAt(TimeSpan.FromMilliseconds(33)));
        Assert.False(original.CanResumeAt(TimeSpan.FromMilliseconds(34)));

        var absent = original.MarkAbsentFromFirstIssue();
        Assert.True(absent.IsComplete);
        Assert.Equal(WatermarkFrameState.Absent, absent.FrameAtOrAfter(TimeSpan.FromMilliseconds(33)).State);
        Assert.Equal(WatermarkFrameState.Tracked, absent.FrameAtOrAfter(TimeSpan.FromMilliseconds(34)).State);
    }

    [Fact]
    public void PreviewLookupChoosesTheFirstFrameWithADuplicatedTimestamp()
    {
        var frames = Enumerable.Range(0, 7)
            .Select(i => new WatermarkFrame(new WatermarkPosition(i, i), 10, 8, WatermarkFrameState.Tracked)).ToArray();
        double[] times = [0, 0.8, 0.9, 0.9, 0.9, 1.1, 1.2];
        var track = new WatermarkTrack(frames, times);

        Assert.Equal(frames[2], track.FrameAtOrAfter(TimeSpan.FromMilliseconds(900)));
        Assert.Equal(frames[2], track.FrameAtOrAfter(TimeSpan.FromMilliseconds(899)));
        Assert.Equal(frames[5], track.FrameAtOrAfter(TimeSpan.FromMilliseconds(901)));
        Assert.Equal(frames[0], track.FrameAtOrAfter(TimeSpan.FromSeconds(-1)));
        Assert.Equal(frames[^1], track.FrameAtOrAfter(TimeSpan.FromSeconds(5)));
    }

    [Theory]
    [InlineData(0, -1, 0)]
    [InlineData(0, 1, 66)]
    [InlineData(66, -1, 0)]
    [InlineData(66, 1, 133)]
    [InlineData(100, -1, 66)]
    [InlineData(133, 1, 200)]
    [InlineData(200, 1, 350)]
    [InlineData(350, 1, 350)]
    public void FrameSteppingUsesActualTimestampsAndClampsAtTheEnds(int currentMs, int direction, int expectedMs)
    {
        var frames = Enumerable.Range(0, 5)
            .Select(i => new WatermarkFrame(new WatermarkPosition(i, i), 10, 8, WatermarkFrameState.Uncertain))
            .ToArray();
        var track = new WatermarkTrack(frames, new[] { 0d, 1d / 15, 2d / 15, 0.2, 0.35 });

        Assert.Equal(TimeSpan.FromMilliseconds(expectedMs), track.AdjacentFrameTime(TimeSpan.FromMilliseconds(currentMs), direction));
    }

    [Fact]
    public void MarkingTheRemainderAbsentDisablesAllLaterIntervals()
    {
        var track = Track(WatermarkFrameState.Tracked, WatermarkFrameState.Uncertain,
            WatermarkFrameState.Uncertain, WatermarkFrameState.Tracked, WatermarkFrameState.Tracked);
        var repaired = track.MarkAbsentFromFirstIssue();
        Assert.True(repaired.IsComplete);
        Assert.Equal(WatermarkFrameState.Tracked, repaired.FrameAt(TimeSpan.Zero).State);
        Assert.Equal(WatermarkFrameState.Absent, repaired.FrameAt(TimeSpan.FromSeconds(4)).State);
    }

    [Fact]
    public void ManualReviewStartsAtTheSelectedFrameAndPreservesTheEarlierTrack()
    {
        var track = Track(WatermarkFrameState.Tracked, WatermarkFrameState.Tracked,
            WatermarkFrameState.Tracked, WatermarkFrameState.Tracked, WatermarkFrameState.Tracked);
        var partial = track.MarkUncertainFrom(TimeSpan.FromSeconds(2));
        Assert.Equal(TimeSpan.FromSeconds(2), partial.FirstIssueTime);
        Assert.Equal(WatermarkFrameState.Tracked, partial.FrameAt(TimeSpan.FromSeconds(1)).State);
        Assert.Equal(WatermarkFrameState.Uncertain, partial.FrameAt(TimeSpan.FromSeconds(2)).State);
        Assert.Equal(WatermarkFrameState.Uncertain, partial.FrameAt(TimeSpan.FromSeconds(4)).State);
    }

    [Fact]
    public void ManualReviewKeepsPreviouslyConfirmedAbsentFrames()
    {
        var track = Track(WatermarkFrameState.Tracked, WatermarkFrameState.Tracked,
            WatermarkFrameState.Absent, WatermarkFrameState.Absent, WatermarkFrameState.Tracked);

        var partial = track.MarkUncertainFrom(TimeSpan.FromSeconds(1));

        Assert.Equal(WatermarkFrameState.Tracked, partial.FrameAt(TimeSpan.Zero).State);
        Assert.Equal(WatermarkFrameState.Uncertain, partial.FrameAt(TimeSpan.FromSeconds(1)).State);
        Assert.Equal(WatermarkFrameState.Absent, partial.FrameAt(TimeSpan.FromSeconds(2)).State);
        Assert.Equal(WatermarkFrameState.Absent, partial.FrameAt(TimeSpan.FromSeconds(3)).State);
        Assert.Equal(WatermarkFrameState.Uncertain, partial.FrameAt(TimeSpan.FromSeconds(4)).State);
    }

    [Fact]
    public void ReopeningOneAbsentFramePreservesOtherResolvedFrames()
    {
        var original = Track(WatermarkFrameState.Tracked, WatermarkFrameState.Absent,
            WatermarkFrameState.Absent, WatermarkFrameState.Tracked);
        var partial = original.MarkFrameUncertainAt(TimeSpan.FromSeconds(1));
        Assert.Equal(WatermarkFrameState.Uncertain, partial.FrameAt(TimeSpan.FromSeconds(1)).State);
        Assert.Equal(original.FrameAt(TimeSpan.FromSeconds(2)), partial.FrameAt(TimeSpan.FromSeconds(2)));
        Assert.Equal(original.FrameAt(TimeSpan.FromSeconds(3)), partial.FrameAt(TimeSpan.FromSeconds(3)));
    }

    [Fact]
    public void ExplicitlyReopeningTheRemainderIncludesAbsentFramesButKeepsEarlierDecisions()
    {
        var original = Track(WatermarkFrameState.Tracked, WatermarkFrameState.Absent,
            WatermarkFrameState.Absent, WatermarkFrameState.Absent, WatermarkFrameState.Tracked);

        var partial = original.MarkAllUncertainFrom(TimeSpan.FromSeconds(2));

        Assert.Equal(original.FrameAt(TimeSpan.Zero), partial.FrameAt(TimeSpan.Zero));
        Assert.Equal(original.FrameAt(TimeSpan.FromSeconds(1)), partial.FrameAt(TimeSpan.FromSeconds(1)));
        for (var index = 2; index < 5; index++)
            Assert.Equal(WatermarkFrameState.Uncertain, partial.FrameAt(TimeSpan.FromSeconds(index)).State);
        Assert.Equal(WatermarkFrameState.Absent, original.FrameAt(TimeSpan.FromSeconds(2)).State);
        Assert.Equal(WatermarkFrameState.Tracked, original.FrameAt(TimeSpan.FromSeconds(4)).State);
    }

    [Fact]
    public void PreviewLookupUsesTheFirstFrameWithADuplicateTimestamp()
    {
        var frames = Enumerable.Range(0, 4).Select(i => new WatermarkFrame(
            new WatermarkPosition(i, 0), 10, 8, WatermarkFrameState.Tracked)).ToArray();
        var track = new WatermarkTrack(frames, DuplicateFrameTimes);
        Assert.Equal(frames[1], track.FrameAtOrAfter(TimeSpan.FromMilliseconds(900)));
    }

    [Fact]
    public void ExplicitReviewOfAnAbsentFrameCanBeResumedWithoutErasingOtherAbsences()
    {
        var original = Track(WatermarkFrameState.Tracked, WatermarkFrameState.Tracked,
            WatermarkFrameState.Absent, WatermarkFrameState.Absent, WatermarkFrameState.Absent);
        var resumedFrames = Enumerable.Range(0, 5)
            .Select(i => new WatermarkFrame(new WatermarkPosition(i + 30, 9), 12, 10, WatermarkFrameState.Tracked)).ToArray();
        var resumed = new WatermarkTrack(resumedFrames, Enumerable.Range(0, 5).Select(i => (double)i).ToArray());

        var partial = original.MarkUncertainFrom(TimeSpan.FromSeconds(3));

        Assert.False(partial.IsComplete);
        Assert.Equal(WatermarkFrameState.Absent, partial.FrameAt(TimeSpan.FromSeconds(2)).State);
        Assert.Equal(WatermarkFrameState.Uncertain, partial.FrameAt(TimeSpan.FromSeconds(3)).State);
        Assert.Equal(WatermarkFrameState.Absent, partial.FrameAt(TimeSpan.FromSeconds(4)).State);
        var repaired = partial.ResumeWith(resumed, TimeSpan.FromSeconds(3), absentUntilSelection: false);
        Assert.True(repaired.IsComplete);
        Assert.Equal(original.FrameAt(TimeSpan.Zero), repaired.FrameAt(TimeSpan.Zero));
        Assert.Equal(WatermarkFrameState.Absent, repaired.FrameAt(TimeSpan.FromSeconds(2)).State);
        Assert.Equal(resumedFrames[3], repaired.FrameAt(TimeSpan.FromSeconds(3)));
        Assert.Equal(WatermarkFrameState.Absent, repaired.FrameAt(TimeSpan.FromSeconds(4)).State);
    }

    [Theory]
    [InlineData(WatermarkFrameState.Tracked)]
    [InlineData(WatermarkFrameState.Absent)]
    public void MarkingAGapAbsentRejectsCrossingAPreviouslyResolvedFrame(WatermarkFrameState barrier)
    {
        var original = Track(WatermarkFrameState.Tracked, WatermarkFrameState.Uncertain,
            WatermarkFrameState.Uncertain, barrier, WatermarkFrameState.Uncertain, WatermarkFrameState.Uncertain);
        var resumed = Track(WatermarkFrameState.Tracked, WatermarkFrameState.Tracked,
            WatermarkFrameState.Tracked, WatermarkFrameState.Tracked, WatermarkFrameState.Tracked, WatermarkFrameState.Tracked);

        Assert.True(original.CanResumeAt(TimeSpan.FromSeconds(5)));
        Assert.False(original.CanMarkGapAbsentUntil(TimeSpan.FromSeconds(5)));
        Assert.Throws<InvalidOperationException>(() => original.ResumeWith(resumed, TimeSpan.FromSeconds(5), absentUntilSelection: true));
        Assert.Equal(barrier, original.FrameAt(TimeSpan.FromSeconds(3)).State);
        Assert.Equal(WatermarkFrameState.Uncertain, original.FrameAt(TimeSpan.FromSeconds(1)).State);
    }

    [Fact]
    public void MarkingAContiguousGapAbsentMayEndAtAnExistingTrackedFrame()
    {
        var original = Track(WatermarkFrameState.Tracked, WatermarkFrameState.Uncertain,
            WatermarkFrameState.Uncertain, WatermarkFrameState.Tracked);
        var resumed = Track(WatermarkFrameState.Uncertain, WatermarkFrameState.Uncertain,
            WatermarkFrameState.Uncertain, WatermarkFrameState.Tracked);

        Assert.True(original.CanMarkGapAbsentUntil(TimeSpan.FromSeconds(3)));
        var repaired = original.ResumeWith(resumed, TimeSpan.FromSeconds(3), absentUntilSelection: true);

        Assert.Equal(WatermarkFrameState.Absent, repaired.FrameAt(TimeSpan.FromSeconds(1)).State);
        Assert.Equal(WatermarkFrameState.Absent, repaired.FrameAt(TimeSpan.FromSeconds(2)).State);
        Assert.Equal(original.FrameAt(TimeSpan.FromSeconds(3)), repaired.FrameAt(TimeSpan.FromSeconds(3)));
    }

    [Fact]
    public void ResumingAtAnExplicitlySelectedAbsentFrameCorrectsOnlyThatAnchor()
    {
        var original = Track(WatermarkFrameState.Tracked, WatermarkFrameState.Uncertain,
            WatermarkFrameState.Uncertain, WatermarkFrameState.Absent, WatermarkFrameState.Absent, WatermarkFrameState.Absent);
        var frames = Enumerable.Range(0, 6)
            .Select(index => new WatermarkFrame(new WatermarkPosition(index + 30, 9), 12, 10, WatermarkFrameState.Tracked)).ToArray();
        var resumed = new WatermarkTrack(frames, Enumerable.Range(0, 6).Select(index => (double)index).ToArray());

        Assert.True(original.CanResumeAt(TimeSpan.FromSeconds(3)));
        Assert.True(original.CanMarkGapAbsentUntil(TimeSpan.FromSeconds(3)));
        var repaired = original.ResumeWith(resumed, TimeSpan.FromSeconds(3), absentUntilSelection: true);

        Assert.Equal(WatermarkFrameState.Absent, repaired.FrameAt(TimeSpan.FromSeconds(1)).State);
        Assert.Equal(WatermarkFrameState.Absent, repaired.FrameAt(TimeSpan.FromSeconds(2)).State);
        Assert.Equal(frames[3], repaired.FrameAt(TimeSpan.FromSeconds(3)));
        Assert.Equal(WatermarkFrameState.Absent, repaired.FrameAt(TimeSpan.FromSeconds(4)).State);
        Assert.Equal(WatermarkFrameState.Absent, repaired.FrameAt(TimeSpan.FromSeconds(5)).State);
    }

    [Fact]
    public void FailedResumeCannotChangeAnAbsentAnchor()
    {
        var original = Track(WatermarkFrameState.Tracked, WatermarkFrameState.Uncertain,
            WatermarkFrameState.Uncertain, WatermarkFrameState.Absent);
        var resumed = Track(WatermarkFrameState.Uncertain, WatermarkFrameState.Uncertain,
            WatermarkFrameState.Uncertain, WatermarkFrameState.Uncertain);

        Assert.Throws<InvalidOperationException>(() => original.ResumeWith(resumed, TimeSpan.FromSeconds(3), absentUntilSelection: false));
        Assert.Equal(WatermarkFrameState.Absent, original.FrameAt(TimeSpan.FromSeconds(3)).State);
    }

    [Fact]
    public void ResumingAtAnAbsentFrameWithoutMarkingAGapCorrectsTheSelectedAnchorOnly()
    {
        var original = Track(WatermarkFrameState.Tracked, WatermarkFrameState.Uncertain,
            WatermarkFrameState.Uncertain, WatermarkFrameState.Absent, WatermarkFrameState.Absent);
        var resumed = Track(WatermarkFrameState.Uncertain, WatermarkFrameState.Uncertain,
            WatermarkFrameState.Uncertain, WatermarkFrameState.Tracked, WatermarkFrameState.Tracked);

        var repaired = original.ResumeWith(resumed, TimeSpan.FromSeconds(3), absentUntilSelection: false);

        Assert.Equal(WatermarkFrameState.Uncertain, repaired.FrameAt(TimeSpan.FromSeconds(1)).State);
        Assert.Equal(WatermarkFrameState.Uncertain, repaired.FrameAt(TimeSpan.FromSeconds(2)).State);
        Assert.Equal(resumed.FrameAt(TimeSpan.FromSeconds(3)), repaired.FrameAt(TimeSpan.FromSeconds(3)));
        Assert.Equal(WatermarkFrameState.Absent, repaired.FrameAt(TimeSpan.FromSeconds(4)).State);
    }

    [Fact]
    public void ReselectingAnAlreadyTrackedFrameUsesTheNewAnchorAndKeepsOtherTrackedFrames()
    {
        var original = Track(WatermarkFrameState.Tracked, WatermarkFrameState.Uncertain,
            WatermarkFrameState.Uncertain, WatermarkFrameState.Tracked, WatermarkFrameState.Tracked);
        var frames = Enumerable.Range(0, 5)
            .Select(index => new WatermarkFrame(new WatermarkPosition(index + 30, 9), 12, 10, WatermarkFrameState.Tracked)).ToArray();
        var resumed = new WatermarkTrack(frames, Enumerable.Range(0, 5).Select(index => (double)index).ToArray());

        var repaired = original.ResumeWith(resumed, TimeSpan.FromSeconds(3), absentUntilSelection: false);

        Assert.Equal(original.FrameAt(TimeSpan.Zero), repaired.FrameAt(TimeSpan.Zero));
        Assert.Equal(frames[3], repaired.FrameAt(TimeSpan.FromSeconds(3)));
        Assert.Equal(original.FrameAt(TimeSpan.FromSeconds(4)), repaired.FrameAt(TimeSpan.FromSeconds(4)));
    }

    [Theory]
    [InlineData(1, 1, 3)]
    [InlineData(3, 3, 1)]
    public void ResumeCannotFillUncertainFramesAcrossConfirmedAbsence(int selection, int filled, int isolated)
    {
        var original = Track(WatermarkFrameState.Tracked, WatermarkFrameState.Uncertain,
            WatermarkFrameState.Absent, WatermarkFrameState.Uncertain, WatermarkFrameState.Tracked);
        var resumed = Track(WatermarkFrameState.Tracked, WatermarkFrameState.Tracked,
            WatermarkFrameState.Tracked, WatermarkFrameState.Tracked, WatermarkFrameState.Tracked);

        var repaired = original.ResumeWith(resumed, TimeSpan.FromSeconds(selection), absentUntilSelection: false);

        Assert.Equal(WatermarkFrameState.Tracked, repaired.FrameAt(TimeSpan.FromSeconds(filled)).State);
        Assert.Equal(WatermarkFrameState.Absent, repaired.FrameAt(TimeSpan.FromSeconds(2)).State);
        Assert.Equal(WatermarkFrameState.Uncertain, repaired.FrameAt(TimeSpan.FromSeconds(isolated)).State);
        Assert.Equal(original.FrameAt(TimeSpan.Zero), repaired.FrameAt(TimeSpan.Zero));
        Assert.Equal(original.FrameAt(TimeSpan.FromSeconds(4)), repaired.FrameAt(TimeSpan.FromSeconds(4)));
    }

    [Fact]
    public void BackwardResumeCannotFillAnotherSectionAcrossConfirmedAbsence()
    {
        var original = Track(WatermarkFrameState.Uncertain, WatermarkFrameState.Uncertain,
            WatermarkFrameState.Uncertain, WatermarkFrameState.Tracked, WatermarkFrameState.Absent, WatermarkFrameState.Uncertain);
        var resumed = Track(WatermarkFrameState.Tracked, WatermarkFrameState.Tracked,
            WatermarkFrameState.Tracked, WatermarkFrameState.Tracked, WatermarkFrameState.Tracked, WatermarkFrameState.Tracked);

        var repaired = original.ResumeWith(resumed, TimeSpan.FromSeconds(1), absentUntilSelection: false);

        Assert.Equal(WatermarkFrameState.Tracked, repaired.FrameAt(TimeSpan.Zero).State);
        Assert.Equal(WatermarkFrameState.Tracked, repaired.FrameAt(TimeSpan.FromSeconds(2)).State);
        Assert.Equal(WatermarkFrameState.Absent, repaired.FrameAt(TimeSpan.FromSeconds(4)).State);
        Assert.Equal(WatermarkFrameState.Uncertain, repaired.FrameAt(TimeSpan.FromSeconds(5)).State);
    }

    [Fact]
    public void ResumeWindowStartsAtTheUnresolvedSectionAndKeepsReviewedFrames()
    {
        var track = Track(WatermarkFrameState.Tracked, WatermarkFrameState.Tracked,
            WatermarkFrameState.Uncertain, WatermarkFrameState.Uncertain, WatermarkFrameState.Tracked);
        Assert.Equal((2, 3), track.ResumeWindow(TimeSpan.FromSeconds(2), absentUntilSelection: false));
        var replacement = new[]
        {
            new WatermarkFrame(new WatermarkPosition(30, 9), 10, 8, WatermarkFrameState.Tracked),
            new WatermarkFrame(new WatermarkPosition(31, 9), 10, 8, WatermarkFrameState.Tracked)
        };
        var result = track.ResumeWith(track.WithResumeWindow(2, replacement, ResumedFrameTimes), TimeSpan.FromSeconds(2), false);
        Assert.Equal(track.FrameAt(TimeSpan.Zero), result.FrameAt(TimeSpan.Zero));
        Assert.Equal(track.FrameAt(TimeSpan.FromSeconds(1)), result.FrameAt(TimeSpan.FromSeconds(1)));
        Assert.Equal(replacement[1], result.FrameAt(TimeSpan.FromSeconds(3)));
        Assert.Equal(track.FrameAt(TimeSpan.FromSeconds(4)), result.FrameAt(TimeSpan.FromSeconds(4)));
    }

    [Fact]
    public void BackwardResumeIsBoundedToTheUnresolvedBeginning()
    {
        var track = Track(WatermarkFrameState.Uncertain, WatermarkFrameState.Uncertain,
            WatermarkFrameState.Uncertain, WatermarkFrameState.Tracked, WatermarkFrameState.Tracked);
        Assert.Equal((0, 2), track.ResumeWindow(TimeSpan.FromSeconds(2), absentUntilSelection: false));
        Assert.Equal((0, 1), track.ResumeWindow(TimeSpan.FromSeconds(1), absentUntilSelection: true));
    }

    [Fact]
    public void ResumeWindowStopsAtPreviouslyConfirmedFramesOrAbsentRegions()
    {
        var track = Track(WatermarkFrameState.Tracked, WatermarkFrameState.Uncertain,
            WatermarkFrameState.Tracked, WatermarkFrameState.Uncertain, WatermarkFrameState.Uncertain,
            WatermarkFrameState.Absent, WatermarkFrameState.Uncertain);
        Assert.Equal((3, 4), track.ResumeWindow(TimeSpan.FromSeconds(3), false));
        Assert.Equal((1, 1), track.ResumeWindow(TimeSpan.FromSeconds(1), false));
    }

    [Fact]
    public void ResumeRejectsAConfirmedAnchorFarFromEveryUnresolvedFrame()
    {
        var track = Track(WatermarkFrameState.Tracked, WatermarkFrameState.Uncertain,
            WatermarkFrameState.Tracked, WatermarkFrameState.Tracked, WatermarkFrameState.Tracked);
        Assert.True(track.CanResumeAt(TimeSpan.FromSeconds(2)));
        Assert.False(track.CanResumeAt(TimeSpan.FromSeconds(4)));
        Assert.Throws<InvalidOperationException>(() => track.ResumeWindow(TimeSpan.FromSeconds(4), false));
    }

    [Fact]
    public void SourceIdentitySurvivesEditingAndRepairingATrack()
    {
        var identity = new WatermarkSourceIdentity(100, 123);
        var changed = new WatermarkSourceIdentity(100, 124);
        var track = Track(WatermarkFrameState.Tracked, WatermarkFrameState.Tracked).WithSourceIdentity(identity);
        var partial = track.MarkAllUncertainFrom(TimeSpan.FromSeconds(1));
        Assert.True(partial.MatchesSource(identity));
        Assert.False(partial.MatchesSource(changed));
        var repaired = partial.MarkAbsentFromFirstIssue();
        Assert.True(repaired.MatchesSource(identity));
        Assert.False(repaired.MatchesSource(changed));
    }

    [Fact]
    public void ResumeWindowIncludesDuplicateBoundaryTimestampsAndRejectsMismatch()
    {
        var frames = new[]
        {
            new WatermarkFrame(new WatermarkPosition(1, 0), 10, 8, WatermarkFrameState.Tracked),
            new WatermarkFrame(new WatermarkPosition(2, 0), 10, 8, WatermarkFrameState.Uncertain),
            new WatermarkFrame(new WatermarkPosition(3, 0), 10, 8, WatermarkFrameState.Uncertain),
            new WatermarkFrame(new WatermarkPosition(4, 0), 10, 8, WatermarkFrameState.Tracked)
        };
        var track = new WatermarkTrack(frames, ResumeDuplicateTimes);
        Assert.Equal((1, 2), track.ResumeWindow(TimeSpan.FromSeconds(1), false));
        Assert.Throws<InvalidOperationException>(() => track.WithResumeWindow(1, frames.Skip(1).Take(2).ToArray(), MismatchedResumeTimes));
        Assert.Equal(ResumeDuplicateTimes, track.EnumerateFrames().Select(frame => frame.Timestamp));
    }

    private static WatermarkTrack Track(params WatermarkFrameState[] states)
    {
        var frames = states.Select((state, i) => new WatermarkFrame(new WatermarkPosition(i, i), 10, 8, state)).ToArray();
        var times = Enumerable.Range(0, states.Length).Select(i => (double)i).ToArray();
        return new WatermarkTrack(frames, times);
    }
}
