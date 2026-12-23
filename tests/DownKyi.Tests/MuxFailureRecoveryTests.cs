using DownKyi.Application.Downloads;
using DownKyi.Application.Media;
using DownKyi.Application.Settings;
using DownKyi.Application.Time;
using DownKyi.Core.BiliApi.VideoStream;
using DownKyi.Core.BiliApi.VideoStream.Models;
using DownKyi.Core.Utils;
using DownKyi.Domain.Downloads;
using DownKyi.Domain.Results;
using DownKyi.Infrastructure.Time;
using DownKyi.Models;
using DownKyi.Services.Download;
using DownKyi.ViewModels.DownloadManager;

namespace DownKyi.Tests;

public sealed class MuxFailureRecoveryTests
{
    [Fact]
    public async Task PublishedMediaRestoresHistorySizeWithoutMuxingAgain()
    {
        var token = TestContext.Current.CancellationToken;
        var test = await MuxTestContext.CreateAsync().ConfigureAwait(true);
        await using var testLifetime = test.ConfigureAwait(true);
        var published = test.Execution.Input.OutputBasePath + ".mp4";
        await File.WriteAllBytesAsync(published, [1, 2, 3], token).ConfigureAwait(true);
        Assert.True(test.Execution.RestorePublishedArtifact("media", published, token).IsSuccess);
        var stage = test.CreateStage(FfmpegOperationResult.Failure(
            "Unexpected mux operation.", FfmpegOperationFailureKind.ProcessFailure));

        var result = await stage.ExecuteAsync(test.Execution, token).ConfigureAwait(true);

        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Null(test.Muxer?.MergeEmbeddedAudioMode);
        Assert.Null(test.Muxer?.ConcatEmbeddedAudioMode);
        var task = await test.GetTaskAsync().ConfigureAwait(true);
        Assert.Equal(Format.FormatFileSize(3), task.Output.FileSizeText);
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 1)]
    [InlineData(false, 3)]
    [InlineData(true, 3)]
    public async Task DurlMuxPassesFinalizedAudioIntentToFfmpeg(
        bool needsAudio,
        int segmentCount)
    {
        var requestedContent = DownloadContentSelection.None with
        {
            Audio = needsAudio,
            Video = true,
            MediaKind = DownloadMediaKind.Durl
        };
        var test = await MuxTestContext.CreateAsync(requestedContent).ConfigureAwait(true);
        await using var testLifetime = test.ConfigureAwait(true);
        await test.AddDurlSourcesAsync(segmentCount).ConfigureAwait(true);
        var stage = test.CreateStage(new FfmpegOperationResult(
            succeeded: true,
            outputPath: test.Execution.WorkingBasePath + ".mp4",
            failureReason: null));

        var result = await stage.ExecuteAsync(
            test.Execution,
            TestContext.Current.CancellationToken).ConfigureAwait(true);

        Assert.True(result.IsSuccess);
        if (segmentCount == 1)
        {
            Assert.Equal(
                GetExpectedEmbeddedAudioMode(needsAudio),
                test.Muxer?.MergeEmbeddedAudioMode);
            Assert.Null(test.Muxer?.ConcatEmbeddedAudioMode);
        }
        else
        {
            Assert.Equal(
                GetExpectedEmbeddedAudioMode(needsAudio),
                test.Muxer?.ConcatEmbeddedAudioMode);
            Assert.Null(test.Muxer?.MergeEmbeddedAudioMode);
            Assert.NotNull(test.Muxer?.ConcatSegments);
            Assert.Equal(segmentCount, test.Muxer.ConcatSegments.Count);
            Assert.All(test.Muxer.ConcatSegments, segment =>
                Assert.Equal(TimeSpan.FromSeconds(5), segment.ExpectedDuration));
        }
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(1, true)]
    [InlineData(3, true)]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(3, false)]
    public async Task CoverEmbeddingSettingIsRespectedByEveryVideoMuxPath(
        int durlSegmentCount,
        bool embedCover)
    {
        var mediaKind = durlSegmentCount == 0
            ? DownloadMediaKind.Dash
            : DownloadMediaKind.Durl;
        var requestedContent = DownloadContentSelection.None with
        {
            Audio = true,
            Video = true,
            Cover = true,
            MediaKind = mediaKind
        };
        var test = await MuxTestContext.CreateAsync(
            requestedContent,
            embedCover: embedCover).ConfigureAwait(true);
        await using var testLifetime = test.ConfigureAwait(true);
        if (durlSegmentCount > 0)
        {
            await test.AddDurlSourcesAsync(durlSegmentCount).ConfigureAwait(true);
        }

        var cover = test.Execution.WorkingBasePath + ".jpg";
        await File.WriteAllBytesAsync(
            cover,
            [1, 2, 3],
            TestContext.Current.CancellationToken).ConfigureAwait(true);
        test.Execution.CoverFile = cover;
        var muxStage = test.CreateStage(new FfmpegOperationResult(
            succeeded: true,
            outputPath: test.Execution.WorkingBasePath + ".mp4",
            failureReason: null));

        var result = await muxStage.ExecuteAsync(
            test.Execution,
            TestContext.Current.CancellationToken).ConfigureAwait(true);

        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal(
            embedCover ? cover : null,
            durlSegmentCount > 1
                ? test.Muxer?.ConcatCover
                : test.Muxer?.MergeCover);
        Assert.True(test.Execution.NeedsCover);
        Assert.True(File.Exists(cover));
    }

    [Fact]
    public async Task RequestedCoverFallsBackWhenPreferredEpisodeCoverIsUnavailable()
    {
        var requestedContent = DownloadContentSelection.None with
        {
            Audio = true,
            Video = true,
            Cover = true,
            MediaKind = DownloadMediaKind.Dash
        };
        var test = await MuxTestContext.CreateAsync(
            requestedContent,
            PlayStreamType.Bangumi).ConfigureAwait(true);
        await using var testLifetime = test.ConfigureAwait(true);
        test.Execution.PageCoverFile = test.Execution.WorkingBasePath + ".missing.jpg";
        var fallbackCover = test.Execution.WorkingBasePath + ".Cover.jpg";
        await File.WriteAllBytesAsync(
            fallbackCover,
            [1, 2, 3],
            TestContext.Current.CancellationToken).ConfigureAwait(true);
        test.Execution.CoverFile = fallbackCover;
        var muxStage = test.CreateStage(new FfmpegOperationResult(
            succeeded: true,
            outputPath: test.Execution.WorkingBasePath + ".mp4",
            failureReason: null));

        var result = await muxStage.ExecuteAsync(
            test.Execution,
            TestContext.Current.CancellationToken).ConfigureAwait(true);

        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal(fallbackCover, test.Muxer?.MergeCover);
    }

    [Fact]
    public async Task CoverConversionFailureHasDedicatedErrorAndPreservesSources()
    {
        var requestedContent = DownloadContentSelection.None with
        {
            Audio = true,
            Video = true,
            Cover = true,
            MediaKind = DownloadMediaKind.Dash
        };
        var test = await MuxTestContext.CreateAsync(requestedContent).ConfigureAwait(true);
        await using var testLifetime = test.ConfigureAwait(true);
        var cover = test.Execution.WorkingBasePath + ".jpg";
        await File.WriteAllBytesAsync(
            cover,
            [1, 2, 3],
            TestContext.Current.CancellationToken).ConfigureAwait(true);
        test.Execution.CoverFile = cover;
        var stage = test.CreateStage(FfmpegOperationResult.Failure(
            "The cover could not be converted.",
            FfmpegOperationFailureKind.InputInvalid,
            FfmpegOperationFailureStage.Cover));
        var result = await stage.ExecuteAsync(
            test.Execution,
            TestContext.Current.CancellationToken).ConfigureAwait(true);

        Assert.False(result.IsSuccess);
        Assert.Equal("download.cover.convert", result.Error?.Code);
        Assert.Null(test.Execution.OutputMedia);
        Assert.True(File.Exists(test.AudioFile));
        Assert.True(File.Exists(test.VideoFile));
        var task = await test.GetTaskAsync().ConfigureAwait(true);
        Assert.Contains(test.AudioKey, task.Transfer.CompletedFileKeys);
        Assert.Contains(test.VideoKey, task.Transfer.CompletedFileKeys);
        Assert.Equal("resume-identity", task.Transfer.BackendIdentity);
    }

    [Theory]
    [InlineData(FfmpegOperationFailureKind.ProcessFailure)]
    [InlineData(FfmpegOperationFailureKind.OutputInvalid)]
    [InlineData(FfmpegOperationFailureKind.OutputIoFailure)]
    [InlineData(FfmpegOperationFailureKind.DestinationAccessDenied)]
    public async Task UnconfirmedCoverFailureRemainsRetryableAndDistinctFromMuxFailure(
        FfmpegOperationFailureKind failureKind)
    {
        var test = await MuxTestContext.CreateAsync().ConfigureAwait(true);
        await using var testLifetime = test.ConfigureAwait(true);
        var stage = test.CreateStage(FfmpegOperationResult.Failure(
            "The cover output could not be written.",
            failureKind,
            FfmpegOperationFailureStage.Cover));

        var result = await stage.ExecuteAsync(
            test.Execution,
            TestContext.Current.CancellationToken).ConfigureAwait(true);

        Assert.False(result.IsSuccess);
        Assert.Equal("download.cover.process", result.Error?.Code);
        Assert.Contains($"The cover output could not be written. ffmpegStage=Cover; ffmpegFailure={failureKind}",
            result.Error!.Message, StringComparison.Ordinal);
        var failure = DownloadActivityPresenter.CreateFailure(result.Error);
        Assert.True(failure.IsTransient);
        Assert.True(File.Exists(test.AudioFile));
        Assert.True(File.Exists(test.VideoFile));
    }

    private static FfmpegEmbeddedAudioMode GetExpectedEmbeddedAudioMode(bool needsAudio) =>
        needsAudio
            ? FfmpegEmbeddedAudioMode.Required
            : FfmpegEmbeddedAudioMode.Excluded;

    [Theory]
    [InlineData(FfmpegOperationFailureStage.Cover)]
    [InlineData(FfmpegOperationFailureStage.Media)]
    public async Task LoaderCompatibilityFailureUsesSpecificGuidanceAndPreservesSources(FfmpegOperationFailureStage failureStage)
    {
        var test = await MuxTestContext.CreateAsync().ConfigureAwait(true);
        await using var lifetime = test.ConfigureAwait(true);
        var stage = test.CreateStage(FfmpegOperationResult.Failure(
            "ffmpeg: symbol lookup error: undefined symbol: vaMapBuffer2",
            FfmpegOperationFailureKind.ProcessFailure, failureStage) with
        { CompatibilityKind = FfmpegRuntimeCompatibilityKind.Libva });

        var result = await stage.ExecuteAsync(test.Execution, TestContext.Current.CancellationToken).ConfigureAwait(true);

        Assert.False(result.IsSuccess);
        Assert.Equal("download.ffmpeg.compatibility", result.Error?.Code);
        Assert.Contains("libva", result.Error!.UserDetail, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(test.AudioFile));
        Assert.True(File.Exists(test.VideoFile));
        Assert.True(DownloadActivityPresenter.CreateFailure(result.Error).IsTransient);
    }

    [Fact]
    public async Task FailedProbePassesSegmentAndNativeCodeToTaskDetailsWithoutDiscardingInputs()
    {
        var test = await MuxTestContext.CreateAsync(DownloadContentSelection.None with { Video = true, MediaKind = DownloadMediaKind.Durl })
            .ConfigureAwait(true);
        await using var lifetime = test.ConfigureAwait(true);
        await test.AddDurlSourcesAsync(2).ConfigureAwait(true);
        var stage = test.CreateStage(FfmpegOperationResult.Failure("Probe failed", FfmpegOperationFailureKind.ProcessFailure)
            with
        { ProbeError = new(2, -2, "No such file or directory") });
        var result = await stage.ExecuteAsync(test.Execution, TestContext.Current.CancellationToken).ConfigureAwait(true);
        var details = DownloadActivityPresenter.FormatFailureDetails(DownloadActivityPresenter.CreateFailure(result.Error));
        Assert.Contains("segment 2: No such file or directory (-2)", details, StringComparison.Ordinal);
        Assert.All(test.Execution.DurlDownloads, segment => Assert.True(File.Exists(segment.FilePath)));
    }

    [Theory]
    [InlineData(FfmpegOperationFailureKind.ProcessFailure)]
    [InlineData(FfmpegOperationFailureKind.OutputIoFailure)]
    [InlineData(FfmpegOperationFailureKind.DestinationAccessDenied)]
    [InlineData(FfmpegOperationFailureKind.EncoderUnavailable)]
    public async Task InfrastructureFailurePreservesCompletedSourcesAndResumeIdentity(FfmpegOperationFailureKind failureKind)
    {
        var test = await MuxTestContext.CreateAsync().ConfigureAwait(true);
        await using var testLifetime = test.ConfigureAwait(true);
        var stage = test.CreateStage(FfmpegOperationResult.Failure(
            "ffmpeg failed", failureKind));

        var result = await stage.ExecuteAsync(
            test.Execution,
            TestContext.Current.CancellationToken).ConfigureAwait(true);

        Assert.False(result.IsSuccess);
        Assert.Equal("download.mux.dash", result.Error?.Code);
        Assert.Contains($"ffmpeg failed ffmpegStage=Media; ffmpegFailure={failureKind}",
            result.Error!.Message, StringComparison.Ordinal);
        Assert.True(File.Exists(test.AudioFile));
        Assert.True(File.Exists(test.VideoFile));
        var task = await test.GetTaskAsync().ConfigureAwait(true);
        Assert.Contains(test.AudioKey, task.Transfer.CompletedFileKeys);
        Assert.Contains(test.VideoKey, task.Transfer.CompletedFileKeys);
        Assert.Equal("resume-identity", task.Transfer.BackendIdentity);
    }

    private sealed class MuxTestContext : IAsyncDisposable
    {
        private readonly string _directory;
        private readonly TestSettingsStore _settings;
        private readonly DownloadTaskApplicationService _tasks;
        private readonly DownloadTaskProjectionStore _projectionStore;
        private readonly DownloadTaskStateWriter _stateWriter;

        private MuxTestContext(
            string directory,
            TestSettingsStore settings,
            DownloadTaskApplicationService tasks,
            DownloadTaskProjectionStore projectionStore,
            DownloadTaskStateWriter stateWriter,
            DownloadExecutionContext execution,
            string audioFile,
            string videoFile,
            string audioKey,
            string videoKey)
        {
            _directory = directory;
            _settings = settings;
            _tasks = tasks;
            _projectionStore = projectionStore;
            _stateWriter = stateWriter;
            Execution = execution;
            AudioFile = audioFile;
            VideoFile = videoFile;
            AudioKey = audioKey;
            VideoKey = videoKey;
        }

        public DownloadExecutionContext Execution { get; }

        public string AudioFile { get; }

        public string VideoFile { get; }

        public string AudioKey { get; }

        public string VideoKey { get; }

        public StubMuxer? Muxer { get; private set; }

        public static async Task<MuxTestContext> CreateAsync(
            DownloadContentSelection? requestedContent = null,
            PlayStreamType streamType = PlayStreamType.Video,
            bool embedCover = true)
        {
            var directory = Path.Combine(
                Path.GetTempPath(),
                $"downkyi-mux-recovery-{Guid.NewGuid():N}");
            Directory.CreateDirectory(directory);
            var settings = new TestSettingsStore();
            settings.Store.Update(value => value with
            {
                Video = value.Video with { EmbedCover = embedCover }
            });
            var store = new SingleTaskStore();
            var clock = new SystemClock();
            var historyService = DownloadHistoryService.CreateForSharedStore(store);
            var tasks = new DownloadTaskApplicationService(store, historyService, clock);
            var projectionStore = new DownloadTaskProjectionStore(
                tasks,
                historyService,
                clock);
            var stateWriter = new DownloadTaskStateWriter(tasks);
            var taskId = new DownloadTaskId("mux-recovery");
            var downloadBase = new DownloadBase
            {
                Id = taskId.Value,
                FilePath = Path.Combine(directory, "output"),
                NeedDownloadContent = requestedContent ?? DownloadContentSelection.All with
                {
                    MediaKind = DownloadMediaKind.Dash
                }
            };
            var downloading = new DownloadingItem
            {
                DownloadBase = downloadBase,
                Downloading = new Downloading
                {
                    Id = taskId.Value,
                    DownloadBase = downloadBase,
                    DownloadStatus = DownloadStatus.WaitForDownload,
                    PlayStreamType = streamType
                }
            };
            await projectionStore.AddDownloadingAsync(
                downloading,
                TestContext.Current.CancellationToken).ConfigureAwait(true);
            await stateWriter.StartAsync(taskId, TestContext.Current.CancellationToken)
                .ConfigureAwait(true);

            const string audioKey = "audio-key";
            const string videoKey = "video-key";
            var audioFile = Path.Combine(directory, "audio.m4s");
            var videoFile = Path.Combine(directory, "video.m4s");
            foreach (var path in new[]
                     {
                         audioFile,
                         $"{audioFile}.download",
                         videoFile
                     })
            {
                await File.WriteAllBytesAsync(
                    path,
                    [1, 2, 3],
                    TestContext.Current.CancellationToken).ConfigureAwait(true);
            }

            await stateWriter.RecordTransferFileAsync(
                taskId,
                audioKey,
                Path.GetFileName(audioFile),
                TestContext.Current.CancellationToken).ConfigureAwait(true);
            await stateWriter.CompleteTransferFileAsync(
                taskId,
                audioKey,
                TestContext.Current.CancellationToken).ConfigureAwait(true);
            await stateWriter.RecordTransferFileAsync(
                taskId,
                videoKey,
                Path.GetFileName(videoFile),
                TestContext.Current.CancellationToken).ConfigureAwait(true);
            await stateWriter.CompleteTransferFileAsync(
                taskId,
                videoKey,
                TestContext.Current.CancellationToken).ConfigureAwait(true);
            await stateWriter.SetBackendIdentityAsync(
                taskId,
                "resume-identity",
                TestContext.Current.CancellationToken).ConfigureAwait(true);

            var execution = new DownloadExecutionContextFactory(
                projectionStore,
                settings.Store).Create(taskId);
            execution.StagingDirectory = directory;
            execution.MediaKind = DownloadMediaKind.Dash;
            execution.AudioFile = audioFile;
            execution.AudioTransferKey = audioKey;
            execution.VideoFile = videoFile;
            execution.VideoTransferKey = videoKey;
            return new MuxTestContext(
                directory,
                settings,
                tasks,
                projectionStore,
                stateWriter,
                execution,
                audioFile,
                videoFile,
                audioKey,
                videoKey);
        }

        public MuxStage CreateStage(FfmpegOperationResult result)
        {
            Muxer = new StubMuxer(result);
            return new MuxStage(
                new DownloadActivityPresenter(_projectionStore, _stateWriter),
                Muxer,
                _stateWriter);
        }

        public async Task<DurlTestSource[]> AddDurlSourcesAsync(int count = 3)
        {
            var sources = Enumerable.Range(1, count)
                .Select(order => new DurlTestSource(
                    order,
                    $"durl-{order}-key",
                    Path.Combine(_directory, $"durl-{order}.flv")))
                .ToArray();
            foreach (var source in sources)
            {
                await File.WriteAllBytesAsync(
                    source.FilePath,
                    [1, 2, 3],
                    TestContext.Current.CancellationToken).ConfigureAwait(true);
                await _stateWriter.RecordTransferFileAsync(
                    Execution.TaskId,
                    source.TransferKey,
                    Path.GetFileName(source.FilePath),
                    TestContext.Current.CancellationToken).ConfigureAwait(true);
                await _stateWriter.CompleteTransferFileAsync(
                    Execution.TaskId,
                    source.TransferKey,
                    TestContext.Current.CancellationToken).ConfigureAwait(true);
            }

            Execution.MediaKind = DownloadMediaKind.Durl;
            Execution.DurlDownloads = sources
                .Select(source => new DurlDownloadResult(
                    new PlayUrlDurl
                    {
                        Order = source.Order,
                        Length = 5_000
                    },
                    source.FilePath,
                    source.TransferKey))
                .ToArray();
            return sources;
        }

        public async Task<DownloadTask> GetTaskAsync()
        {
            return await _tasks.FindAsync(
                       Execution.TaskId,
                       TestContext.Current.CancellationToken).ConfigureAwait(true)
                   ?? throw new InvalidOperationException("Test task disappeared.");
        }

        public ValueTask DisposeAsync()
        {
            _projectionStore.Dispose();
            _tasks.Dispose();
            _settings.Dispose();
            Directory.Delete(_directory, recursive: true);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class StubMuxer(FfmpegOperationResult result) : IFfmpegMediaMuxer
    {
        public FfmpegEmbeddedAudioMode? ConcatEmbeddedAudioMode { get; private set; }

        public FfmpegEmbeddedAudioMode? MergeEmbeddedAudioMode { get; private set; }

        public string? ConcatCover { get; private set; }

        public string? MergeCover { get; private set; }

        public IReadOnlyList<FfmpegConcatSegment>? ConcatSegments { get; private set; }

        public Task<FfmpegOperationResult> ConcatDurlVideosAsync(
            VideoApplicationSettings videoSettings,
            IReadOnlyList<FfmpegConcatSegment> segments,
            string outputVideo,
            bool overwriteDestination,
            Action<string>? action = null,
            FfmpegEmbeddedAudioMode embeddedAudioMode = FfmpegEmbeddedAudioMode.Optional,
            string? cover = null,
            CancellationToken cancellationToken = default)
        {
            ConcatEmbeddedAudioMode = embeddedAudioMode;
            ConcatCover = cover;
            ConcatSegments = segments;
            return Task.FromResult(result);
        }

        public Task<FfmpegOperationResult> MergeMediaAsync(
            string? audio,
            string? video,
            string destination,
            bool overwriteDestination,
            FfmpegEmbeddedAudioMode embeddedAudioMode = FfmpegEmbeddedAudioMode.Optional,
            string? cover = null,
            CancellationToken cancellationToken = default)
        {
            MergeEmbeddedAudioMode = embeddedAudioMode;
            MergeCover = cover;
            return Task.FromResult(result);
        }
    }

    private sealed record DurlTestSource(int Order, string TransferKey, string FilePath);

    private sealed class SingleTaskStore :
        IDownloadTaskStore,
        IDownloadHistoryStore,
        IDownloadCompletionStore
    {
        private DownloadTask? _task;

        public Task InitializeAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<OperationResult> AddAsync(
            DownloadTask task,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _task = task;
            return Task.FromResult(OperationResult.Success());
        }

        public Task<OperationResult> AddHistoryAsync(
            DownloadHistoryRecord history,
            CancellationToken cancellationToken) =>
            Task.FromResult(OperationResult.Success());

        public Task<OperationResult> UpdateAsync(
            DownloadTask task,
            long expectedVersion,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_task?.Version != expectedVersion)
            {
                return Task.FromResult(OperationResult.Failure(
                    new OperationError(
                        "test.version",
                        "Unexpected task version.",
                        OperationErrorKind.Conflict)));
            }

            _task = task;
            return Task.FromResult(OperationResult.Success());
        }

        public Task<IReadOnlyList<DownloadStagingCleanup>> GetPendingStagingCleanupAsync(
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<DownloadStagingCleanup>>([]);

        public Task<OperationResult> CompleteStagingCleanupAsync(
            DownloadStagingCleanup cleanup,
            CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<OperationResult> CompleteAsync(
            DownloadTask task,
            DownloadHistoryRecord history,
            long expectedVersion,
            CancellationToken cancellationToken)
        {
            _task = null;
            return Task.FromResult(OperationResult.Success());
        }

        public Task<DownloadTask?> FindAsync(
            DownloadTaskId taskId,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(_task?.Id == taskId ? _task : null);
        }

        public Task<IReadOnlyList<DownloadTask>> GetUnfinishedAsync(
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<DownloadTask>>(_task == null ? [] : [_task]);

        public Task<bool> IsOutputPathReservedAsync(
            string basePath,
            bool ignoreCase,
            CancellationToken cancellationToken) => Task.FromResult(false);

        public Task<IReadOnlyList<string>> GetActiveOutputReservationKeysAsync(
            bool ignoreCase,
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<string>>([]);

        public Task<DownloadHistoryPage> GetHistoryPageAsync(
            DownloadHistoryCursor? cursor,
            int pageSize,
            CancellationToken cancellationToken,
            DownloadFinishedSort sort = DownloadFinishedSort.DownloadDesc) =>
            Task.FromResult(new DownloadHistoryPage([], null));

        public Task<OperationResult> DeleteAsync(
            DownloadTaskId taskId,
            CancellationToken cancellationToken) =>
            Task.FromResult(OperationResult.Success());

        public Task<OperationResult> DeleteHistoryAsync(
            DownloadTaskId taskId,
            CancellationToken cancellationToken) =>
            Task.FromResult(OperationResult.Success());

        public Task<OperationResult> ClearHistoryAsync(CancellationToken cancellationToken) =>
            Task.FromResult(OperationResult.Success());

        public Task<IReadOnlyList<QuarantinedDownloadRecord>> GetQuarantinedRecordsAsync(
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<QuarantinedDownloadRecord>>([]);
    }
}
