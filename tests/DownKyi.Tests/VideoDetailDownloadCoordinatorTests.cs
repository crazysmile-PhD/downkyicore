using DownKyi.Application.Bilibili;
using DownKyi.Application.Downloads;
using DownKyi.Application.Media;
using DownKyi.Core.BiliApi.VideoStream;
using DownKyi.Domain.Downloads;
using DownKyi.Presentation;
using DownKyi.Services;
using DownKyi.Services.Download;
using DownKyi.Services.Media;
using DownKyi.Services.Video;

namespace DownKyi.Tests;

public sealed class VideoDetailDownloadCoordinatorTests : IDisposable
{
    private readonly TestSettingsStore _settings = new();

    public void Dispose() => _settings.Dispose();

    [Fact]
    public async Task PreCanceledAddDoesNotCreateDownloadService()
    {
        var factory = new RecordingFactory();
        var coordinator = CreateCoordinator(factory);
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => coordinator.AddAsync(
            new BilibiliBvidInput("BV17x411w7KC"),
            new VideoInfoView(),
            [],
            isAll: false,
            cancellation.Token));

        Assert.Equal(0, factory.CreateCount);
    }

    [Fact]
    public async Task CanceledSelectionReturnsCanceledWithoutCallingPreparation()
    {
        var session = new RecordingSession(selectionAccepted: false);
        var coordinator = CreateCoordinator(new RecordingFactory(session));

        var result = await coordinator.AddAsync(
            new BilibiliBvidInput("BV17x411w7KC"),
            new VideoInfoView(),
            [],
            isAll: false,
            TestContext.Current.CancellationToken);

        Assert.Equal(DownloadAddOutcome.Canceled, result.Outcome);
        Assert.Equal(DownloadAddStopReason.SelectionCanceled, result.StopReason);
        Assert.Equal(1, session.DirectorySelectionCount);
        Assert.Equal(0, session.PrepareCount);
        Assert.Equal(0, session.AddCount);
    }

    [Fact]
    public async Task SelectedVideoWithoutPreparsedPlaybackIsPreparedBeforeItIsAdded()
    {
        var session = new RecordingSession();
        var coordinator = CreateCoordinator(new RecordingFactory(session));
        var video = new VideoInfoView();
        var page = new VideoPage
        {
            IsSelected = true
        };
        IList<VideoSection> sections = [new VideoSection { VideoPages = [page] }];

        var result = await coordinator.AddAsync(
            new BilibiliBvidInput("BV17x411w7KC"),
            video,
            sections,
            isAll: false,
            TestContext.Current.CancellationToken);

        Assert.Equal(DownloadAddOutcome.Submitted, result.Outcome);
        Assert.Equal(1, session.PrepareCount);
        Assert.Equal(1, session.AddCount);
        Assert.NotSame(video, Assert.Single(Assert.Single(session.CreatedPreparedDownload!.Sections).Pages).Video);
        Assert.Equal(session.Selection.Directory, session.ReceivedDirectory);
        Assert.NotNull(session.ReceivedFinalizedDownload);
        Assert.Same(page, session.ReceivedSubtitlePage);
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 3)]
    public void SnapshotCopiesOnlyRequestedPagesAndKeepsSectionOrder(bool isAll, int pageCount)
    {
        var selected = new VideoPage { IsSelected = true, Cid = 2 };
        var sections = new VideoSection[]
        {
            new() { Id = 1, VideoPages = [new VideoPage { Cid = 1 }] },
            new() { Id = 2, VideoPages = [selected, new VideoPage { Cid = 3 }] }
        };

        var snapshot = VideoDownloadSnapshot.Capture(new VideoInfoView(), sections, isAll, out var subtitlePage);

        Assert.Equal([1L, 2L], snapshot.Sections.Select(section => section.Id));
        Assert.Equal(pageCount, snapshot.Sections.Sum(section => section.VideoPages.Count));
        Assert.Same(isAll ? null : selected, subtitlePage);
        var copy = snapshot.Sections[1].VideoPages[0];
        Assert.NotSame(selected, copy);
        Assert.Equal(2, copy.Cid);
        selected.IsSelected = false;
        Assert.True(copy.IsSelected);
    }

    [Fact]
    public async Task SubmissionCapturesSelectionBeforeBackgroundPreparation()
    {
        var session = new RecordingSession();
        var submitter = new DeferredBatchSubmitter();
        var coordinator = CreateCoordinator(new RecordingFactory(session), submitter);
        var page = new VideoPage { IsSelected = true, Name = "original" };
        var video = new VideoInfoView { Title = "original title" };
        using var pageCancellation = new CancellationTokenSource();

        var result = await coordinator.AddAsync(
            new BilibiliBvidInput("BV17x411w7KC"), video,
            [new VideoSection { VideoPages = [page] }], false, pageCancellation.Token);
        Assert.Equal(DownloadAddOutcome.Submitted, result.Outcome);
        Assert.Equal(0, session.PrepareCount);
        await pageCancellation.CancelAsync();

        page.IsSelected = true;
        page.Name = "changed";
        video.Title = "changed title";
        var second = await coordinator.AddAsync(
            new BilibiliBvidInput("BV17x411w7KC"), video,
            [new VideoSection { VideoPages = [page] }], false, TestContext.Current.CancellationToken);
        Assert.Equal(DownloadAddOutcome.Submitted, second.Outcome);
        Assert.Equal(2, submitter.Count);
        Assert.Equal(0, session.PrepareCount);
        page.IsSelected = false;
        await submitter.RunAsync(0, TestContext.Current.CancellationToken);
        var prepared = Assert.Single(Assert.Single(session.CreatedPreparedDownload!.Sections).Pages);
        Assert.True(prepared.Page.IsSelected);
        Assert.Equal("original", prepared.Page.Name);
        Assert.Equal("original title", prepared.Video.Title);
    }

    private sealed class RecordingFactory(IAddToDownloadSession? session = null)
        : IAddToDownloadServiceFactory
    {
        public int CreateCount { get; private set; }

        public IAddToDownloadSession Create(PlayStreamType streamType)
        {
            CreateCount++;
            return session
                ?? throw new InvalidOperationException("A download service should not have been created.");
        }

    }

    private sealed class RecordingSession(bool selectionAccepted = true) : IAddToDownloadSession
    {
        public int DirectorySelectionCount { get; private set; }

        public int AddCount { get; private set; }

        public int PrepareCount { get; private set; }

        public DownloadAddSelection Selection { get; } = new(
            @"D:\Downloads",
            DownloadContentSelection.None with { Video = true });

        public string? ReceivedDirectory { get; private set; }

        public PreparedDownload? CreatedPreparedDownload { get; private set; }

        public FinalizedDownload? ReceivedFinalizedDownload { get; private set; }

        public VideoPage? ReceivedSubtitlePage { get; private set; }

        public Task<DownloadSelectionResult> SelectDownloadAsync(
            VideoPage? subtitlePage = null,
            CancellationToken cancellationToken = default)
        {
            DirectorySelectionCount++;
            ReceivedSubtitlePage = subtitlePage;
            return Task.FromResult(selectionAccepted
                ? DownloadSelectionResult.Accepted(Selection)
                : DownloadSelectionResult.Canceled);
        }

        public Task<PreparedDownload> PrepareAsync(
            VideoInfoView videoInfoView,
            IList<VideoSection> videoSections,
            DownloadContentSelection requestedContent,
            bool isAll,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Assert.False(isAll);
            Assert.Equal(Selection.RequestedContent, requestedContent);
            PrepareCount++;
            CreatedPreparedDownload = PreparedDownload.Create(videoInfoView, videoSections);
            return Task.FromResult(CreatedPreparedDownload);
        }

        public Task<PreparedDownload?> PrepareAsync(
            BilibiliMediaInput input,
            IInfoService videoInfoService,
            DownloadContentSelection requestedContent,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<DownloadAddResult> AddToDownloadBatch(
            DownloadAddSelection selection,
            IReadOnlyList<FinalizedDownload> finalizedDownloads,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            AddCount++;
            ReceivedDirectory = selection.Directory;
            ReceivedFinalizedDownload = Assert.Single(finalizedDownloads);
            return Task.FromResult(DownloadAddResult.FromCounts(
                addedCount: 1,
                duplicateCount: 0,
                failedCount: 0,
                skippedCount: 0));
        }
    }

    private VideoDetailDownloadCoordinator CreateCoordinator(
        IAddToDownloadServiceFactory factory,
        IDownloadBatchSubmitter? submitter = null)
    {
        var resolver = new DownloadContentConflictResolver(new UnexpectedDialogService());
        return new VideoDetailDownloadCoordinator(factory, new DownloadActionPlanner(resolver, _settings.Store),
            submitter ?? new ImmediateBatchSubmitter());
    }

    private sealed class ImmediateBatchSubmitter : IDownloadBatchSubmitter
    {
        public async Task SubmitAsync(string title,
            Func<IProgress<ContentDownloadBatchProgress>, CancellationToken, Task<ContentDownloadBatchResult?>> execute,
            CancellationToken cancellationToken)
        {
            await execute(new Progress<ContentDownloadBatchProgress>(), cancellationToken).ConfigureAwait(false);
        }
    }

    private sealed class DeferredBatchSubmitter : IDownloadBatchSubmitter
    {
        private readonly List<Func<IProgress<ContentDownloadBatchProgress>, CancellationToken,
            Task<ContentDownloadBatchResult?>>> _executions = [];

        public int Count => _executions.Count;

        public Task SubmitAsync(string title,
            Func<IProgress<ContentDownloadBatchProgress>, CancellationToken, Task<ContentDownloadBatchResult?>> execute,
            CancellationToken cancellationToken)
        {
            _executions.Add(execute);
            return Task.CompletedTask;
        }

        public async Task RunAsync(int index, CancellationToken token)
        {
            await _executions[index](new Progress<ContentDownloadBatchProgress>(), token).ConfigureAwait(false);
        }
    }

    private sealed class UnexpectedDialogService : DownKyi.Application.Desktop.IAppDialogService
    {
        public Task<DownKyi.Application.Desktop.AppDialogResult> ShowAsync(
            DownKyi.Application.Desktop.AppDialogRequest request,
            CancellationToken cancellationToken = default) => throw new InvalidOperationException(
                $"Unexpected dialog: {request.Dialog}.");
    }
}
