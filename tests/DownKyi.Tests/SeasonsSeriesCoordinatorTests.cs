using DownKyi.Application.Bilibili;
using DownKyi.Application.Desktop;
using DownKyi.Application.Downloads;
using DownKyi.Application.Lifetime;
using DownKyi.Application.Media;
using DownKyi.Core.BiliApi;
using DownKyi.Core.BiliApi.VideoStream;
using DownKyi.Domain.Downloads;
using DownKyi.Platform;
using DownKyi.Presentation;
using DownKyi.Services;
using DownKyi.Services.Download;
using DownKyi.Services.Media;
using DownKyi.Services.UserSpace;
using Microsoft.Extensions.Logging.Abstractions;

namespace DownKyi.Tests;

public sealed class SeasonsSeriesCoordinatorTests
{
    [Fact]
    public async Task EmptyPageBeforeReportedTotalFailsInsteadOfSubmittingPartialCollection()
    {
        var processor = new RecordingBatchProcessor();
        var submitter = new CapturingSubmitter();
        var client = new TestBilibiliApiClient
        {
            GetStringAsyncHandler = (request, _) => Task.FromResult(
                request.RequestAddress.Contains("/x/series/series?", StringComparison.Ordinal)
                    ? """{ "code": 0, "data": { "meta": { "mid": 42, "series_id": 99, "name": "series", "total": 2 } } }"""
                    : request.RequestAddress.Contains("pn=2", StringComparison.Ordinal)
                        ? """{ "code": 0, "data": { "aids": [], "archives": [] } }"""
                        : """{ "code": 0, "data": { "aids": [1], "archives": [{ "aid": 1, "bvid": "BV17x411w7KC", "title": "one" }] } }""")
        };
        var coordinator = new SeasonsSeriesCoordinator(new ThrowingDownloadCoordinator(), client,
            new RecordingDownloadFactory(), processor, submitter);
        await coordinator.AddAllToDownloadAsync(42, 99, SeasonsSeriesKind.Series, 1, "series", TestContext.Current.CancellationToken);

        await Assert.ThrowsAsync<FormatException>(() => submitter.Execute!(
            new Progress<ContentDownloadBatchProgress>(), TestContext.Current.CancellationToken));
        Assert.False(processor.Executed.Task.IsCompleted);
    }

    [Fact]
    public async Task DownloadAllDiscoversInBackgroundAndAcceptsAnotherBatch()
    {
        using var lifetime = new ApplicationCancellation();
        using var pageCancellation = new CancellationTokenSource();
        var pageTwoStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePageTwo = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var processor = new RecordingBatchProcessor();
        var metadataRequests = 0;
        var archiveRequests = 0;
        var client = new TestBilibiliApiClient
        {
            GetStringAsyncHandler = async (request, token) =>
            {
                if (request.RequestAddress.Contains("/x/series/series?", StringComparison.Ordinal))
                {
                    Interlocked.Increment(ref metadataRequests);
                    return """{ "code": 0, "data": { "meta": { "mid": 42, "series_id": 99, "name": "series", "total": 3 } } }""";
                }

                Interlocked.Increment(ref archiveRequests);
                if (request.RequestAddress.Contains("pn=2", StringComparison.Ordinal))
                {
                    pageTwoStarted.TrySetResult();
                    await releasePageTwo.Task.WaitAsync(token).ConfigureAwait(false);
                    return """{ "code": 0, "data": { "aids": [3], "archives": [{ "aid": 3, "bvid": "BV1xx411c7mD", "title": "three" }] } }""";
                }

                return """{ "code": 0, "data": { "aids": [1,2], "archives": [{ "aid": 1, "bvid": "BV17x411w7KC", "title": "one" }, { "aid": 2, "bvid": "BV1G1421D7mL", "title": "two" }] } }""";
            }
        };
        using var owner = new ContentDownloadBatchOwner(processor, lifetime, new InlineDispatcher(),
            new Notifications(), new ContentDownloadBatchDialogScope(), NullLogger<ContentDownloadBatchOwner>.Instance);
        await owner.StartAsync(TestContext.Current.CancellationToken);
        var coordinator = new SeasonsSeriesCoordinator(new ThrowingDownloadCoordinator(), client,
            new RecordingDownloadFactory(), processor, owner);
        try
        {
            var submitted = await coordinator.AddAllToDownloadAsync(
                42, 99, SeasonsSeriesKind.Series, 2, "series", pageCancellation.Token);
            Assert.True(submitted?.Submitted);
            await pageTwoStarted.Task.WaitAsync(TestContext.Current.CancellationToken);
            await pageCancellation.CancelAsync();
            await owner.SubmitAsync("other", (_, _) =>
            {
                secondStarted.TrySetResult();
                return Task.FromResult<ContentDownloadBatchResult?>(new ContentDownloadBatchResult(1, 0));
            }, TestContext.Current.CancellationToken);
            Assert.False(secondStarted.Task.IsCompleted);

            releasePageTwo.TrySetResult();
            var request = await processor.Executed.Task.WaitAsync(TestContext.Current.CancellationToken);
            await secondStarted.Task.WaitAsync(TestContext.Current.CancellationToken);
            Assert.Equal(3, request.Items.Count);
            Assert.Equal(["one", "two", "three"], request.Items.Select(item => item.DisplayName));
            Assert.All(request.Items, item => Assert.Equal("series", item.CollectionTitle));
            Assert.Equal(1, metadataRequests);
            Assert.Equal(2, archiveRequests);
        }
        finally
        {
            releasePageTwo.TrySetResult();
            await owner.StopAsync(TestContext.Current.CancellationToken);
        }
    }

    [Theory]
    [InlineData(43, 99)]
    [InlineData(42, 100)]
    public async Task DownloadAllRejectsSeriesMetadataForAnotherIdentity(long mid, long id)
    {
        var processor = new RecordingBatchProcessor();
        var submitter = new CapturingSubmitter();
        var archiveRequests = 0;
        var client = new TestBilibiliApiClient
        {
            GetStringAsyncHandler = (request, _) =>
            {
                if (request.RequestAddress.Contains("/x/series/series?", StringComparison.Ordinal))
                {
                    return Task.FromResult($$"""{ "code": 0, "data": { "meta": { "mid": {{mid}}, "series_id": {{id}}, "name": "series", "total": 3 } } }""");
                }

                archiveRequests++;
                return Task.FromResult("""{ "code": 0, "data": { "aids": [], "archives": [] } }""");
            }
        };
        var coordinator = new SeasonsSeriesCoordinator(new ThrowingDownloadCoordinator(), client,
            new RecordingDownloadFactory(), processor, submitter);
        await coordinator.AddAllToDownloadAsync(42, 99, SeasonsSeriesKind.Series, 2, "series", TestContext.Current.CancellationToken);

        await Assert.ThrowsAsync<InvalidOperationException>(() => submitter.Execute!(
            new Progress<ContentDownloadBatchProgress>(), TestContext.Current.CancellationToken));
        Assert.Equal(0, archiveRequests);
        Assert.False(processor.Executed.Task.IsCompleted);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task PreCanceledPageRequestDoesNotStartUserSpaceApiWork(int kindValue)
    {
        var coordinator = new SeasonsSeriesCoordinator(
            new ThrowingDownloadCoordinator(),
            new TestBilibiliApiClient());
        var kind = (SeasonsSeriesKind)kindValue;
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => coordinator.LoadPageAsync(42, 24, kind, 1, 30, cancellation.Token));
    }

    [Fact]
    public async Task EmptySeriesArchivesStayEmptyWithoutPublicationFallback()
    {
        var requests = new List<string>();
        var coordinator = CreateSeriesCoordinator(requests, detailResponse: """
            { "code": 0, "data": { "aids": [], "archives": [] } }
            """);

        var page = await coordinator.LoadPageAsync(
            42,
            99,
            SeasonsSeriesKind.Series,
            1,
            30,
            TestContext.Current.CancellationToken);

        Assert.Empty(page.Archives);
        Assert.Equal("fixture series", page.Title);
        Assert.Equal(1, page.TotalCount);
        Assert.Collection(
            requests,
            request => Assert.Contains("/x/series/series?series_id=99", request, StringComparison.Ordinal),
            request => Assert.Contains("/x/series/archives?mid=42&series_id=99", request, StringComparison.Ordinal));
        Assert.DoesNotContain(requests, request => request.Contains("/x/space/wbi/arc/search", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SeriesApiFailurePropagatesWithoutPublicationFallback()
    {
        var requests = new List<string>();
        var coordinator = CreateSeriesCoordinator(requests, detailResponse: """
            { "code": -404, "message": "series not found", "data": null }
            """);

        var exception = await Assert.ThrowsAsync<BilibiliApiResponseException>(() => coordinator.LoadPageAsync(
            42,
            99,
            SeasonsSeriesKind.Series,
            1,
            30,
            TestContext.Current.CancellationToken));

        Assert.Equal("GetSeriesDetailAsync", exception.Operation);
        Assert.Equal(-404, exception.Code);
        Assert.DoesNotContain(requests, request => request.Contains("/x/space/wbi/arc/search", StringComparison.Ordinal));
    }

    private static SeasonsSeriesCoordinator CreateSeriesCoordinator(
        List<string> requests,
        string detailResponse)
    {
        var client = new TestBilibiliApiClient
        {
            GetStringAsyncHandler = (request, _) =>
            {
                requests.Add(request.RequestAddress);
                if (request.RequestAddress.Contains("/x/series/series?", StringComparison.Ordinal))
                {
                    return Task.FromResult("""
                        {
                          "code": 0,
                          "data": {
                            "meta": {
                              "mid": 42,
                              "series_id": 99,
                              "name": "fixture series",
                              "total": 1
                            }
                          }
                        }
                        """);
                }

                if (request.RequestAddress.Contains("/x/series/archives?", StringComparison.Ordinal))
                {
                    return Task.FromResult(detailResponse);
                }

                return Task.FromException<string>(new InvalidOperationException(
                    $"Unexpected Bilibili request: {request.RequestAddress}"));
            }
        };

        return new SeasonsSeriesCoordinator(new ThrowingDownloadCoordinator(), client);
    }

    private sealed class ThrowingDownloadCoordinator : IContentDownloadCoordinator
    {
        public Task<ContentDownloadBatchResult?> AddAsync(
            IReadOnlyList<ContentDownloadItem> items,
            bool onlySelected,
            CancellationToken cancellationToken,
            IProgress<ContentDownloadBatchProgress>? progress = null)
        {
            throw new InvalidOperationException("Page loading must not submit a download batch.");
        }
    }

    private sealed class CapturingSubmitter : IDownloadBatchSubmitter
    {
        public Func<IProgress<ContentDownloadBatchProgress>, CancellationToken, Task<ContentDownloadBatchResult?>>? Execute { get; private set; }

        public Task SubmitAsync(string title,
            Func<IProgress<ContentDownloadBatchProgress>, CancellationToken, Task<ContentDownloadBatchResult?>> execute,
            CancellationToken cancellationToken)
        {
            Execute = execute;
            return Task.CompletedTask;
        }
    }

    private sealed class InlineDispatcher : IUiDispatcher
    {
        public Task InvokeAsync(Action action) { action(); return Task.CompletedTask; }
    }

    private sealed class Notifications : IUserNotificationService
    {
        public event EventHandler<UserNotificationEventArgs>? NotificationRaised;
        public void Show(string message) => NotificationRaised?.Invoke(this, new UserNotificationEventArgs(message));
    }

    private sealed class RecordingBatchProcessor : IContentDownloadBatchProcessor
    {
        public TaskCompletionSource<ContentDownloadBatchRequest> Executed { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<ContentDownloadBatchRequest?> SelectBatchAsync(
            IReadOnlyList<ContentDownloadItem> selectedItems, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<ContentDownloadBatchResult?> ExecuteBatchAsync(ContentDownloadBatchRequest request,
            IProgress<ContentDownloadBatchProgress>? progress, CancellationToken cancellationToken)
        {
            Executed.TrySetResult(request);
            return Task.FromResult<ContentDownloadBatchResult?>(new ContentDownloadBatchResult(request.Items.Count, 0));
        }
    }

    private sealed class RecordingDownloadFactory : IAddToDownloadServiceFactory
    {
        public IAddToDownloadSession Create(PlayStreamType streamType) => new RecordingSession();
    }

    private sealed class RecordingSession : IAddToDownloadSession
    {
        public Task<DownloadSelectionResult> SelectDownloadAsync(VideoPage? subtitlePage = null,
            CancellationToken cancellationToken = default) => Task.FromResult(DownloadSelectionResult.Accepted(
                new DownloadAddSelection("test", DownloadContentSelection.None with { Video = true })));

        public Task<PreparedDownload> PrepareAsync(VideoInfoView videoInfoView, IList<VideoSection> videoSections,
            DownloadContentSelection requestedContent, bool isAll, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<PreparedDownload?> PrepareAsync(BilibiliMediaInput input, IInfoService videoInfoService,
            DownloadContentSelection requestedContent, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<DownloadAddResult> AddToDownloadBatch(DownloadAddSelection selection,
            IReadOnlyList<FinalizedDownload> finalizedDownloads, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
