using DownKyi.Core.BiliApi.VideoStream;
using DownKyi.Services.Download;
using Microsoft.Extensions.Logging.Abstractions;

using static DownKyi.Tests.DownloadPipelineTestSupport;

namespace DownKyi.Tests;

public sealed class ResolvePlaybackStageTests
{
    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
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
        if (audio)
        {
            await fixture.AddCompletedAudioTransferAsync();
            fixture.Context.AudioFile = null;
            fixture.Context.AudioTransferKey = null;
        }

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
        Assert.Null(context.AudioFile);
        Assert.False(context.NeedsPendingAudio);
        Assert.False(context.NeedsPendingVideo);
        Assert.Empty(context.ValidatedOutput!.PendingArtifacts);
        Assert.Empty(Directory.EnumerateFiles(context.StagingDirectory));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnavailablePlaybackReturnsSelectionFailureWithoutPublishingPlayUrl(bool missingPublishedMedia)
    {
        var token = TestContext.Current.CancellationToken;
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
        if (missingPublishedMedia)
        {
            var missing = fixture.Context.Input.OutputBasePath + ".mp4";
            Assert.True(fixture.Context.RestorePublishedArtifact("media", missing, token).IsSuccess);
            Assert.Equal(missing, fixture.Context.MissingPublishedArtifacts["media"]);
        }

        var stage = new ResolvePlaybackStage(
            new TestDesktopInteractionContext().Notifications,
            fixture.Presenter,
            new DownloadPlaybackResolver(new TestWbiKeyProvider(), TimeProvider.System, client),
            NullLogger<ResolvePlaybackStage>.Instance);

        var result = await stage.ExecuteAsync(fixture.Context, token);

        Assert.False(result.IsSuccess);
        Assert.Equal("download.playback.selection-unavailable", result.Error?.Code);
        Assert.Null(fixture.Context.PlayUrl);
        Assert.Empty(fixture.Backend.Requests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CompletedDashTransferIsRestoredBeforePlaybackRefresh(bool migrateToStaging)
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
        if (migrateToStaging)
        {
            fixture.Context.StagingDirectory = Path.Combine(fixture.Context.DownloadDirectory!, "retry");
        }

        var stage = new ResolvePlaybackStage(
            new TestDesktopInteractionContext().Notifications,
            fixture.Presenter,
            new DownloadPlaybackResolver(new TestWbiKeyProvider(), TimeProvider.System, client),
            NullLogger<ResolvePlaybackStage>.Instance);

        var result = await stage.ExecuteAsync(fixture.Context, TestContext.Current.CancellationToken);

        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal(key, fixture.Context.AudioTransferKey);
        var restored = Path.Combine(fixture.Context.StagingDirectory!, Path.GetFileName(filePath));
        Assert.Equal(restored, fixture.Context.AudioFile);
        Assert.Equal(await File.ReadAllBytesAsync(filePath, TestContext.Current.CancellationToken),
            await File.ReadAllBytesAsync(restored, TestContext.Current.CancellationToken));
        Assert.Null(fixture.Context.PlayUrl);
        Assert.Equal(0, playbackRequests);
    }
}
