using DownKyi.Core.BiliApi.VideoStream;
using DownKyi.Services.Download;
using Microsoft.Extensions.Logging.Abstractions;

using static DownKyi.Tests.DownloadPipelineTestSupport;

namespace DownKyi.Tests;

public sealed class ResolvePlaybackStageTests
{
    [Theory]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(false, true, true)]
    public async Task RepairWithPublishedMediaSkipsPlaybackAndTransfers(
        bool audio,
        bool video,
        bool durl)
    {
        var token = TestContext.Current.CancellationToken;
        var client = new TestBilibiliApiClient
        {
            GetStringAsyncHandler = (_, _) =>
                throw new InvalidOperationException("Published media must not require playback.")
        };
        using var fixture = await MediaStageFixture.CreateAsync(
            durl ? CreateDurlPlayUrl() : video ? CreateVideoOnlyPlayUrl() : CreateAudioOnlyPlayUrl(),
            downloadAudio: audio,
            downloadVideo: video,
            apiClient: client);
        var context = fixture.Context;
        context.StagingDirectory = Path.Combine(context.DownloadDirectory!, "retry");
        var published = context.Input.OutputBasePath + (video ? ".mp4" : ".m4a");
        await File.WriteAllBytesAsync(published, [1, 2, 3], token);
        Assert.True(context.RestorePublishedArtifact("media", published, token).IsSuccess);
        var resolve = new ResolvePlaybackStage(
            new TestDesktopInteractionContext().Notifications,
            fixture.Presenter,
            new DownloadPlaybackResolver(new TestWbiKeyProvider(), TimeProvider.System, client),
            NullLogger<ResolvePlaybackStage>.Instance);

        var run = await DownloadPipeline.ExecuteStagesAsync(
            [resolve, fixture.Stage, new ValidateStage()], context, token);

        Assert.True(run.Result.IsSuccess, run.Result.Error?.Message);
        Assert.Null(context.PlayUrl);
        Assert.Empty(fixture.Backend.Requests);
        Assert.Empty(context.ValidatedOutput!.PendingArtifacts);
        Assert.Empty(Directory.EnumerateFiles(context.StagingDirectory));
    }

    [Fact]
    public async Task UnavailablePlaybackReturnsSelectionFailureWithoutPublishingPlayUrl()
    {
        var client = new TestBilibiliApiClient
        {
            GetStringAsyncHandler = (_, _) =>
                throw new PlaybackUnavailableException("Selected media is unavailable.")
        };
        using var fixture = await MediaStageFixture.CreateAsync(
            CreateVideoOnlyPlayUrl(),
            downloadAudio: false,
            downloadVideo: true,
            apiClient: client);
        var stage = new ResolvePlaybackStage(
            new TestDesktopInteractionContext().Notifications,
            fixture.Presenter,
            new DownloadPlaybackResolver(new TestWbiKeyProvider(), TimeProvider.System, client),
            NullLogger<ResolvePlaybackStage>.Instance);

        var result = await stage.ExecuteAsync(fixture.Context, TestContext.Current.CancellationToken);

        Assert.False(result.IsSuccess);
        Assert.Equal("download.playback.selection-unavailable", result.Error?.Code);
        Assert.Null(fixture.Context.PlayUrl);
        Assert.Empty(fixture.Backend.Requests);
    }

    [Fact]
    public async Task CompletedDashTransferIsRestoredBeforePlaybackRefresh()
    {
        var playbackRequests = 0;
        var client = new TestBilibiliApiClient
        {
            GetStringAsyncHandler = (_, _) =>
            {
                playbackRequests++;
                throw new InvalidOperationException("Playback refresh was not needed.");
            }
        };
        using var fixture = await MediaStageFixture.CreateAsync(
            CreateAudioOnlyPlayUrl(),
            downloadAudio: true,
            downloadVideo: false,
            apiClient: client);
        var (key, filePath) = await fixture.AddCompletedAudioTransferAsync();

        fixture.Context.AudioTransferKey = null;
        fixture.Context.AudioFile = null;
        var stage = new ResolvePlaybackStage(
            new TestDesktopInteractionContext().Notifications,
            fixture.Presenter,
            new DownloadPlaybackResolver(new TestWbiKeyProvider(), TimeProvider.System, client),
            NullLogger<ResolvePlaybackStage>.Instance);

        var result = await stage.ExecuteAsync(fixture.Context, TestContext.Current.CancellationToken);

        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal(key, fixture.Context.AudioTransferKey);
        Assert.Equal(filePath, fixture.Context.AudioFile);
        Assert.Null(fixture.Context.PlayUrl);
        Assert.Equal(0, playbackRequests);
    }
}
