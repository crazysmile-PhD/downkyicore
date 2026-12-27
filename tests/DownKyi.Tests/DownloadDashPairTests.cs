using DownKyi.Core.BiliApi.VideoStream.Models;
using DownKyi.Domain.Downloads;
using DownKyi.Services.Download;
using static DownKyi.Tests.DownloadPipelineTestSupport;

namespace DownKyi.Tests;

public sealed class DownloadDashPairTests
{
    [Fact]
    public async Task ASlowSaveCannotOverwriteANewerCombinedSnapshot()
    {
        var token = TestContext.Current.CancellationToken;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var saved = new List<long?>();
        var request = new DownloadTransferRequest(
            new DownloadTaskId("pair"), ["https://example.invalid/media"], Path.GetTempPath(), "media", 0,
            static () => { }, static () => false, static _ => { },
            async (progress, cancellation) =>
            {
                if (progress.DownloadedBytes == 5) await release.Task.WaitAsync(cancellation).ConfigureAwait(true);
                saved.Add(progress.DownloadedBytes);
            },
            token)
        { ResumeLengthHint = 100 };
        using var pair = new DashTransferPair(2, 10, 90, static () => throw new InvalidOperationException());
        var audio = pair.Bind(request, true);
        var video = pair.Bind(request, false);
        Assert.Null(audio.ResumeLengthHint);
        Assert.Null(video.ResumeLengthHint);
        var audioProgress = new DownloadProgress(50, 5, 10);
        audio.PublishProgress(audioProgress);
        var firstSave = audio.PersistProgressAsync(audioProgress, token);
        var videoProgress = new DownloadProgress(10, 9, 90);
        video.PublishProgress(videoProgress);
        var secondSave = video.PersistProgressAsync(videoProgress, token);
        release.SetResult();
        await Task.WhenAll(firstSave, secondSave);
        await pair.PersistAsync(token);
        Assert.Equal([5L, 14L], saved);
    }

    [Fact]
    public async Task BothTracksStartBeforeEitherFinishesAndUseTheSameWorkerBudget()
    {
        using var fixture = await MediaStageFixture.CreateAsync(Dash(), true, true, highSpeedSplit: 6);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var count = 0;
        fixture.Backend.OnTransferAsync = async request =>
        {
            if (Interlocked.Increment(ref count) == 2) started.SetResult();
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5), request.CancellationToken).ConfigureAwait(true);
            request.PublishProgress(new DownloadProgress(100, 3, 3));
            return DownloadTransferResult.Succeeded();
        };

        var result = await fixture.Stage.ExecuteAsync(fixture.Context, TestContext.Current.CancellationToken);

        Assert.True(result.IsSuccess, result.Error?.Message);
        var requests = fixture.Backend.Requests;
        Assert.Equal(2, requests.Count);
        var session = Assert.IsType<AdaptiveDownloadSession>(requests[0].AdaptiveSession);
        Assert.Equal(6, session.MaximumWorkers);
        Assert.Same(session, requests[1].AdaptiveSession);
        Assert.NotEqual(requests[0].FileName, requests[1].FileName);
        Assert.True(File.Exists(fixture.Context.AudioFile));
        Assert.True(File.Exists(fixture.Context.VideoFile));
        var task = await fixture.GetTaskAsync();
        Assert.Equal(2, task.Transfer.CompletedFileKeys.Length);
        Assert.Equal(6L, task.Progress.DownloadedBytes);
        Assert.Equal(6L, task.Progress.TotalBytes);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(1)]
    public async Task OrdinaryModeAndOneWorkerStillFinishAudioBeforeStartingVideo(int? split)
    {
        using var fixture = await MediaStageFixture.CreateAsync(Dash(), true, true, highSpeedSplit: split);
        fixture.Backend.OnTransferAsync = request =>
        {
            Assert.Equal(split, request.AdaptiveSession?.MaximumWorkers);
            if (IsAudio(request)) Assert.Null(fixture.Context.VideoFile);
            else Assert.True(File.Exists(fixture.Context.AudioFile));
            return Task.FromResult(DownloadTransferResult.Succeeded());
        };
        var result = await fixture.Stage.ExecuteAsync(fixture.Context, TestContext.Current.CancellationToken);
        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal([true, false], fixture.Backend.Requests.Select(IsAudio));
    }

    [Fact]
    public async Task SingleTrackPreservesAdaptiveBackoffAcrossSourceChanges()
    {
        var playback = CreateVideoOnlyPlayUrl();
        playback.Dash.Video[0].BackupUrl = ["https://example.invalid/backup"];
        using var fixture = await MediaStageFixture.CreateAsync(playback, false, true, highSpeedSplit: 8);
        var backedOffWorkers = 0;
        fixture.Backend.OnTransferAsync = request =>
        {
            var session = Assert.IsType<AdaptiveDownloadSession>(request.AdaptiveSession);
            if (request.Urls[0].EndsWith("/backup", StringComparison.Ordinal))
            {
                Assert.Equal(backedOffWorkers, session.TargetWorkers);
                return Task.FromResult(DownloadTransferResult.Succeeded());
            }
            session.BackOff();
            backedOffWorkers = session.TargetWorkers;
            return Task.FromResult(DownloadTransferResult.Failed(
                DownloadTransferFailureKind.ExpiredAddress, "download.transfer.http-403"));
        };

        var result = await fixture.Stage.ExecuteAsync(fixture.Context, TestContext.Current.CancellationToken);
        Assert.True(result.IsSuccess, result.Error?.Message);
        var requests = fixture.Backend.Requests;
        Assert.Equal(2, requests.Count);
        Assert.Same(requests[0].AdaptiveSession, requests[1].AdaptiveSession);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BothWritersStopAndOnlyPauseCommitsTheCombinedProgress(bool pause)
    {
        var token = TestContext.Current.CancellationToken;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        lifetime.CancelAfter(TimeSpan.FromSeconds(10));
        using var fixture = await MediaStageFixture.CreateAsync(Dash(), true, true, highSpeedSplit: 2);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var count = 0;
        var stopped = 0;
        fixture.Backend.OnTransferAsync = async request =>
        {
            request.PublishProgress(IsAudio(request)
                ? new DownloadProgress(50, 5, 10, 50)
                : new DownloadProgress(10, 9, 90, 90));
            if (Interlocked.Increment(ref count) == 2) started.SetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, request.CancellationToken).ConfigureAwait(true);
                return DownloadTransferResult.Succeeded();
            }
            finally
            {
                Interlocked.Increment(ref stopped);
            }
        };

        var run = fixture.Stage.ExecuteAsync(fixture.Context, lifetime.Token);
        await started.Task.WaitAsync(lifetime.Token);
        if (pause)
        {
            Assert.True((await fixture.PauseAsync()).IsSuccess);
            await Assert.ThrowsAsync<DownloadPausedException>(() => run);
        }
        else
        {
            await lifetime.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        }

        Assert.Equal(2, stopped);
        var task = await fixture.GetTaskAsync();
        Assert.Empty(task.Transfer.CompletedFileKeys);
        if (pause)
        {
            Assert.Equal(14L, task.Progress.DownloadedBytes);
            Assert.Equal(100L, task.Progress.TotalBytes);
            Assert.Equal(14, task.Progress.Percentage);
            Assert.Equal(140, task.Progress.BytesPerSecond);
        }
        else
        {
            Assert.Equal(0, task.Progress.Percentage);
        }
    }

    [Fact]
    public async Task PermanentVideoFailureCancelsAndJoinsTheAudioWithoutLosingTheCause()
    {
        using var fixture = await MediaStageFixture.CreateAsync(Dash(), true, true, highSpeedSplit: 4);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        lifetime.CancelAfter(TimeSpan.FromSeconds(10));
        var audioStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var audioStopped = false;
        fixture.Backend.OnTransferAsync = async request =>
        {
            if (!IsAudio(request))
            {
                await audioStarted.Task.WaitAsync(request.CancellationToken).ConfigureAwait(true);
                return DownloadTransferResult.Failed(DownloadTransferFailureKind.Permanent, "download.video.failed");
            }

            audioStarted.SetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, request.CancellationToken).ConfigureAwait(true);
                return DownloadTransferResult.Succeeded();
            }
            finally
            {
                audioStopped = true;
            }
        };

        var result = await fixture.Stage.ExecuteAsync(fixture.Context, lifetime.Token);
        Assert.Equal("download.video.failed", result.Error?.Code);
        Assert.True(audioStopped);
        Assert.Null(fixture.Context.AudioFile);
        Assert.Null(fixture.Context.VideoFile);
    }

    [Fact]
    public async Task ExpiredVideoCanRefreshWithoutAudioAlreadyCompletedByThePair()
    {
        var api = new TestBilibiliApiClient
        {
            GetStringAsyncHandler = static (_, _) => Task.FromResult(
                """<script>window.__playinfo__={"code":0,"data":{"quality":80,"video_codecid":7,"dash":{""" +
                """ "video":[{"id":80,"codecid":7,"codecs":"avc1","base_url":"https://example.invalid/new-video"}],"audio":[]}}}</script>""")
        };
        using var fixture = await MediaStageFixture.CreateAsync(Dash(), true, true, apiClient: api, highSpeedSplit: 4,
            backendResults:
            [
                DownloadTransferResult.Failed(DownloadTransferFailureKind.ExpiredAddress, "download.transfer.http-403"),
                DownloadTransferResult.Succeeded()
            ]);
        // Keep both tracks pending at dispatch. The audio branch then finds its completed file synchronously.
        var context = fixture.Context;
        var audio = await fixture.AddCompletedAudioTransferAsync();

        var result = await fixture.Stage.ExecuteAsync(context, TestContext.Current.CancellationToken);

        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal(audio.FilePath, context.AudioFile);
        Assert.Equal(audio.Key, context.AudioTransferKey);
        Assert.True(File.Exists(context.VideoFile));
        Assert.Equal(["https://example.invalid/video", "https://example.invalid/new-video"],
            fixture.Backend.Requests.Select(request => request.Urls[0]));
    }

    [Fact]
    public async Task ExpiredTracksShareOnePlaybackRefreshAndKeepTheWorkerBudget()
    {
        var calls = 0;
        var api = new TestBilibiliApiClient
        {
            GetStringAsyncHandler = (request, _) =>
            {
                Assert.StartsWith("https://www.bilibili.com/video/", request.RequestAddress, StringComparison.Ordinal);
                Interlocked.Increment(ref calls);
                return Task.FromResult(
                    """<script>window.__playinfo__={"code":0,"data":{"quality":80,"video_codecid":7,"dash":{""" +
                    """ "video":[{"id":80,"codecid":7,"codecs":"avc1","base_url":"https://example.invalid/new-video"}],""" +
                    """ "audio":[{"id":30280,"codecs":"mp4a.40.2","base_url":"https://example.invalid/new-audio"}]}}}</script>""");
            }
        };
        using var fixture = await MediaStageFixture.CreateAsync(Dash(), true, true, apiClient: api, highSpeedSplit: 4);
        fixture.Backend.OnTransferAsync = request =>
            Task.FromResult(request.Urls[0].Contains("/new-", StringComparison.Ordinal)
                ? DownloadTransferResult.Succeeded()
                : DownloadTransferResult.Failed(DownloadTransferFailureKind.ExpiredAddress, "download.transfer.http-403"));

        var result = await fixture.Stage.ExecuteAsync(fixture.Context, TestContext.Current.CancellationToken);
        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal(1, calls);
        var requests = fixture.Backend.Requests;
        Assert.Equal(4, requests.Count);
        Assert.All(requests, request => Assert.Same(requests[0].AdaptiveSession, request.AdaptiveSession));
    }

    private static bool IsAudio(DownloadTransferRequest request) =>
        request.Urls[0].EndsWith("/audio", StringComparison.Ordinal);

    private static PlayUrl Dash()
    {
        var playback = CreateVideoOnlyPlayUrl();
        playback.Dash.Audio = CreateAudioOnlyPlayUrl().Dash.Audio;
        return playback;
    }
}
