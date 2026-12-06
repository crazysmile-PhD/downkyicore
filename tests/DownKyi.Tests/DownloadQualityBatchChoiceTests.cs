using System.Globalization;
using DownKyi.Application.Desktop;
using DownKyi.Core.BiliApi.BiliUtils;
using DownKyi.Core.BiliApi.VideoStream.Models;
using DownKyi.Domain.Downloads;
using DownKyi.Presentation;
using DownKyi.Services.Download;
using DownKyi.Services.Video;

namespace DownKyi.Tests;

public sealed class DownloadQualityBatchChoiceTests
{
    [Fact]
    public async Task EachPageOffersItsOwnOptionsAndManualChoicesReachTheDownloadAndFuturePreference()
    {
        using var settings = new TestSettingsStore();
        settings.Store.Update(current => current with
        {
            Video = current.Video with { Quality = 127, AudioQuality = 30280 }
        });
        var dialogs = new ChoosingDialog(prompt =>
        {
            Assert.Equal(2, prompt.Items.Count);
            var first = prompt.Items[0];
            var second = prompt.Items[1];
            Assert.Equal(120, first.SelectedVideo!.Quality);
            Assert.Equal(80, second.SelectedVideo!.Quality);
            Assert.Contains(first.VideoOptions!, option => option.Quality == 80);
            Assert.DoesNotContain(second.VideoOptions!, option => option.Quality == 120);
            Assert.Equal(30232, first.SelectedAudioId);
            Assert.Equal(30216, second.SelectedAudioId);
            return new DownloadContentConflictDecision(DownloadContentConflictAction.UseAvailableContent, true,
            [
                new DownloadQualityChoice(0, first.VideoOptions!.Single(option => option.Quality == 80),
                    30216, true, true),
                new DownloadQualityChoice(1, second.VideoOptions!.Single(option => option.Quality == 32),
                    30216, true, false)
            ]);
        });
        var planner = new DownloadActionPlanner(new DownloadContentConflictResolver(dialogs), settings.Store);
        var prepared = CreatePrepared(
            CreatePage("first", [120, 80], [30232, 30216]),
            CreatePage("second", [80, 32], [30216]));

        var result = await planner.PlanAsync(DownloadContentSelection.None with { Video = true, Audio = true },
            prepared, false, new DownloadContentConflictChoices(), TestContext.Current.CancellationToken);

        var pages = Assert.Single(result.Sections).Pages;
        Assert.Equal([80, 32], pages.Select(page => page.VideoQuality!.Quality).ToArray());
        Assert.Equal(["低质量", "低质量"], pages.Select(page => page.AudioQualityFormat).ToArray());
        Assert.Equal(32, settings.Store.Current.Video.Quality);
        Assert.Equal(30216, settings.Store.Current.Video.AudioQuality);
        var nextPage = new VideoPage();
        var availability = CreateAvailability([80, 32], [30280, 30216]);
        VideoPagePlaybackMapper.ApplyAvailability(availability, nextPage, settings.Store.Current);
        Assert.Equal(32, nextPage.VideoQuality!.Quality);
        Assert.Equal("低质量", nextPage.AudioQualityFormat);
    }

    [Fact]
    public async Task AcceptingAutomaticRecommendationsDoesNotOverwriteThePreferredQualities()
    {
        using var settings = new TestSettingsStore();
        settings.Store.Update(current => current with
        {
            Video = current.Video with { Quality = 127, AudioQuality = 30280 }
        });
        var dialogs = new ChoosingDialog(prompt => new DownloadContentConflictDecision(
            DownloadContentConflictAction.UseAvailableContent, true,
            [new DownloadQualityChoice(0, prompt.Items[0].SelectedVideo, prompt.Items[0].SelectedAudioId)]));
        var planner = new DownloadActionPlanner(new DownloadContentConflictResolver(dialogs), settings.Store);

        var result = await planner.PlanAsync(DownloadContentSelection.None with { Video = true, Audio = true },
            CreatePrepared(CreatePage("first", [120, 80], [30232])), false,
            new DownloadContentConflictChoices(), TestContext.Current.CancellationToken);

        Assert.Equal(120, Assert.Single(Assert.Single(result.Sections).Pages).VideoQuality!.Quality);
        Assert.Equal(127, settings.Store.Current.Video.Quality);
        Assert.Equal(30280, settings.Store.Current.Video.AudioQuality);
    }

    [Fact]
    public async Task SkippingAnAffectedPageDoesNotSaveItsStagedQualityChoice()
    {
        using var settings = new TestSettingsStore();
        settings.Store.Update(current => current with { Video = current.Video with { Quality = 127 } });
        var dialogs = new ChoosingDialog(prompt => new DownloadContentConflictDecision(
            DownloadContentConflictAction.SkipPage, true,
            [new DownloadQualityChoice(0, prompt.Items[0].VideoOptions!.Single(option => option.Quality == 80), null, true)]));
        var planner = new DownloadActionPlanner(new DownloadContentConflictResolver(dialogs), settings.Store);

        var result = await planner.PlanAsync(DownloadContentSelection.None with { Video = true },
            CreatePrepared(CreatePage("first", [120, 80], [30232])), false,
            new DownloadContentConflictChoices(), TestContext.Current.CancellationToken);

        Assert.Empty(Assert.Single(result.Sections).Pages);
        Assert.Equal(127, settings.Store.Current.Video.Quality);
    }

    [Fact]
    public async Task CancellationWhileWaitingDoesNotSaveQualityPreference()
    {
        using var settings = new TestSettingsStore();
        settings.Store.Update(current => current with { Video = current.Video with { Quality = 127 } });
        using var cancellation = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var planner = new DownloadActionPlanner(new DownloadContentConflictResolver(new CancelingDialog(entered)), settings.Store);
        var planning = planner.PlanAsync(DownloadContentSelection.None with { Video = true },
            CreatePrepared(CreatePage("first", [120, 80], [30232])), false,
            new DownloadContentConflictChoices(), cancellation.Token);
        await entered.Task.WaitAsync(TestContext.Current.CancellationToken);

        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => planning);
        Assert.Equal(127, settings.Store.Current.Video.Quality);
    }

    private static PreparedDownload CreatePrepared(params VideoPage[] pages) =>
        PreparedDownload.Create(new VideoInfoView(), [new VideoSection { VideoPages = pages }]);

    private static VideoPage CreatePage(string name, int[] videos, int[] audios)
    {
        var page = new VideoPage { Name = name, IsSelected = true, PlaybackAvailability = CreateAvailability(videos, audios) };
        page.SetAutomaticVideoQuality(new VideoQuality
        {
            Quality = videos[0],
            QualityFormat = videos[0].ToString(CultureInfo.InvariantCulture),
            SelectedVideoCodec = "H.264/AVC"
        }, new PlaybackQualityMatch(127, videos[0], PlaybackQualityMatchKind.Lower));
        page.SetAutomaticAudioQuality(PlaybackQualityCatalog.GetAudioQualities().Single(option => option.Id == audios[0]).Name,
            new PlaybackQualityMatch(30280, audios[0], PlaybackQualityMatchKind.Lower));
        return page;
    }

    private static PlayUrlAvailability CreateAvailability(int[] videos, int[] audios) => new(
        videos.Select(id => new PlayUrlVideoAvailability(id, 7, PlayUrlStreamKind.Dash, id.ToString(CultureInfo.InvariantCulture))).ToArray(),
        audios);

    private sealed class ChoosingDialog(Func<DownloadContentConflictPrompt, DownloadContentConflictDecision> choose) : IAppDialogService
    {
        public Task<AppDialogResult> ShowAsync(AppDialogRequest request, CancellationToken cancellationToken = default)
        {
            var prompt = Assert.IsType<DownloadContentConflictPrompt>(
                request.Parameters![DownloadContentConflictDialogContract.PromptParameter]);
            return Task.FromResult(new AppDialogResult(AppDialogOutcome.Accepted,
                DownloadContentConflictDialogContract.Encode(choose(prompt))));
        }
    }

    private sealed class CancelingDialog(TaskCompletionSource entered) : IAppDialogService
    {
        public async Task<AppDialogResult> ShowAsync(AppDialogRequest request, CancellationToken cancellationToken = default)
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            throw new InvalidOperationException();
        }
    }
}
