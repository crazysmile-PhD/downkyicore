using DownKyi.Application.Desktop;
using DownKyi.Core.BiliApi.VideoStream;
using DownKyi.Core.BiliApi.VideoStream.Models;
using DownKyi.Domain.Downloads;
using DownKyi.Presentation;
using DownKyi.Services;
using DownKyi.Services.Download;

namespace DownKyi.Tests;

public sealed class DownloadQualityAdjustmentTests
{
    [Fact]
    public async Task ChangingQualityReplansEverySelectedPageUsingThePreviewSnapshot()
    {
        var first = CreatePage("first", [127, 80], [30280, 30251]);
        var second = CreatePage("second", [64], [30232]);
        var prepared = new PreparedDownload([
            new PreparedDownloadSection(new VideoSection(), [first, second])
        ]);
        var dialogs = new PreviewDialog(new DownloadQualityPreference(80, 31251));
        var planner = new DownloadActionPlanner(new DownloadContentConflictResolver(dialogs));

        var plan = await planner.PlanAsync(
            DownloadContentSelection.None with { Video = true, Audio = true }, prepared,
            isAll: true, new DownloadContentConflictChoices(), TestContext.Current.CancellationToken);

        Assert.NotNull(dialogs.Preview);
        Assert.Equal(2, dialogs.Preview.Items.Count);
        var pages = Assert.Single(plan.Sections).Pages;
        Assert.Equal([80, 64], pages.Select(page => page.VideoQuality!.Quality));
        Assert.Equal(["Hi-Res无损", "中质量"], pages.Select(page => page.AudioQualityFormat));
        Assert.Equal(dialogs.Preview.Items.Select(item => item.VideoQuality),
            pages.Select(page => page.VideoQuality!.QualityFormat));
        Assert.Equal(dialogs.Preview.Items.Select(item => item.AudioQuality),
            pages.Select(page => page.AudioQualityFormat));
        Assert.Equal(127, first.VideoQuality!.Quality);
    }

    [Fact]
    public async Task SkippingQualityMismatchesUsesTheNewPreferenceForEveryPage()
    {
        var prepared = new PreparedDownload([
            new PreparedDownloadSection(new VideoSection(),
                [CreatePage("first", [127, 80], [30280]), CreatePage("second", [64], [30280])])
        ]);
        var dialogs = new PreviewDialog(new DownloadQualityPreference(80, 30280), DownloadContentConflictAction.SkipPage);
        var planner = new DownloadActionPlanner(new DownloadContentConflictResolver(dialogs));

        var plan = await planner.PlanAsync(DownloadContentSelection.None with { Video = true, Audio = true },
            prepared, true, new DownloadContentConflictChoices(), TestContext.Current.CancellationToken);

        Assert.Equal(80, Assert.Single(Assert.Single(plan.Sections).Pages).VideoQuality!.Quality);
        Assert.Equal(1, plan.SkippedCount);
        Assert.Equal(2, dialogs.Preview!.Items.Count);
    }

    [Fact]
    public async Task MixedUnavailableAudioAndLowerVideoIsResolvedAfterQualityChoice()
    {
        var prepared = new PreparedDownload([
            new PreparedDownloadSection(new VideoSection(), [CreatePage("mixed", [64], [])])
        ]);
        var dialogs = new PreviewDialog(new DownloadQualityPreference(80, 30280));
        var planner = new DownloadActionPlanner(new DownloadContentConflictResolver(dialogs));

        var plan = await planner.PlanAsync(DownloadContentSelection.None with { Video = true, Audio = true },
            prepared, true, new DownloadContentConflictChoices(), TestContext.Current.CancellationToken);

        var page = Assert.Single(Assert.Single(plan.Sections).Pages);
        Assert.Equal(64, page.VideoQuality!.Quality);
        Assert.True(page.FinalizedContent.Video);
        Assert.False(page.FinalizedContent.Audio);
        Assert.Equal(2, dialogs.RequestCount);
    }

    [Fact]
    public async Task PreviewOmitsVideoOnlyPagesWhenOnlyAudioWasRequested()
    {
        var prepared = new PreparedDownload([
            new PreparedDownloadSection(new VideoSection(),
                [CreatePage("audio", [80], [30232]), CreatePage("video-only", [80], [])])
        ]);
        var dialogs = new PreviewDialog(new DownloadQualityPreference(80, 30280));
        var planner = new DownloadActionPlanner(new DownloadContentConflictResolver(dialogs));

        var plan = await planner.PlanAsync(DownloadContentSelection.None with { Audio = true }, prepared,
            true, new DownloadContentConflictChoices(), TestContext.Current.CancellationToken);

        Assert.Equal("audio", Assert.Single(dialogs.Preview!.Items).PageName);
        Assert.Equal("audio", Assert.Single(Assert.Single(plan.Sections).Pages).Page.Name);
    }

    [Fact]
    public async Task BulkAcceptanceWithoutPreviewUsesOriginalPreparedQuality()
    {
        var prepared = new PreparedDownload([
            new PreparedDownloadSection(new VideoSection(), [CreatePage("first", [64], [30232])])
        ]);
        var planner = new DownloadActionPlanner(new DownloadContentConflictResolver(new BulkAcceptDialog()));

        var plan = await planner.PlanAsync(DownloadContentSelection.None with { Audio = true, Video = true },
            prepared, true, new DownloadContentConflictChoices(), TestContext.Current.CancellationToken);

        var page = Assert.Single(Assert.Single(plan.Sections).Pages);
        Assert.Equal(64, page.VideoQuality!.Quality);
        Assert.Equal("中质量", page.AudioQualityFormat);
    }

    [Fact]
    public async Task OriginalPreferenceUsesPreparedQualityWithoutAnotherRequest()
    {
        var prepared = CreatePage("first", [64], [30232]);
        var info = new QualityInfoService();

        var result = await DownloadPreparationService.RefreshQualityAsync(info, prepared,
            DownloadContentSelection.None with { Video = true, Audio = true }, prepared.PreferredQuality!,
            7, TestContext.Current.CancellationToken);

        Assert.Same(prepared, result);
        Assert.Empty(info.Requests);
    }

    [Fact]
    public async Task ChangedPreferenceSupplementsHigherOnlyCacheWithExactQuality()
    {
        var prepared = CreatePage("first", [127], [30280]);
        var info = new QualityInfoService();

        var result = await DownloadPreparationService.RefreshQualityAsync(info, prepared,
            DownloadContentSelection.None with { Video = true }, new DownloadQualityPreference(80, 30280),
            7, TestContext.Current.CancellationToken);

        var request = Assert.Single(info.Requests);
        Assert.True(request.RequireExactMatch);
        Assert.Equal(80, request.PreferredVideoQuality);
        Assert.Equal(80, result.VideoQuality!.Quality);
        Assert.Equal(127, prepared.VideoQuality!.Quality);
    }

    [Fact]
    public async Task ChangingVideoDoesNotRequeryUnchangedLowerAudio()
    {
        var prepared = CreatePage("first", [127, 80], [30232]);
        var info = new QualityInfoService();

        var result = await DownloadPreparationService.RefreshQualityAsync(info, prepared,
            DownloadContentSelection.None with { Video = true, Audio = true }, new DownloadQualityPreference(80, 30280),
            7, TestContext.Current.CancellationToken);

        Assert.Empty(info.Requests);
        Assert.Equal(80, result.VideoQuality!.Quality);
        Assert.Equal("中质量", result.AudioQualityFormat);
    }

    private static PreparedDownloadPage CreatePage(string name, int[] videoQualities, int[] audioQualities)
    {
        var availability = new PlayUrlAvailability(
            videoQualities.Select(quality => new PlayUrlVideoAvailability(quality, 7, PlayUrlStreamKind.Dash,
                quality.ToString(System.Globalization.CultureInfo.InvariantCulture))).ToArray(), audioQualities);
        var page = new VideoPage { Name = name, IsSelected = true, PlaybackAvailability = availability };
        var initialPreference = new DownloadQualityPreference(127, 30280);
        var initial = PreparedDownloadPage.Create(page, new VideoInfoView())
            .SelectQuality(initialPreference, availability, 7) with
        { PreferredQuality = initialPreference };
        return initial with
        {
            RefreshQualityAsync = (preference, cancellationToken) =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                return Task.FromResult(initial.SelectQuality(preference, availability, 7));
            }
        };
    }

    private sealed class PreviewDialog(
        DownloadQualityPreference preference,
        DownloadContentConflictAction action = DownloadContentConflictAction.UseAvailableContent) : IAppDialogService
    {
        public DownloadQualityPreview? Preview { get; private set; }
        public int RequestCount { get; private set; }

        public async Task<AppDialogResult> ShowAsync(AppDialogRequest request, CancellationToken cancellationToken = default)
        {
            var prompt = (DownloadContentConflictPrompt)request.Parameters![DownloadContentConflictDialogContract.PromptParameter]!;
            RequestCount++;
            if (prompt.QualityPreference != null)
                Preview = await prompt.PreviewQualityAsync(preference, cancellationToken).ConfigureAwait(false);
            return new AppDialogResult(AppDialogOutcome.Accepted,
                DownloadContentConflictDialogContract.Encode(new DownloadContentConflictDecision(
                    action, true, prompt.QualityPreference == null ? null : Preview)));
        }
    }

    private sealed class BulkAcceptDialog : IAppDialogService
    {
        public Task<AppDialogResult> ShowAsync(AppDialogRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new AppDialogResult(AppDialogOutcome.Accepted,
                DownloadContentConflictDialogContract.Encode(new DownloadContentConflictDecision(
                    DownloadContentConflictAction.UseAvailableContent, true))));
    }

    private sealed class QualityInfoService : IInfoService
    {
        public List<PlaybackDiscoveryRequest> Requests { get; } = [];
        public VideoInfoView? GetVideoView(CancellationToken cancellationToken = default) => null;
        public IList<VideoSection>? GetVideoSections(bool noUgc, CancellationToken cancellationToken = default) => null;
        public IList<VideoPage>? GetVideoPages(CancellationToken cancellationToken = default) => null;
        public Task<PlayUrl?> GetVideoStreamAsync(VideoPage page, PlaybackDiscoveryRequest request,
            CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            return Task.FromResult<PlayUrl?>(new PlayUrl
            {
                Dash = new PlayUrlDash
                {
                    Video = [new PlayUrlDashVideo { Id = 80, CodecId = 7, BaseAddress = "https://media.invalid/video" }]
                }
            });
        }
    }
}
