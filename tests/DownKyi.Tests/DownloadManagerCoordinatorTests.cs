using System.Collections.Concurrent;
using System.Collections.Specialized;
using System.Net;
using System.Security.Cryptography;
using Bilibili.Community.Service.Dm.V1;
using DownKyi.Application.Desktop;
using DownKyi.Application.Downloads;
using DownKyi.Application.Lifetime;
using DownKyi.Application.Media;
using DownKyi.Application.Settings;
using DownKyi.Core.BiliApi.VideoStream;
using DownKyi.Core.BiliApi.VideoStream.Models;
using DownKyi.Domain.Downloads;
using DownKyi.Infrastructure.Downloads;
using DownKyi.Infrastructure.Time;
using DownKyi.Models;
using DownKyi.Platform;
using DownKyi.Services.Download;
using DownKyi.TestInfrastructure;
using DownKyi.ViewModels.DownloadManager;
using Google.Protobuf;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json;
using ImmediateUiDispatcher = DownKyi.Tests.DownloadPipelineTestSupport.ImmediateUiDispatcher;

namespace DownKyi.Tests;

public sealed class DownloadManagerCoordinatorTests
{
    [Fact]
    public async Task ClosingTheStoreCannotTurnACommittedClearIntoADisposalFailure()
    {
        var token = TestContext.Current.CancellationToken;
        var dispatcher = new BlockingUiDispatcher();
        using var manager = new CoordinatorContext(uiDispatcher: dispatcher);
        var clear = manager.Coordinator.ClearDownloadedAsync(token);
        try
        {
            await dispatcher.Invoked.WaitAsync(TimeSpan.FromSeconds(10), token);
            await manager.Storage.DisposeAsync().ConfigureAwait(true);
        }
        finally
        {
            dispatcher.Release();
        }

        await clear.WaitAsync(TimeSpan.FromSeconds(10), token);
        Assert.Empty(manager.State.Downloaded);
    }

    [Fact]
    public async Task ClearAfterDurableCompletionCannotResurrectAHistoryItemWaitingForTheUi()
    {
        var token = TestContext.Current.CancellationToken;
        using var manager = new CoordinatorContext(useStaging: true);
        using var settings = new TestSettingsStore();
        var (item, context, staged) = await PrepareInteractivePackageAsync(manager, settings, token);
        manager.State.AddDownloading(item);
        context.ValidatedOutput = DownloadActionExecutionSummary.InteractivePackage(staged, alreadyPublished: false);
        var files = new DownloadTaskFileService(NullLogger<DownloadTaskFileService>.Instance,
            manager.Staging, manager.StateWriter, DownloadHistoryService.CreateForSharedStore(manager.Store));
        var ui = new BlockingUiDispatcher();
        var stage = new FinalizeStage(manager.Storage, manager.StateWriter,
            new DownloadCompletionProjector(manager.State, manager.Storage, ui),
            files, TimeProvider.System, NullLogger<FinalizeStage>.Instance);
        var finish = stage.ExecuteAsync(context, token);
        Task clear;
        try
        {
            await ui.Invoked.WaitAsync(TimeSpan.FromSeconds(10), token);
            Assert.Single((await manager.Store.GetHistoryPageAsync(null, 10, token)).Items);
            clear = manager.Coordinator.ClearDownloadedAsync(token);
        }
        finally
        {
            ui.Release();
        }
        Assert.True((await finish.WaitAsync(TimeSpan.FromSeconds(10), token)).IsSuccess);
        await clear.WaitAsync(TimeSpan.FromSeconds(10), token);
        Assert.Empty((await manager.Store.GetHistoryPageAsync(null, 10, token)).Items);
        Assert.Empty(manager.State.Downloading);
        Assert.Empty(manager.State.Downloaded);
    }

    [Theory]
    [InlineData(false, false, false, false, false)]
    [InlineData(true, false, false, false, false)]
    [InlineData(false, true, false, false, false)]
    [InlineData(false, false, true, false, false)]
    [InlineData(false, false, true, true, false)]
    [InlineData(false, false, true, false, true)]
    [InlineData(false, false, false, false, false, true)]
    public async Task InteractiveTaskPublishesOnlyCompletePackage(
        bool failSecondSegment, bool panoramic, bool sidecars, bool failSidecar, bool assOnly, bool longTitle = false)
    {
        var token = TestContext.Current.CancellationToken;
        using var manager = new CoordinatorContext(useStaging: true);
        using var settings = new TestSettingsStore();
        var item = manager.CreateDownloadingItem("story", DownloadStatus.WaitForDownload);
        if (longTitle)
        {
            item.DownloadBase.FilePath = Path.Combine(manager.DirectoryPath, "story" + new string('x', 245));
        }

        item.DownloadBase.Bvid = "BV1fixture";
        item.DownloadBase.Cid = 10;
        item.DownloadBase.Avid = 1;
        item.DownloadBase.Resolution.Id = 80;
        item.DownloadBase.VideoCodecName = "H.264/AVC";
        item.DownloadBase.NeedDownloadContent = DownloadContentSelection.None with
        {
            Video = true,
            Audio = true,
            Danmaku = sidecars,
            Subtitle = sidecars,
            SelectedSubtitleTrackIds = sidecars ? [11L] : null,
            DefaultSubtitleTrackId = sidecars ? 11L : null,
            Cover = sidecars,
            DanmakuOutputFormat = sidecars
                ? assOnly ? DownloadDanmakuOutputFormat.Ass : DownloadDanmakuOutputFormat.Xml
                : null,
            MediaKind = DownloadMediaKind.Durl
        };
        item.DownloadBase.CoverUrl = "https://example.test/cover.jpg";
        var nfo = sidecars ? new DownloadNfoRequest("story metadata", "", "", [], [], [], null, "", []) : null;
        item.Downloading.PlayStreamType = PlayStreamType.InteractiveVideo;
        await manager.Storage.AddDownloadingAsync(item, nfo, token);
        var taskId = new DownloadTaskId(item.DownloadBase.Id);
        await manager.StateWriter.StartAsync(taskId, token);
        var requestedPlayback = new List<string>();
        var playerRequests = new List<int>();
        var api = CreateInteractiveClient(panoramic, failSidecar, requestedPlayback, playerRequests);
        var server = new LoopbackHttpServer(_ => new LoopbackResponse(HttpStatusCode.OK, "fresh"));
        await using var serverLifetime = server.ConfigureAwait(true);
        var backend = new BuiltinTransferBackend(TestLoginCookieStore.EmptyProvider, settings.Store,
            new DownloadDiagnosticLogger(NullLogger<DownloadDiagnosticLogger>.Instance),
            NullLogger<BuiltinTransferBackend>.Instance,
            _ => new DownloadRetryPolicyTests.StubAddressResolver(
                new DownloadAddressAccepted(server.Url, new DownloadRequestHeaders([], "test", false)), []));
        var pipeline = CreateInteractiveTestPipeline(manager, settings, api, backend, failSecondSegment);

        await pipeline.ExecuteAsync(taskId, token);

        var packages = Directory.GetDirectories(manager.DirectoryPath, longTitle ? "story* - 互动影片-*" : "story - 互动影片-*");
        if (failSecondSegment || failSidecar)
        {
            Assert.Empty(packages);
            Assert.False(Directory.Exists(Path.Combine(manager.DirectoryPath, ".downkyi")));
            var failed = await manager.GetTaskAsync(item);
            Assert.Equal(DownloadPhase.Failed, failed.Phase);
            await manager.Coordinator.ToggleAsync(item, token);
            var queued = await manager.GetTaskAsync(item);
            Assert.Equal(DownloadPhase.Queued, queued.Phase);
            Assert.NotEqual(failed.Output.StagingToken, queued.Output.StagingToken);
            await manager.StateWriter.StartAsync(taskId, token);
            await pipeline.ExecuteAsync(taskId, token);
            var retried = Assert.Single(Directory.GetDirectories(manager.DirectoryPath, "story - 互动影片-*"));
            Assert.True(File.Exists(Path.Combine(retried, "index.html")));
            Assert.True(File.Exists(Path.Combine(retried, "videos", "10.mp4")));
            Assert.True(File.Exists(Path.Combine(retried, "videos", "20.mp4")));
            if (failSidecar)
            {
                Assert.True(File.Exists(Path.Combine(retried, "videos", "10.xml")));
                Assert.True(File.Exists(Path.Combine(retried, "videos", "20.xml")));
                Assert.True(File.Exists(Path.Combine(retried, "cover.jpg")));
            }
        }
        else
        {
            Assert.Equal<int>(sidecars ? [10, 20] : [10], playerRequests);
            var package = Assert.Single(packages);
            Assert.True(File.Exists(Path.Combine(package, "index.html")));
            var playerPage = await File.ReadAllTextAsync(Path.Combine(package, "index.html"), token);
            Assert.Contains($"\"panorama\":{(panoramic ? "true" : "false")}", playerPage, StringComparison.Ordinal);
            Assert.Equal("fresh", await File.ReadAllTextAsync(Path.Combine(package, "videos", "10.mp4"), token));
            Assert.Equal("fresh", await File.ReadAllTextAsync(Path.Combine(package, "videos", "20.mp4"), token));
            if (sidecars)
            {
                Assert.Equal("cover", await File.ReadAllTextAsync(Path.Combine(package, "cover.jpg"), token));
                Assert.Contains("story metadata", await File.ReadAllTextAsync(Path.Combine(package, "video.nfo"), token),
                    StringComparison.Ordinal);
                foreach (var cid in new[] { "10", "20" })
                {
                    Assert.True(File.Exists(Path.Combine(package, "videos", cid + ".srt")));
                    Assert.Contains("subtitle " + cid, await File.ReadAllTextAsync(Path.Combine(package, "videos", cid + ".srt"), token),
                        StringComparison.Ordinal);
                    var danmakuFile = Path.Combine(package, "videos", cid + (assOnly ? ".ass" : ".xml"));
                    Assert.Contains("comment " + cid, await File.ReadAllTextAsync(danmakuFile, token),
                        StringComparison.Ordinal);
                    if (assOnly) Assert.False(File.Exists(Path.Combine(package, "videos", cid + ".xml")));
                    Assert.Contains("comment " + cid, playerPage, StringComparison.Ordinal);
                    Assert.Contains("subtitle " + cid, playerPage, StringComparison.Ordinal);
                }
                Assert.Contains("cover.jpg", playerPage, StringComparison.Ordinal);
            }
            var page = await manager.Storage.GetDownloadedPageAsync(null, 10, token);
            var historyRecord = Assert.Single(page.Items, result => result.Id == taskId);
            var packageBytes = Directory.EnumerateFiles(package, "*", SearchOption.AllDirectories)
                .Sum(path => new FileInfo(path).Length);
            Assert.Equal(DownKyi.Core.Utils.Format.FormatFileSize(packageBytes), historyRecord.FileSizeText);
            var downloaded = DownloadTaskProjectionMapper.ToDownloadedItem(historyRecord);
            Assert.Equal(DownloadArtifactOpenResult.Opened, await manager.Coordinator.OpenVideoAsync(downloaded, token));
            Assert.Equal(Path.Combine(package, "index.html"), manager.Launcher.OpenedFile);
            Assert.Equal(DownloadArtifactOpenResult.Opened, await manager.Coordinator.OpenFolderAsync(downloaded, token));
            Assert.Equal(package, manager.Launcher.OpenedFolder);
        }
        Assert.Contains(requestedPlayback, address => address.Contains("cid=10", StringComparison.Ordinal));
        Assert.Contains(requestedPlayback, address => address.Contains("cid=20", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task InteractivePauseDuringPackagePublicationResumesCompletedPackage(int interruptAtCheck)
    {
        var token = TestContext.Current.CancellationToken;
        using var manager = new CoordinatorContext(useStaging: true);
        using var settings = new TestSettingsStore();
        var (item, original, stagedPackage) = await PrepareInteractivePackageAsync(manager, settings, token);
        var id = original.TaskId;
        var html = await File.ReadAllTextAsync(Path.Combine(stagedPackage, "index.html"), token);

        using var interruption = CancellationTokenSource.CreateLinkedTokenSource(token);
        var checks = 0;
        var context = new DownloadExecutionContext(id, original.Input, (_, cancellationToken) =>
        {
            if (++checks == interruptAtCheck) interruption.Cancel();
            cancellationToken.ThrowIfCancellationRequested();
        })
        { StagingDirectory = original.StagingDirectory };
        context.ValidatedOutput = DownloadActionExecutionSummary.InteractivePackage(stagedPackage, alreadyPublished: false);
        var files = new DownloadTaskFileService(NullLogger<DownloadTaskFileService>.Instance,
            manager.Staging, manager.StateWriter, DownloadHistoryService.CreateForSharedStore(manager.Store));
        if (interruptAtCheck == 0) await interruption.CancelAsync();
        if (interruptAtCheck == 3)
        {
            Assert.True((await files.PublishAsync(context, token)).IsSuccess);
        }
        else
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                files.PublishAsync(context, interruption.Token));
        }
        var interrupted = await manager.GetTaskAsync(item);
        Assert.Equal(interruptAtCheck == 2, interrupted.Output.PublishingArtifact != null);
        Assert.Equal(interruptAtCheck != 3, Directory.Exists(stagedPackage));
        await manager.StateWriter.PauseAsync(id, token);
        await manager.StateWriter.ConfirmPausedAsync(id, token);
        await manager.StateWriter.ResumeAsync(id, token);
        await manager.StateWriter.StartAsync(id, token);

        var api = new TestBilibiliApiClient
        {
            GetStringAsyncHandler = (_, _) => throw new InvalidOperationException("A completed package must not request the graph again.")
        };
        var pipeline = CreateInteractiveTestPipeline(manager, settings, api);
        await pipeline.ExecuteAsync(id, token);

        var package = Assert.Single(Directory.GetDirectories(manager.DirectoryPath, "publication-resume - 互动影片-*"));
        Assert.Equal(html, await File.ReadAllTextAsync(Path.Combine(package, "index.html"), token));
        Assert.True(File.Exists(Path.Combine(package, "videos", "10.mp4")));
        Assert.True(File.Exists(Path.Combine(package, "videos", "20.mp4")));
        var history = await manager.Storage.GetDownloadedPageAsync(null, 10, token);
        var record = Assert.Single(history.Items, entry => entry.Id == id);
        Assert.Equal(DownKyi.Core.Utils.Format.FormatFileSize(
            Directory.EnumerateFiles(package, "*", SearchOption.AllDirectories).Sum(path => new FileInfo(path).Length)),
            record.FileSizeText);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InteractiveResumeRejectsMissingSharedSegmentEvenWithAnotherMp4(bool published)
    {
        var token = TestContext.Current.CancellationToken;
        using var manager = new CoordinatorContext(useStaging: true);
        using var settings = new TestSettingsStore();
        var (item, context, staged) = await PrepareInteractivePackageAsync(manager, settings, token);
        var id = context.TaskId;
        var destination = Path.Combine(manager.DirectoryPath, Path.GetFileName(staged));
        if (published)
        {
            var files = new DownloadTaskFileService(NullLogger<DownloadTaskFileService>.Instance,
                manager.Staging, manager.StateWriter, DownloadHistoryService.CreateForSharedStore(manager.Store));
            context.ValidatedOutput = DownloadActionExecutionSummary.InteractivePackage(staged, alreadyPublished: false);
            Assert.True((await files.PublishAsync(context, token)).IsSuccess);
        }

        await manager.StateWriter.PauseAsync(id, token);
        await manager.StateWriter.ConfirmPausedAsync(id, token);
        var videos = Path.Combine(published ? destination : staged, "videos");
        File.Move(Path.Combine(videos, "20.mp4"), Path.Combine(videos, "99.mp4"));
        await manager.StateWriter.ResumeAsync(id, token);
        await manager.StateWriter.StartAsync(id, token);

        await CreateInteractiveTestPipeline(manager, settings, new TestBilibiliApiClient()).ExecuteAsync(id, token);

        Assert.DoesNotContain((await manager.Storage.GetDownloadedPageAsync(null, 10, token)).Items, entry => entry.Id == id);
        Assert.Equal(DownloadPhase.Failed, (await manager.GetTaskAsync(item)).Phase);
        Assert.Equal(published, Directory.Exists(destination));
        if (published)
        {
            Assert.True(File.Exists(Path.Combine(videos, "10.mp4")));
            Assert.True(File.Exists(Path.Combine(videos, "99.mp4")));
        }
    }

    [Fact]
    public async Task InteractivePublicationRechecksRequiredSegmentsAfterFingerprinting()
    {
        var token = TestContext.Current.CancellationToken;
        using var manager = new CoordinatorContext(useStaging: true);
        using var settings = new TestSettingsStore();
        var (_, original, staged) = await PrepareInteractivePackageAsync(manager, settings, token);
        var files = new DownloadTaskFileService(NullLogger<DownloadTaskFileService>.Instance,
            manager.Staging, manager.StateWriter, DownloadHistoryService.CreateForSharedStore(manager.Store));
        var context = new DownloadExecutionContext(original.TaskId, original.Input, (id, cancellation) =>
        {
            original.EnsureActive(cancellation);
            if (manager.Storage.GetRequiredSnapshot(id).Output.PublishingArtifact != null)
            {
                File.Delete(Path.Combine(staged, "videos", "20.mp4"));
            }
        })
        {
            StagingDirectory = original.StagingDirectory,
            ValidatedOutput = DownloadActionExecutionSummary.InteractivePackage(staged, alreadyPublished: false)
        };

        var result = await files.PublishAsync(context, token);

        Assert.Equal("download.publish.reconcile", result.Error?.Code);
        Assert.False(Directory.Exists(Path.Combine(manager.DirectoryPath, Path.GetFileName(staged))));
        var pending = manager.Storage.GetRequiredSnapshot(original.TaskId);
        Assert.Empty(pending.Output.PublishedArtifacts);
        Assert.False((await files.ReconcilePublishingAsync(pending, token)).CanRun);
    }

    private static async Task<(DownloadingItem Item, DownloadExecutionContext Context, string Staged)> PrepareInteractivePackageAsync(
        CoordinatorContext manager, TestSettingsStore settings, CancellationToken token)
    {
        var item = manager.CreateDownloadingItem("publication-resume", DownloadStatus.WaitForDownload);
        item.DownloadBase.NeedDownloadContent = DownloadContentSelection.None with
        {
            Video = true,
            MediaKind = DownloadMediaKind.Dash
        };
        item.Downloading.PlayStreamType = PlayStreamType.InteractiveVideo;
        await manager.Storage.AddDownloadingAsync(item, token).ConfigureAwait(true);
        var id = new DownloadTaskId(item.DownloadBase.Id);
        var started = await manager.StateWriter.StartAsync(id, token).ConfigureAwait(true);
        var context = new DownloadExecutionContextFactory(manager.Storage, settings.Store, manager.Staging).Create(id);
        var name = Path.GetFileName(started.Output.BasePath) + " - 互动影片-" + started.Output.StagingToken[..8];
        var staged = Path.Combine(context.StagingDirectory!, name);
        var prepared = await InteractivePackageBuilderTests.CreateTestPackageAsync(context.StagingDirectory!, token).ConfigureAwait(true);
        Directory.Move(prepared, staged);
        return (item, context, staged);
    }

    [Fact]
    public async Task InteractivePauseAfterDashTransfersResumesWithoutResolvingPlayback()
    {
        var token = TestContext.Current.CancellationToken;
        using var manager = new CoordinatorContext(useStaging: true);
        using var settings = new TestSettingsStore();
        var item = manager.CreateDownloadingItem("resumed-story", DownloadStatus.WaitForDownload);
        item.DownloadBase.Bvid = "BV1fixture";
        item.DownloadBase.Cid = 10;
        item.DownloadBase.Avid = 1;
        item.DownloadBase.Resolution.Id = 80;
        item.DownloadBase.AudioCodec.Id = 30280;
        item.DownloadBase.VideoCodecName = "H.264/AVC";
        item.DownloadBase.NeedDownloadContent = DownloadContentSelection.None with
        {
            Video = true,
            Audio = true,
            MediaKind = DownloadMediaKind.Dash
        };
        item.Downloading.PlayStreamType = PlayStreamType.InteractiveVideo;
        await manager.Storage.AddDownloadingAsync(item, token);
        var id = new DownloadTaskId(item.DownloadBase.Id);
        var started = await manager.StateWriter.StartAsync(id, token);
        var staging = manager.Staging!.GetDirectory(id, started.Output.BasePath, started.Output.StagingToken);
        foreach (var (key, name, data) in new[]
                 {
                     ("interactive-10-80_avc", "video.m4s", "video"),
                     ("interactive-10-30280_aac", "audio.m4s", "audio")
                 })
        {
            await manager.StateWriter.ClaimTransferFileAsync(id, key, name, token);
            await File.WriteAllTextAsync(Path.Combine(staging, name), data, token);
            await manager.StateWriter.CompleteTransferFileAsync(id, key, token);
        }
        await manager.StateWriter.PauseAsync(id, token);
        await manager.StateWriter.ConfirmPausedAsync(id, token);
        await manager.StateWriter.ResumeAsync(id, token);
        await manager.StateWriter.StartAsync(id, token);

        var playbackRequests = 0;
        var api = new TestBilibiliApiClient
        {
            GetStringAsyncHandler = (request, _) =>
            {
                if (request.RequestAddress.Contains("/x/player/wbi/v2?", StringComparison.Ordinal))
                    return Task.FromResult("""{"code":0,"data":{"interaction":{"graph_version":3}}}""");
                if (request.RequestAddress.Contains("/x/stein/edgeinfo_v2?", StringComparison.Ordinal))
                    return Task.FromResult("""{"code":0,"data":{"edge_id":1,"title":"end","is_leaf":1}}""");
                playbackRequests++;
                throw new InvalidOperationException("Completed transfers must not request playback URLs.");
            }
        };
        var pipeline = CreateInteractiveTestPipeline(manager, settings, api);
        await pipeline.ExecuteAsync(id, token);

        var package = Assert.Single(Directory.GetDirectories(manager.DirectoryPath, "resumed-story - 互动影片-*"));
        Assert.Equal("video", await File.ReadAllTextAsync(Path.Combine(package, "videos", "10.mp4"), token));
        Assert.Equal(0, playbackRequests);
        var history = await manager.Storage.GetDownloadedPageAsync(null, 10, token);
        Assert.Contains(history.Items, entry => entry.Id == id);
    }

    [Fact]
    public async Task InteractiveNetworkFailureKeepsErrorTypeAndDiscardsUnpublishedAttempt()
    {
        var token = TestContext.Current.CancellationToken;
        using var manager = new CoordinatorContext(useStaging: true);
        using var settings = new TestSettingsStore();
        var item = manager.CreateDownloadingItem("offline-story", DownloadStatus.WaitForDownload);
        item.DownloadBase.Bvid = "BV1fixture";
        item.DownloadBase.Cid = 10;
        item.DownloadBase.Avid = 1;
        item.DownloadBase.NeedDownloadContent = DownloadContentSelection.None with
        {
            Video = true,
            MediaKind = DownloadMediaKind.Dash
        };
        item.Downloading.PlayStreamType = PlayStreamType.InteractiveVideo;
        await manager.Storage.AddDownloadingAsync(item, token);
        var id = new DownloadTaskId(item.DownloadBase.Id);
        var started = await manager.StateWriter.StartAsync(id, token);
        var staging = manager.Staging!.GetDirectory(id, started.Output.BasePath, started.Output.StagingToken);
        await manager.StateWriter.ClaimTransferFileAsync(id, "interactive-10-80_avc", "partial.m4s", token);
        await File.WriteAllTextAsync(Path.Combine(staging, "partial.m4s"), "partial", token);

        var api = new TestBilibiliApiClient
        {
            GetStringAsyncHandler = (_, _) => throw new HttpRequestException("injected network outage")
        };
        var keys = new TestWbiKeyProvider();
        var writer = new DownloadArtifactWriter(keys, manager.StateWriter, NullLogger<DownloadArtifactWriter>.Instance, api);
        var stage = new InteractiveDownloadStage(api, keys, [], new DownloadArtifactsStage(writer,
            new DownloadActivityPresenter(manager.Storage)));
        var execution = new DownloadExecutionContextFactory(manager.Storage, settings.Store, manager.Staging).Create(id);
        var failure = await stage.ExecuteAsync(execution, token);
        Assert.Equal(DownKyi.Domain.Results.OperationErrorKind.Network, failure.Error!.Kind);

        var pipeline = CreateInteractiveTestPipeline(manager, settings, api);
        await pipeline.ExecuteAsync(id, token);

        var failed = await manager.GetTaskAsync(item);
        Assert.Equal(DownloadPhase.Failed, failed.Phase);
        Assert.True(failed.Failure!.IsTransient);
        Assert.Equal("读取互动影片时发生网络错误。", failed.Failure.Detail);
        Assert.Empty(failed.Plan.TransferFiles);
        Assert.Empty(Directory.GetDirectories(manager.DirectoryPath, "offline-story - 互动影片-*"));
        Assert.False(Directory.Exists(staging));
        await manager.Coordinator.ToggleAsync(item, token);
        var retried = await manager.GetTaskAsync(item);
        Assert.Equal(DownloadPhase.Queued, retried.Phase);
        Assert.NotEqual(started.Output.StagingToken, retried.Output.StagingToken);
    }

    private static TestBilibiliApiClient CreateInteractiveClient(
        bool panoramic, bool failSidecar, List<string> requestedPlayback, List<int> playerRequests)
    {
        var failedSidecar = false;
        return new TestBilibiliApiClient
        {
            GetStringAsyncHandler = (request, _) =>
            {
                var address = request.RequestAddress;
                if (address.Contains("/x/player/wbi/v2?", StringComparison.Ordinal))
                {
                    var cid = address.Contains("cid=20", StringComparison.Ordinal) ? 20 : 10;
                    playerRequests.Add(cid);
                    var tracks = cid == 10
                        ? """[{"id":11,"lan":"en","lan_doc":"English","subtitle_url":"//example.test/subtitle-10.json","type":0}]"""
                        : """
                          [{"id":11,"lan":"zh","lan_doc":"Chinese","subtitle_url":"//example.test/wrong.json","type":0},
                           {"id":22,"lan":"ai-en","lan_doc":"Auto","subtitle_url":"//example.test/wrong.json","type":1},
                           {"id":33,"lan":"en","lan_doc":"English","subtitle_url":"//example.test/subtitle-20.json","type":0}]
                          """;
                    return Task.FromResult("""{"code":0,"data":{"interaction":{"graph_version":3},"options":{"is_360":PANORAMA},"subtitle":{"subtitles":TRACKS}}}"""
                        .Replace("PANORAMA", panoramic ? "true" : "false", StringComparison.Ordinal)
                        .Replace("TRACKS", tracks, StringComparison.Ordinal));
                }
                if (address.Contains("/wrong.json", StringComparison.Ordinal))
                    throw new InvalidOperationException("The selected language and track type must follow the story.");
                if (address.Contains("/x/stein/edgeinfo_v2?", StringComparison.Ordinal))
                    return Task.FromResult(address.Contains("edge_id=2", StringComparison.Ordinal)
                        ? """{"code":0,"data":{"edge_id":2,"title":"end","is_leaf":1}}"""
                        : """{"code":0,"data":{"edge_id":1,"title":"start","is_leaf":0,"edges":{"questions":[{"type":1,"duration":-1,"pause_video":1,"choices":[{"id":2,"cid":20,"option":"continue"}]}]}}}""");
                if (address.Contains("/subtitle-", StringComparison.Ordinal))
                    return Task.FromResult("""{"body":[{"from":0,"to":1,"content":"subtitle CID"}]}"""
                        .Replace("CID", address.Contains("subtitle-20", StringComparison.Ordinal) ? "20" : "10", StringComparison.Ordinal));
                requestedPlayback.Add(address);
                return Task.FromResult("""{"code":0,"data":{"quality":80,"video_codecid":7,"durl":[{"order":1,"url":"https://example.invalid/media","size":5}]}}""");
            },
            GetBytesAsyncHandler = (request, _) =>
            {
                if (failSidecar && !failedSidecar && request.RequestAddress.Contains("oid=20", StringComparison.Ordinal))
                {
                    failedSidecar = true;
                    throw new HttpRequestException("injected danmaku failure");
                }
                return Task.FromResult(request.RequestAddress.Contains("/web/view?", StringComparison.Ordinal)
                    ? new DmWebViewReply { DmSge = new DmSegConfig { PageSize = 360_000, Total = 1 } }.ToByteArray()
                    : new DmSegMobileReply
                    {
                        Elems = { new DanmakuElem { Id = 1, Progress = 500,
                        Mode = 1, Fontsize = 25, Color = 0xFFFFFF, MidHash = "anonymous",
                        Content = request.RequestAddress.Contains("oid=20", StringComparison.Ordinal) ? "comment 20" : "comment 10" } }
                    }.ToByteArray());
            },
            DownloadFileAsyncHandler = (_, destination, cancellation) => File.WriteAllTextAsync(destination, "cover", cancellation)
        };
    }

    private static DownloadPipeline CreateInteractiveTestPipeline(
        CoordinatorContext manager, TestSettingsStore settings, TestBilibiliApiClient api,
        ITransferBackend? backend = null, bool failSecondSegment = false)
    {
        var logger = new DownloadDiagnosticLogger(NullLogger<DownloadDiagnosticLogger>.Instance);
        var files = new DownloadTaskFileService(NullLogger<DownloadTaskFileService>.Instance,
            manager.Staging, manager.StateWriter, DownloadHistoryService.CreateForSharedStore(manager.Store));
        var factory = new DownloadRuntimeFactory(
            TestLoginCookieStore.EmptyProvider, manager.State, manager.Storage, manager.StateWriter,
            new DownloadTransferArtifactInvalidator(manager.StateWriter, NullLogger<DownloadTransferArtifactInvalidator>.Instance),
            manager.TaskService, manager.TaskService, new TestDesktopInteractionContext().Notifications,
            new ImmediateUiDispatcher(), settings.Store, new TestWbiKeyProvider(), logger,
            new InteractiveTestMuxer(failSecondSegment), files, NullLoggerFactory.Instance, api, manager.Staging);
        return factory.CreatePipeline(backend ?? new BuiltinTransferBackend(TestLoginCookieStore.EmptyProvider,
            settings.Store, logger, NullLogger<BuiltinTransferBackend>.Instance));
    }

    private sealed class InteractiveTestMuxer(bool failSecond) : IFfmpegMediaMuxer
    {
        private int _calls;
        public Task<FfmpegOperationResult> MergeMediaAsync(string? audio, string? video, string destination,
            bool overwriteDestination, FfmpegEmbeddedAudioMode embeddedAudioMode = FfmpegEmbeddedAudioMode.Optional,
            string? cover = null, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (++_calls == 2 && failSecond) return Task.FromResult(FfmpegOperationResult.Failure("injected failure"));
            File.Copy(video!, destination, overwriteDestination);
            return Task.FromResult(new FfmpegOperationResult(true, destination, null));
        }

        public Task<FfmpegOperationResult> ConcatDurlVideosAsync(VideoApplicationSettings videoSettings,
            IReadOnlyList<FfmpegConcatSegment> segments, string outputVideo, bool overwriteDestination,
            Action<string>? action = null, FfmpegEmbeddedAudioMode embeddedAudioMode = FfmpegEmbeddedAudioMode.Optional,
            string? cover = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    [Fact]
    public async Task DownloadAgainReparsesPlaybackAndFetchesFreshBytesFromPreviouslyRejectedUrl()
    {
        var token = TestContext.Current.CancellationToken;
        var logger = new RecordingLogger<DownloadManagerCoordinator>();
        using var manager = new CoordinatorContext(useStaging: true, logger: logger);
        using var settings = new TestSettingsStore();
        var item = manager.CreateDownloadingItem("fresh-download", DownloadStatus.WaitForDownload);
        item.DownloadBase.Bvid = "BV1fixture";
        item.DownloadBase.Cid = 2;
        item.DownloadBase.Avid = 1;
        item.DownloadBase.Resolution.Id = 80;
        item.DownloadBase.VideoCodecName = "H.264/AVC";
        item.DownloadBase.NeedDownloadContent = DownloadContentSelection.None with { Video = true, MediaKind = DownloadMediaKind.Durl };
        item.Downloading.PlayStreamType = PlayStreamType.Video;
        await manager.Storage.AddDownloadingAsync(item, token);
        var taskId = new DownloadTaskId(item.DownloadBase.Id);
        await manager.StateWriter.StartAsync(taskId, token);

        const string url = "https://example.invalid/media?token=private-token";
        var declaredBytes = 4;
        var parses = 0;
        var api = new TestBilibiliApiClient
        {
            GetStringAsyncHandler = (request, _) =>
            {
                parses++;
                var json = JsonConvert.SerializeObject(new
                {
                    code = 0,
                    data = new
                    {
                        quality = 80,
                        video_codecid = 7,
                        durl = new[] { new { order = 1, url, size = declaredBytes } }
                    }
                });
                return Task.FromResult(request.RequestAddress.StartsWith("https://www.bilibili.com/video/", StringComparison.Ordinal)
                    ? $"<script>window.__playinfo__={json};</script>" : json);
            }
        };
        var server = new LoopbackHttpServer(_ => new LoopbackResponse(HttpStatusCode.OK, "fresh"));
        await using var serverLifetime = server.ConfigureAwait(true);
        var addresses = new List<string>();
        var backend = new BuiltinTransferBackend(TestLoginCookieStore.EmptyProvider, settings.Store,
            new DownloadDiagnosticLogger(NullLogger<DownloadDiagnosticLogger>.Instance), NullLogger<BuiltinTransferBackend>.Instance,
            _ => new DownloadRetryPolicyTests.StubAddressResolver(
                new DownloadAddressAccepted(server.Url, new DownloadRequestHeaders([], "test", false)), addresses));
        var resolver = new DownloadPlaybackResolver(new TestWbiKeyProvider(), TimeProvider.System, api);
        var presenter = new DownloadActivityPresenter(manager.Storage);
        var resolve = new ResolvePlaybackStage(new TestDesktopInteractionContext().Notifications, presenter, resolver, logger);
        var media = new DownloadMediaStage(manager.Storage, manager.StateWriter,
            new DownloadTransferArtifactInvalidator(manager.StateWriter, NullLogger<DownloadTransferArtifactInvalidator>.Instance),
            new DownloadTransferCoordinator(backend, new DownloadRetryPolicy(), TimeProvider.System, NullLogger<DownloadTransferCoordinator>.Instance),
            resolver, presenter, logger);
        var contexts = new DownloadExecutionContextFactory(manager.Storage, settings.Store, manager.Staging);
        var first = contexts.Create(taskId);
        Assert.True((await resolve.ExecuteAsync(first, token)).IsSuccess);
        var rejected = await media.ExecuteAsync(first, token);
        Assert.Equal("download.transfer.resume-rejected", rejected.Error?.Code);
        Assert.Contains("4 bytes", rejected.Error!.UserDetail, StringComparison.Ordinal);
        var oldKey = Assert.Single((await manager.GetTaskAsync(item)).Plan.TransferFiles).Key;
        await manager.StateWriter.CompleteTransferFileAsync(taskId, oldKey, token);
        await manager.StateWriter.UpdateProgressAsync(taskId, new DownloadProgress(80, 4, 5), token);
        await File.WriteAllTextAsync(first.WorkingBasePath + ".mp4", "stale", token);
        await manager.StateWriter.FailAsync(taskId, DownloadActivityPresenter.CreateFailure(rejected.Error), token);
        Assert.True(item.HasFailureDetails);

        var previousParses = parses;
        var previousRequests = server.RequestCount;
        declaredBytes = 5;
        await manager.Coordinator.ToggleAsync(item, token);
        var queued = await manager.GetTaskAsync(item);
        Assert.Equal(taskId, Assert.Single(manager.Queue.Enqueued));
        Assert.Equal(DownloadProgress.None, queued.Progress);
        Assert.Empty(queued.Plan.TransferFiles);
        Assert.Empty(queued.Transfer.CompletedFileKeys);
        Assert.Null(queued.Failure);
        Assert.False(Directory.Exists(first.StagingDirectory));
        Assert.Empty(await manager.Store.GetPendingStagingCleanupAsync(token));

        await manager.StateWriter.StartAsync(taskId, token);
        var fresh = contexts.Create(taskId);
        Assert.NotEqual(first.StagingDirectory, fresh.StagingDirectory);
        Assert.True((await resolve.ExecuteAsync(fresh, token)).IsSuccess);
        var downloaded = await media.ExecuteAsync(fresh, token);
        Assert.True(downloaded.IsSuccess, downloaded.Error?.Message);
        Assert.True(parses > previousParses);
        Assert.True(server.RequestCount > previousRequests);
        Assert.All(addresses, actual => Assert.Equal(url, actual));
        Assert.Equal("fresh", await File.ReadAllTextAsync(Assert.Single(fresh.DurlDownloads).FilePath, token));
        var attempt = DownloadDiagnosticLogger.ShortId(queued.Output.StagingToken);
        Assert.Contains(logger.Entries, e => e.Message.Contains($"attempt={attempt}; previousError=download.transfer.resume-rejected; mode=fresh", StringComparison.Ordinal));
        Assert.Contains(logger.Entries, e => e.Message.Contains("event=download.playback.resolve", StringComparison.Ordinal) && e.Message.Contains(attempt, StringComparison.Ordinal));
        Assert.DoesNotContain(logger.Entries, e => e.Message.Contains("private-token", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("missing", 1)]
    [InlineData("valid", 0)]
    [InlineData("damaged", 0)]
    [InlineData("unavailable", 1)]
    [InlineData("collision", 1)]
    public async Task DownloadAgainRepairsOnlyMissingPublishedFiles(string coverState, int expectedRequests)
    {
        var token = TestContext.Current.CancellationToken;
        using var manager = new CoordinatorContext(useStaging: true);
        using var settings = new TestSettingsStore();
        var item = manager.CreateDownloadingItem("repair", DownloadStatus.WaitForDownload);
        item.DownloadBase.Avid = 1;
        item.DownloadBase.Bvid = "BV1fixture";
        item.DownloadBase.Cid = 2;
        item.DownloadBase.Resolution.Id = 80;
        item.DownloadBase.VideoCodecName = "H.264/AVC";
        item.DownloadBase.CoverUrl = "https://example.test/main.jpg";
        item.DownloadBase.NeedDownloadContent = DownloadContentSelection.None with
        {
            Video = true,
            Cover = true,
            MediaKind = DownloadMediaKind.Dash
        };
        item.Downloading.PlayStreamType = PlayStreamType.Video;
        manager.State.AddDownloading(item);
        await manager.Storage.AddDownloadingAsync(item, token);
        var id = new DownloadTaskId(item.DownloadBase.Id);
        await manager.StateWriter.StartAsync(id, token);
        var media = manager.CreateFile("repair.mp4", "original media");
        var cover = manager.CreateFile("repair.Cover.jpg", "original cover");
        await RecordAsync("cover", cover);
        await RecordAsync("media", media);
        await manager.StateWriter.FailAsync(id, new DownloadFailure("download.validate.published-missing", "Missing", false), token);
        if (coverState == "damaged")
        {
            await File.WriteAllBytesAsync(cover, [], token);
        }
        else if (coverState != "valid")
        {
            File.Delete(cover);
        }

        var requests = 0;
        var fileService = new DownloadTaskFileService(
            NullLogger<DownloadTaskFileService>.Instance, manager.Staging, manager.StateWriter,
            DownloadHistoryService.CreateForSharedStore(manager.Store));

        await manager.Coordinator.ToggleAsync(item, token);
        await manager.StateWriter.StartAsync(id, token);
        await DownloadPipelineTestSupport.RunRecoveryWithoutMediaSourceAsync(
            id, manager.TaskService, manager.State, manager.Storage, manager.StateWriter,
            settings.Store, manager.Staging!, fileService,
            async (_, destination, cancellationToken) =>
            {
                requests++;
                if (coverState == "unavailable")
                {
                    throw new HttpRequestException("Missing", null, HttpStatusCode.NotFound);
                }
                if (coverState == "collision")
                {
                    await File.WriteAllTextAsync(cover, "foreign", cancellationToken).ConfigureAwait(true);
                }
                await File.WriteAllTextAsync(destination, "restored cover", cancellationToken).ConfigureAwait(true);
            });

        Assert.Equal(expectedRequests, requests);
        Assert.Equal("original media", await File.ReadAllTextAsync(media, token));
        if (coverState is "missing" or "valid")
        {
            Assert.Empty(manager.State.Downloaded);
            await manager.Coordinator.LoadDownloadedHistoryAsync();
            var history = Assert.Single(manager.State.Downloaded).HistoryRecord;
            Assert.Equal(media, history.PublishedArtifacts["media"]);
            Assert.Equal(cover, history.PublishedArtifacts["cover"]);
            Assert.Equal(coverState == "valid" ? "original cover" : "restored cover", await File.ReadAllTextAsync(cover, token));
            Assert.Null(await manager.Store.FindAsync(id, token));
            return;
        }

        Assert.Empty(manager.State.Downloaded);
        var failed = await manager.GetTaskAsync(item);
        Assert.Equal(DownloadPhase.Failed, failed.Phase);
        Assert.Equal(cover, failed.Output.PublishedArtifacts["cover"]);
        Assert.NotNull(failed.Failure);
        Assert.True(failed.Failure.IsTransient);
        if (coverState == "damaged")
        {
            Assert.Equal("download.validate.published-invalid", failed.Failure.Code);
            Assert.Empty(await File.ReadAllBytesAsync(cover, token));
        }
        else if (coverState == "collision")
        {
            Assert.Equal("download.publish.collision", failed.Failure.Code);
            Assert.Equal("foreign", await File.ReadAllTextAsync(cover, token));
        }
        else
        {
            Assert.Equal("download.validate.published-missing", failed.Failure.Code);
            Assert.False(File.Exists(cover));
        }

        async Task RecordAsync(string key, string path)
        {
            var bytes = await File.ReadAllBytesAsync(path, token).ConfigureAwait(true);
            var publishing = new DownloadPublishingArtifact(key, Path.GetFileName(path), bytes.Length,
                Convert.ToHexString(SHA256.HashData(bytes)));
            await manager.StateWriter.BeginPublishingArtifactAsync(id, publishing, token).ConfigureAwait(true);
            await manager.StateWriter.RecordPublishedArtifactAsync(id, publishing, path, token).ConfigureAwait(true);
        }
    }

    [Fact]
    public async Task UserDeletionLogsCancellationWithSafeTaskIdentifier()
    {
        var logger = new RecordingLogger<DownloadManagerCoordinator>();
        using var context = new CoordinatorContext(logger: logger);
        var item = context.CreateDownloadingItem("private-task-id", DownloadStatus.WaitForDownload);
        context.State.AddDownloading(item);
        await context.Storage.AddDownloadingAsync(item, TestContext.Current.CancellationToken);
        await context.Coordinator.DeleteAsync(item, TestContext.Current.CancellationToken);
        var entry = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Information, entry.Level);
        Assert.Contains("event=download.task.cancel_requested", entry.Message, StringComparison.Ordinal);
        Assert.Contains("reason=user_delete", entry.Message, StringComparison.Ordinal);
        Assert.Contains(DownloadDiagnosticLogger.ShortId(item.DownloadBase.Id), entry.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(item.DownloadBase.Id, entry.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PauseAllDelegatesIntentWithoutMutatingQueuedItems()
    {
        using var context = new CoordinatorContext();
        var queued = context.CreateDownloadingItem("pause-queued", DownloadStatus.WaitForDownload);
        context.State.AddDownloading(queued);
        await context.Storage.AddDownloadingAsync(queued, TestContext.Current.CancellationToken);

        await context.Coordinator.PauseAllAsync(TestContext.Current.CancellationToken);

        Assert.Equal(1, context.Scheduler.PauseCount);
        Assert.Equal(0, context.Scheduler.ResumeCount);
        Assert.Equal(DownloadPhase.Queued, (await context.GetTaskAsync(queued)).Phase);
        Assert.Empty(context.Queue.Enqueued);
    }

    [Fact]
    public async Task ResumeAllDelegatesIntentWithoutMutatingQueuedItems()
    {
        using var context = new CoordinatorContext();
        var queued = context.CreateDownloadingItem("resume-queued", DownloadStatus.WaitForDownload);
        context.State.AddDownloading(queued);
        await context.Storage.AddDownloadingAsync(queued, TestContext.Current.CancellationToken);

        await context.Coordinator.ResumeAllAsync(TestContext.Current.CancellationToken);

        Assert.Equal(0, context.Scheduler.PauseCount);
        Assert.Equal(1, context.Scheduler.ResumeCount);
        Assert.Equal(DownloadPhase.Queued, (await context.GetTaskAsync(queued)).Phase);
        Assert.Empty(context.Queue.Enqueued);
    }

    [Fact]
    public async Task SchedulerStartupRejectionsAreObservableThroughTheReturnedTasks()
    {
        using var context = new CoordinatorContext(schedulerControl: new DownloadTaskQueueGateway());
        var pause = context.Coordinator.PauseAllAsync(TestContext.Current.CancellationToken);
        var resume = context.Coordinator.ResumeAllAsync(TestContext.Current.CancellationToken);

        await Assert.ThrowsAsync<DownloadRuntimeUnavailableException>(() => pause);
        await Assert.ThrowsAsync<DownloadRuntimeUnavailableException>(() => resume);
    }

    [Fact]
    public async Task TogglePausesThenResumesTheSameAttemptAndDispatchesOnlyAfterResume()
    {
        using var context = new CoordinatorContext();
        var token = TestContext.Current.CancellationToken;
        var item = context.CreateDownloadingItem("toggle-queued", DownloadStatus.WaitForDownload);
        await context.Storage.AddDownloadingAsync(item, token);
        var original = await context.GetTaskAsync(item);

        await context.Coordinator.ToggleAsync(item, token);
        Assert.Equal(DownloadPhase.Paused, (await context.GetTaskAsync(item)).Phase);
        Assert.Empty(context.Queue.Enqueued);

        await context.Coordinator.ToggleAsync(item, token);
        var resumed = await context.GetTaskAsync(item);
        Assert.Equal(DownloadPhase.Queued, resumed.Phase);
        Assert.Equal(original.Output.StagingToken, resumed.Output.StagingToken);
        Assert.Equal(original.Id, Assert.Single(context.Queue.Enqueued));
        Assert.Equal(1, context.Queue.DirectResumeAttempts);
    }

    [Fact]
    public async Task ResumeBeforePauseAcknowledgementQueuesWithoutClaimingAWorker()
    {
        using var context = new CoordinatorContext();
        var token = TestContext.Current.CancellationToken;
        var item = context.CreateDownloadingItem("unconfirmed-pause", DownloadStatus.WaitForDownload);
        await context.Storage.AddDownloadingAsync(item, token);
        var original = await context.GetTaskAsync(item);
        await context.StateWriter.StartAsync(original.Id, token);
        await context.Coordinator.ToggleAsync(item, token);
        Assert.Equal(DownloadPhase.Pausing, (await context.GetTaskAsync(item)).Phase);

        await context.Coordinator.ToggleAsync(item, token);

        var resumed = await context.GetTaskAsync(item);
        Assert.Equal(DownloadPhase.Queued, resumed.Phase);
        Assert.Equal(original.Output.StagingToken, resumed.Output.StagingToken);
        Assert.Equal(0, context.Queue.DirectResumeAttempts);
        Assert.Equal(original.Id, Assert.Single(context.Queue.Enqueued));
    }

    [Fact]
    public async Task ResumeDispatchesCommittedTaskWithoutReturningToTheCallerContext()
    {
        using var context = new CoordinatorContext();
        var token = TestContext.Current.CancellationToken;
        var item = context.CreateDownloadingItem("resume-without-ui", DownloadStatus.WaitForDownload);
        await context.Storage.AddDownloadingAsync(item, token);
        await context.Coordinator.ToggleAsync(item, token);

        var observer = new PostingObserver();
        var previous = SynchronizationContext.Current;
        Task resume;
        try
        {
            SynchronizationContext.SetSynchronizationContext(observer);
            resume = context.Coordinator.ToggleAsync(item, token);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }

        await resume.WaitAsync(token);
        Assert.Equal(0, observer.PostCount);
        var queued = Assert.Single(context.Queue.Enqueued);
        Assert.Equal(item.DownloadBase.Id, queued.Value);
        Assert.Equal(DownloadPhase.Queued, (await context.GetTaskAsync(item)).Phase);
    }

    private sealed class PostingObserver : SynchronizationContext
    {
        private int _posts;
        public int PostCount => Volatile.Read(ref _posts);

        public override void Post(SendOrPostCallback d, object? state)
        {
            Interlocked.Increment(ref _posts);
            base.Post(d, state);
        }
    }

    [Fact]
    public async Task HiddenFailureActionCannotStartANewAttempt()
    {
        using var context = new CoordinatorContext();
        var token = TestContext.Current.CancellationToken;
        var item = context.CreateDownloadingItem("toggle-permanent", DownloadStatus.WaitForDownload);
        await context.Storage.AddDownloadingAsync(item, token);
        var id = new DownloadTaskId(item.DownloadBase.Id);
        await context.StateWriter.StartAsync(id, token);
        var failed = await context.StateWriter.FailAsync(
            id, new DownloadFailure("download.synthetic", "Permanent failure.", false), token);
        Assert.False(item.IsToggleVisible);

        await context.Coordinator.ToggleAsync(item, token);

        Assert.Equal(failed.Version, (await context.GetTaskAsync(item)).Version);
        Assert.Empty(context.Queue.Enqueued);
    }

    [Fact]
    public async Task RuntimeFailureDuringResumeDoesNotLeaveTaskQueued()
    {
        using var context = new CoordinatorContext(new RuntimeUnavailableTaskQueue());
        var item = context.CreateDownloadingItem("resume-runtime-failure", DownloadStatus.WaitForDownload);
        context.State.AddDownloading(item);
        await context.Storage.AddDownloadingAsync(item, TestContext.Current.CancellationToken);
        var taskId = new DownloadTaskId(item.DownloadBase.Id);
        await context.StateWriter.StartAsync(taskId, TestContext.Current.CancellationToken);
        await context.StateWriter.FailAsync(
            taskId,
            new DownloadFailure("download.synthetic", "Synthetic failure.", true),
            TestContext.Current.CancellationToken);

        await Assert.ThrowsAsync<DownloadRuntimeUnavailableException>(() =>
            context.Coordinator.ToggleAsync(item, TestContext.Current.CancellationToken));

        var persisted = Assert.IsType<DownloadTask>(
            await context.Store.FindAsync(taskId, TestContext.Current.CancellationToken));
        Assert.Equal(DownloadPhase.Failed, persisted.Phase);
        Assert.Equal("download.runtime.unavailable", persisted.Failure?.Code);
    }

    [Fact]
    public async Task UnavailableRuntimeRejectsResumeBeforeStateTransition()
    {
        using var context = new CoordinatorContext(
            runtimeAvailability: new UnavailableDownloadRuntimeAvailability());
        var item = context.CreateDownloadingItem(
            "resume-known-runtime-failure",
            DownloadStatus.WaitForDownload);
        context.State.AddDownloading(item);
        await context.Storage.AddDownloadingAsync(item, TestContext.Current.CancellationToken);
        var taskId = new DownloadTaskId(item.DownloadBase.Id);
        await context.StateWriter.StartAsync(taskId, TestContext.Current.CancellationToken);
        await context.StateWriter.FailAsync(
            taskId,
            new DownloadFailure("download.synthetic", "Synthetic failure.", true),
            TestContext.Current.CancellationToken);

        await Assert.ThrowsAsync<DownloadRuntimeUnavailableException>(() =>
            context.Coordinator.ToggleAsync(item, TestContext.Current.CancellationToken));

        var persisted = Assert.IsType<DownloadTask>(
            await context.Store.FindAsync(taskId, TestContext.Current.CancellationToken));
        Assert.Equal(DownloadPhase.Failed, persisted.Phase);
        Assert.Equal("download.synthetic", persisted.Failure?.Code);
    }

    [Fact]
    public async Task DeleteCanBeRetriedAfterAFormerFileCleanupLeftTaskCanceled()
    {
        using var context = new CoordinatorContext();
        var item = context.CreateDownloadingItem("delete-retry", DownloadStatus.WaitForDownload);
        context.State.AddDownloading(item);
        await context.Storage.AddDownloadingAsync(item, TestContext.Current.CancellationToken);
        await context.StateWriter.RecordTransferFileAsync(new DownloadTaskId(item.DownloadBase.Id),
            "video", "delete-retry.mp4", TestContext.Current.CancellationToken);
        await context.StateWriter.CancelAsync(
            new DownloadTaskId(item.DownloadBase.Id),
            TestContext.Current.CancellationToken);
        var media = context.CreateFile("delete-retry.mp4", "partial media");

        await context.Coordinator.DeleteAsync(item, TestContext.Current.CancellationToken);

        Assert.True(File.Exists(media));
        Assert.DoesNotContain(item, context.State.Downloading);
        Assert.Equal(
            item.DownloadBase.Id,
            Assert.Single(context.Queue.Canceled).Value);
        Assert.Null(await context.Store.FindAsync(
            new DownloadTaskId(item.DownloadBase.Id),
            TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task DeletePreservesFilesOutsideTaskStagingAndRemovesStoreRowAndProjection()
    {
        using var context = new CoordinatorContext();
        var item = context.CreateDownloadingItem("delete-complete", DownloadStatus.WaitForDownload);
        item.DownloadBase.NeedDownloadContent = DownloadContentSelection.None;
        context.State.AddDownloading(item);
        await context.Storage.AddDownloadingAsync(item, TestContext.Current.CancellationToken);
        await context.StateWriter.RecordTransferFileAsync(new DownloadTaskId(item.DownloadBase.Id),
            "video", "delete-complete.mp4", TestContext.Current.CancellationToken);
        var media = context.CreateFile("delete-complete.mp4", "partial media");
        var sidecar = context.CreateFile("delete-complete.mp4.legacy-partial", "resume state");

        await context.Coordinator.DeleteAsync(item, TestContext.Current.CancellationToken);

        Assert.True(File.Exists(media));
        Assert.True(File.Exists(sidecar));
        Assert.DoesNotContain(item, context.State.Downloading);
        Assert.Null(await context.Store.FindAsync(
            new DownloadTaskId(item.DownloadBase.Id),
            TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task DeleteAllCompletesWhenLegacyBackendIdentitiesRemain()
    {
        using var context = new CoordinatorContext();
        var first = context.CreateDownloadingItem("stale-first", DownloadStatus.WaitForDownload);
        var second = context.CreateDownloadingItem("stale-second", DownloadStatus.WaitForDownload);
        context.State.AddDownloading(first);
        context.State.AddDownloading(second);
        await context.Storage.AddDownloadingAsync(first, TestContext.Current.CancellationToken);
        await context.Storage.AddDownloadingAsync(second, TestContext.Current.CancellationToken);
        await context.StateWriter.SetBackendIdentityAsync(
            new DownloadTaskId(first.DownloadBase.Id),
            "stale-gid-first",
            TestContext.Current.CancellationToken);
        await context.StateWriter.SetBackendIdentityAsync(
            new DownloadTaskId(second.DownloadBase.Id),
            "stale-gid-second",
            TestContext.Current.CancellationToken);

        await context.Coordinator.DeleteAllAsync(
            context.State.Downloading,
            TestContext.Current.CancellationToken);

        Assert.Empty(context.State.Downloading);
        Assert.Null(await context.Store.FindAsync(
            new DownloadTaskId(first.DownloadBase.Id),
            TestContext.Current.CancellationToken));
        Assert.Null(await context.Store.FindAsync(
            new DownloadTaskId(second.DownloadBase.Id),
            TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task DeleteAllRemovesSuccessfulItemsWhenAnotherCancellationTimesOut()
    {
        using var context = new CoordinatorContext(taskQueue: new FirstTimeoutTaskQueue());
        var first = context.CreateDownloadingItem("timeout-first", DownloadStatus.WaitForDownload);
        var second = context.CreateDownloadingItem("timeout-second", DownloadStatus.WaitForDownload);
        context.State.AddDownloading(first);
        context.State.AddDownloading(second);
        await context.Storage.AddDownloadingAsync(first, TestContext.Current.CancellationToken);
        await context.Storage.AddDownloadingAsync(second, TestContext.Current.CancellationToken);
        await context.StateWriter.StartAsync(
            new DownloadTaskId(first.DownloadBase.Id),
            TestContext.Current.CancellationToken);

        var exception = await Assert.ThrowsAsync<IOException>(() => context.Coordinator.DeleteAllAsync(
            context.State.Downloading,
            TestContext.Current.CancellationToken));

        Assert.Same(first, Assert.Single(context.State.Downloading));
        Assert.Equal(
            DownloadPhase.Canceled,
            (await context.GetTaskAsync(first)).Phase);
        Assert.Null(await context.Store.FindAsync(
            new DownloadTaskId(second.DownloadBase.Id),
            TestContext.Current.CancellationToken));
        Assert.IsType<TimeoutException>(exception.InnerException);
    }

    [Fact]
    public async Task DeleteAllStartsEveryRuntimeCancellationBeforeWaitingForCompletion()
    {
        var taskQueue = new BlockingCancelTaskQueue(expectedCount: 2);
        using var context = new CoordinatorContext(taskQueue: taskQueue);
        var first = context.CreateDownloadingItem("concurrent-first", DownloadStatus.WaitForDownload);
        var second = context.CreateDownloadingItem("concurrent-second", DownloadStatus.WaitForDownload);
        context.State.AddDownloading(first);
        context.State.AddDownloading(second);
        await context.Storage.AddDownloadingAsync(first, TestContext.Current.CancellationToken);
        await context.Storage.AddDownloadingAsync(second, TestContext.Current.CancellationToken);

        var firstRemoved = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        ((INotifyCollectionChanged)context.State.Downloading).CollectionChanged += (_, args) =>
        {
            if (args.Action == NotifyCollectionChangedAction.Remove) firstRemoved.TrySetResult(args.OldItems![0]);
        };
        var deletion = context.Coordinator.DeleteAllAsync(
            context.State.Downloading,
            TestContext.Current.CancellationToken);
        try
        {
            await taskQueue.AllRequested.WaitAsync(TestContext.Current.CancellationToken);
            Assert.Equal(2, taskQueue.Requested.Count);
            taskQueue.ReleaseLast();
            Assert.Same(second, await firstRemoved.Task.WaitAsync(
                TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
            Assert.False(deletion.IsCompleted);
            Assert.Same(first, Assert.Single(context.State.Downloading));
        }
        finally
        {
            taskQueue.Release();
            await deletion.ConfigureAwait(true);
        }

        Assert.Empty(context.State.Downloading);
    }

    [Fact]
    public async Task DeleteAfterPublishCollisionRemovesOnlyStagingAndTask()
    {
        using var context = new CoordinatorContext(useStaging: true);
        var item = context.CreateDownloadingItem("delete-publish-collision", DownloadStatus.WaitForDownload);
        context.State.AddDownloading(item);
        await context.Storage.AddDownloadingAsync(item, TestContext.Current.CancellationToken);
        var taskId = new DownloadTaskId(item.DownloadBase.Id);
        var task = await context.StateWriter.StartAsync(taskId, TestContext.Current.CancellationToken);
        var staged = Path.Combine(context.Staging!.GetDirectory(
            taskId, task.Output.BasePath, task.Output.StagingToken), "delete-publish-collision.mp4");
        var stagedBytes = new byte[] { 1, 2, 3 };
        await File.WriteAllBytesAsync(staged, stagedBytes, TestContext.Current.CancellationToken);
        var destination = context.CreateFile("delete-publish-collision.mp4", "foreign output");
        var foreignBytes = await File.ReadAllBytesAsync(
            destination, TestContext.Current.CancellationToken);
        await context.StateWriter.BeginPublishingArtifactAsync(taskId,
            new DownloadPublishingArtifact("media", Path.GetFileName(staged), stagedBytes.Length,
                Convert.ToHexString(SHA256.HashData(stagedBytes))),
            TestContext.Current.CancellationToken);
        await context.StateWriter.FailAsync(taskId,
            new DownloadFailure("download.publish.collision", "Destination exists.", true),
            TestContext.Current.CancellationToken);

        await context.Coordinator.DeleteAsync(item, TestContext.Current.CancellationToken);

        Assert.Equal(foreignBytes, await File.ReadAllBytesAsync(
            destination, TestContext.Current.CancellationToken));
        Assert.False(File.Exists(staged));
        Assert.Null(await context.Store.FindAsync(taskId, TestContext.Current.CancellationToken));
        Assert.DoesNotContain(item, context.State.Downloading);
    }

    [Fact]
    public async Task CancellationBeforeDeletePreservesFilesStoreRowAndProjection()
    {
        using var context = new CoordinatorContext();
        var item = context.CreateDownloadingItem("delete-canceled", DownloadStatus.WaitForDownload);
        context.State.AddDownloading(item);
        await context.Storage.AddDownloadingAsync(item, TestContext.Current.CancellationToken);
        await context.StateWriter.RecordTransferFileAsync(new DownloadTaskId(item.DownloadBase.Id),
            "video", "delete-canceled.mp4", TestContext.Current.CancellationToken);
        var media = context.CreateFile("delete-canceled.mp4", "partial media");
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            context.Coordinator.DeleteAsync(item, cancellation.Token));

        Assert.True(File.Exists(media));
        Assert.Contains(item, context.State.Downloading);
        Assert.NotNull(await context.Store.FindAsync(
            new DownloadTaskId(item.DownloadBase.Id),
            TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task OpenVideoUsesRecordedPathWithoutGuessingOtherFiles()
    {
        using var context = new CoordinatorContext();
        var item = await context.CreateCompletedItemAsync("open-flv", "media", "open-flv.flv");
        var flv = context.CreateFile("open-flv.flv", "completed media");

        var result = await context.Coordinator.OpenVideoAsync(
            item,
            TestContext.Current.CancellationToken);

        Assert.Equal(DownloadArtifactOpenResult.Opened, result);
        Assert.Equal(Path.GetFullPath(flv), context.Launcher.OpenedFile);
    }

    [Fact]
    public async Task OpenFolderUsesPublishedPathWithoutGuessingFromOtherFiles()
    {
        using var context = new CoordinatorContext();
        var item = await context.CreateCompletedItemAsync(
            "open-subtitle", "subtitle:open-subtitle.srt", "open-subtitle.srt");
        context.CreateFile("open-subtitle.mp4", "unrequested media");

        var withoutSubtitle = await context.Coordinator.OpenFolderAsync(
            item,
            TestContext.Current.CancellationToken);
        var withoutMedia = await context.Coordinator.OpenVideoAsync(
            item,
            TestContext.Current.CancellationToken);
        var subtitle = context.CreateFile("open-subtitle.srt", "requested subtitle");
        var withSubtitle = await context.Coordinator.OpenFolderAsync(
            item,
            TestContext.Current.CancellationToken);

        Assert.Equal(DownloadArtifactOpenResult.NotFound, withoutSubtitle);
        Assert.Equal(DownloadArtifactOpenResult.NotFound, withoutMedia);
        Assert.Equal(DownloadArtifactOpenResult.Opened, withSubtitle);
        Assert.Equal(Path.GetDirectoryName(Path.GetFullPath(subtitle)), context.Launcher.OpenedFolder);
    }

    [Fact]
    public async Task ReopenedCompletedItemOpensPersistedPublishedPathNotBasePathGuess()
    {
        using var context = new CoordinatorContext();
        Directory.CreateDirectory(Path.Combine(context.DirectoryPath, "published"));
        var item = await context.CreateCompletedItemAsync(
            "reopen-open", "media", Path.Combine("published", "actual.flv"));
        var published = context.CreateFile(Path.Combine("published", "actual.flv"), "completed media");
        context.CreateFile("reopen-open.mp4", "decoy");
        context.ReopenStorage();
        var page = await context.Storage.GetDownloadedPageAsync(
            null, 10, TestContext.Current.CancellationToken);
        var reopenedItem = DownloadTaskProjectionMapper.ToDownloadedItem(Assert.Single(page.Items));

        var fileResult = await context.Coordinator.OpenVideoAsync(
            reopenedItem, TestContext.Current.CancellationToken);
        var folderResult = await context.Coordinator.OpenFolderAsync(
            reopenedItem, TestContext.Current.CancellationToken);

        Assert.Equal(DownloadArtifactOpenResult.Opened, fileResult);
        Assert.Equal(DownloadArtifactOpenResult.Opened, folderResult);
        Assert.Equal(Path.GetFullPath(published), context.Launcher.OpenedFile);
        Assert.Equal(Path.GetDirectoryName(Path.GetFullPath(published)), context.Launcher.OpenedFolder);
        Assert.NotEqual(item.DownloadBase?.FilePath + ".mp4", context.Launcher.OpenedFile);
    }

    [Fact]
    public async Task RemovedCompletedHistoryIsAbsentFromDurableHistory()
    {
        using var context = new CoordinatorContext();
        await context.CreateCompletedItemAsync(
            "redownload-after-delete", "media", "redownload-after-delete.mp4");
        context.CreateFile("redownload-after-delete.mp4", "completed media");
        await context.Coordinator.LoadDownloadedHistoryAsync();
        var completed = Assert.Single(context.State.Downloaded);
        await context.Coordinator.RemoveDownloadedAsync(
            completed,
            TestContext.Current.CancellationToken);

        Assert.Empty(context.State.Downloaded);
        Assert.Empty((await context.Storage.GetDownloadedPageAsync(
            null, 1, TestContext.Current.CancellationToken)).Items);
    }

    [Fact]
    public async Task LegacyCompletedItemWithoutPublishedMapReportsMissingRecordWithoutGuessing()
    {
        using var context = new CoordinatorContext();
        var downloading = context.CreateDownloadingItem("legacy-no-map", DownloadStatus.WaitForDownload);
        await context.Storage.AddDownloadingAsync(downloading, TestContext.Current.CancellationToken);
        var taskId = new DownloadTaskId(downloading.DownloadBase!.Id);
        await context.StateWriter.StartAsync(taskId, TestContext.Current.CancellationToken);
        await context.StateWriter.CompleteAsync(
            taskId, new DownloadCompletion(1, "completed", null), TestContext.Current.CancellationToken);
        var legacyPage = await context.Storage.GetDownloadedPageAsync(
            null, 10, TestContext.Current.CancellationToken);
        var legacy = DownloadTaskProjectionMapper.ToDownloadedItem(Assert.Single(legacyPage.Items));
        context.CreateFile("legacy-no-map.mp4", "unowned decoy");
        context.CreateFile("legacy-no-map.flv", "unowned decoy");
        context.ReopenStorage();
        var reopenedPage = await context.Storage.GetDownloadedPageAsync(
            null, 10, TestContext.Current.CancellationToken);
        var reopened = DownloadTaskProjectionMapper.ToDownloadedItem(Assert.Single(reopenedPage.Items));

        var file = await context.Coordinator.OpenVideoAsync(reopened, TestContext.Current.CancellationToken);
        var folder = await context.Coordinator.OpenFolderAsync(reopened, TestContext.Current.CancellationToken);

        Assert.Equal(legacy.DownloadBase?.Id, reopened.DownloadBase?.Id);
        Assert.Equal(DownloadArtifactOpenResult.NoPublishedArtifactRecord, file);
        Assert.Equal(DownloadArtifactOpenResult.NoPublishedArtifactRecord, folder);
        Assert.Null(context.Launcher.OpenedFile);
        Assert.Null(context.Launcher.OpenedFolder);
    }

    [Fact]
    public async Task CompleteHistoryLoadMergesCurrentItemsAndDoesNotReadAgain()
    {
        using var context = new CoordinatorContext();
        var first = await context.CreateCompletedItemAsync(
            "history-first", "media", "history-first.mp4");
        context.State.AddDownloaded(first);
        await context.CreateCompletedItemAsync(
            "history-second", "media", "history-second.mp4");

        await context.Coordinator.LoadDownloadedHistoryAsync();
        context.State.AddDownloaded(first);

        Assert.True(context.State.IsDownloadedHistoryLoaded);
        Assert.Equal(2, context.State.Downloaded.Count);
        Assert.Equal(
            ["history-first", "history-second"],
            context.State.Downloaded
                .Select(item => item.HistoryRecord.Id.Value)
                .Order(StringComparer.Ordinal));

        await context.CreateCompletedItemAsync(
            "history-after-load", "media", "history-after-load.mp4");
        await context.Coordinator.LoadDownloadedHistoryAsync();

        Assert.DoesNotContain(
            context.State.Downloaded,
            item => item.HistoryRecord.Id == new DownloadTaskId("history-after-load"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HistoryLoadsBoundedPagesAndChangingSortReloadsTheGlobalFirstPage(bool background)
    {
        using var context = new CoordinatorContext();
        var records = Enumerable.Range(0, 205).Select(index => new DownloadHistoryRecord(
            new DownloadTaskId($"history-{index:D3}"), index + 1, 0, index % 3, $"Title-{index % 5}",
            "part", "00:01", "avc1", 80, "1080P", "AAC", null, [], index, "finished", null)).ToArray();
        if (background) await context.Coordinator.LoadDownloadedCountAsync();
        var events = new List<NotifyCollectionChangedEventArgs>();
        ((INotifyCollectionChanged)context.State.Downloaded).CollectionChanged += (_, e) => events.Add(e);
        foreach (var record in records)
        {
            Assert.True((await context.Store.AddHistoryAsync(record, TestContext.Current.CancellationToken)).IsSuccess);
            if (background) Assert.True(context.State.TryCountUnloadedCompletion());
        }

        Assert.Empty(events);
        await context.Coordinator.LoadDownloadedCountAsync();
        Assert.Equal("100+", context.State.DownloadedCountDisplay);
        Assert.False(context.State.IsDownloadedHistoryLoaded);
        Assert.Empty(context.State.Downloaded);

        await context.Coordinator.LoadDownloadedHistoryAsync();
        Assert.Equal(records.Take(100).Select(record => record.Id), context.State.Downloaded.Select(item => item.HistoryRecord.Id));
        Assert.Equal("100+", context.State.DownloadedCountDisplay);
        Assert.Equal(records[^1].Id, Assert.Single(await context.Store.GetHistoryByCidAsync(
            records[^1].Cid, TestContext.Current.CancellationToken)).Id);
        events.Clear();
        await context.Coordinator.LoadMoreDownloadedHistoryAsync();
        Assert.Equal(200, context.State.Downloaded.Count);
        var append = Assert.Single(events);
        Assert.Equal(NotifyCollectionChangedAction.Add, append.Action);
        Assert.Equal(100, append.NewStartingIndex);
        Assert.Equal(100, append.NewItems?.Count);
        Assert.Equal("200+", context.State.DownloadedCountDisplay);
        await context.Coordinator.LoadMoreDownloadedHistoryAsync();
        Assert.Equal(205, context.State.Downloaded.Count);
        Assert.False(context.State.HasMoreDownloadedHistory);

        Assert.Equal("205", context.State.DownloadedCountDisplay);
        Assert.Equal(records.Select(record => record.Id), context.State.Downloaded.Select(item => item.HistoryRecord.Id));
        events.Clear();
        context.State.RequestDownloadedSort(DownloadFinishedSort.DownloadDesc);
        Assert.Empty(events);
        await context.Coordinator.LoadDownloadedHistoryAsync();
        Assert.Equal(NotifyCollectionChangedAction.Reset, Assert.Single(events).Action);
        Assert.Equal(records.Reverse().Take(100).Select(record => record.Id),
            context.State.Downloaded.Select(item => item.HistoryRecord.Id));
        context.State.RequestDownloadedSort(DownloadFinishedSort.Number);
        await context.Coordinator.LoadDownloadedHistoryAsync();
        var byTitle = records.OrderBy(record => record.MainTitle, StringComparer.Ordinal).ThenBy(record => record.Order)
            .ThenBy(record => record.Id.Value, StringComparer.Ordinal).ToArray();
        Assert.Equal(byTitle.Take(100).Select(record => record.Id),
            context.State.Downloaded.Select(item => item.HistoryRecord.Id));

        foreach (var live in byTitle.Skip(100).Take(100))
            context.State.AddDownloaded(DownloadTaskProjectionMapper.ToDownloadedItem(live));
        events.Clear();
        await context.Coordinator.LoadMoreDownloadedHistoryAsync();
        Assert.Equal(5, Assert.Single(events).NewItems?.Count);
        Assert.False(context.State.HasMoreDownloadedHistory);
        Assert.Equal(byTitle.Select(record => record.Id), context.State.Downloaded.Select(item => item.HistoryRecord.Id));
    }

    [Fact]
    public async Task CompletionDuringFirstReadInvalidatesTheOldPageWithoutLosingTheNewRecord()
    {
        var dispatcher = new BlockingUiDispatcher();
        using var context = new CoordinatorContext(uiDispatcher: dispatcher);
        var token = TestContext.Current.CancellationToken;
        var load = context.Coordinator.LoadDownloadedHistoryAsync();
        await dispatcher.Invoked.WaitAsync(token);
        try
        {
            var record = new DownloadHistoryRecord(new DownloadTaskId("during-read"), 1, 0, 1, "Title",
                "part", "00:01", "avc1", 80, "1080P", "AAC", null, [], 10, "finished", null);
            Assert.True((await context.Store.AddHistoryAsync(record, token)).IsSuccess);
            Assert.True(context.State.TryCountUnloadedCompletion());
            Assert.Empty(context.State.Downloaded);
        }
        finally
        {
            dispatcher.Release();
        }
        await load.WaitAsync(token);
        Assert.Equal("during-read", Assert.Single(context.State.Downloaded).HistoryRecord.Id.Value);
        Assert.Equal("1", context.State.DownloadedCountDisplay);
    }

    [Fact]
    public async Task ClearInvalidatesAPageAlreadyWaitingToUpdateTheUi()
    {
        var dispatcher = new BlockingUiDispatcher();
        using var context = new CoordinatorContext(uiDispatcher: dispatcher);
        await context.CreateCompletedItemAsync("history-before-clear", "media", "history-before-clear.mp4");
        var load = context.Coordinator.LoadDownloadedHistoryAsync();
        await dispatcher.Invoked.WaitAsync(TestContext.Current.CancellationToken);
        var clear = context.Coordinator.ClearDownloadedAsync(TestContext.Current.CancellationToken);
        try
        {
            await dispatcher.SecondInvoked.WaitAsync(TestContext.Current.CancellationToken);
        }
        finally
        {
            dispatcher.Release();
        }
        await Task.WhenAll(load, clear);
        Assert.Empty(context.State.Downloaded);
        Assert.True(context.State.IsDownloadedHistoryLoaded);
        Assert.False(context.State.HasMoreDownloadedHistory);
        await context.Coordinator.LoadDownloadedHistoryAsync();
        Assert.Empty(context.State.Downloaded);
    }

    [Fact]
    public async Task CompleteHistoryLoadStopsBeforeUiMutationDuringShutdown()
    {
        using var context = new CoordinatorContext();
        await context.CreateCompletedItemAsync(
            "history-during-shutdown", "media", "history-during-shutdown.mp4");
        await context.ApplicationCancellation.RequestShutdownAsync();

        await context.Coordinator.LoadDownloadedHistoryAsync();

        Assert.False(context.State.IsDownloadedHistoryLoaded);
        Assert.Empty(context.State.Downloaded);
    }

    [Fact]
    public async Task CoordinatorDisposalWaitsOnlyForTheBackgroundHistoryRead()
    {
        var dispatcher = new BlockingUiDispatcher();
        using var context = new CoordinatorContext(uiDispatcher: dispatcher);
        await context.CreateCompletedItemAsync(
            "history-before-shutdown", "media", "history-before-shutdown.mp4");

        var load = context.Coordinator.LoadDownloadedHistoryAsync();
        await dispatcher.Invoked.WaitAsync(TestContext.Current.CancellationToken);
        await context.ApplicationCancellation.RequestShutdownAsync();

        await context.Coordinator.DisposeAsync().AsTask()
            .WaitAsync(TestContext.Current.CancellationToken);
        Assert.False(load.IsCompleted);

        dispatcher.Release();
        await load.WaitAsync(TestContext.Current.CancellationToken);
        Assert.False(context.State.IsDownloadedHistoryLoaded);
    }

    [Fact]
    public async Task LoadedHistoryItemsCanBeCollectedAfterClearingTheList()
    {
        using var context = new CoordinatorContext();
        await context.CreateCompletedItemAsync("released-history", "media", "released-history.mp4");
        var reference = await LoadAndClearHistoryAsync(context);

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        Assert.False(reference.TryGetTarget(out _));
    }

    private static async Task<WeakReference<DownloadedItem>> LoadAndClearHistoryAsync(CoordinatorContext context)
    {
        await context.Coordinator.LoadDownloadedHistoryAsync().ConfigureAwait(false);
        var reference = new WeakReference<DownloadedItem>(Assert.Single(context.State.Downloaded));
        await context.Coordinator.ClearDownloadedAsync(TestContext.Current.CancellationToken).ConfigureAwait(false);
        return reference;
    }

    private sealed class CoordinatorContext : IDisposable
    {
        private readonly string _directory = Path.Combine(
            Path.GetTempPath(),
            "downkyi-download-manager-tests",
            Guid.NewGuid().ToString("N"));
        private readonly string _databasePath;
        public CoordinatorContext(
            IDownloadTaskQueue? taskQueue = null,
            IDownloadRuntimeAvailability? runtimeAvailability = null,
            IDownloadSchedulerControl? schedulerControl = null,
            bool useStaging = false,
            IUiDispatcher? uiDispatcher = null,
            ILogger<DownloadManagerCoordinator>? logger = null)
        {
            Directory.CreateDirectory(_directory);
            _databasePath = Path.Combine(_directory, "download.db");
            Store = new SqliteDownloadTaskStore(
                new SqliteDownloadTaskStoreOptions(_databasePath),
                new SystemClock());
            var clock = new SystemClock();
            var historyService = DownloadHistoryService.CreateForSharedStore(Store);
            TaskService = new DownloadTaskApplicationService(
                Store,
                historyService,
                clock);
            Storage = new DownloadTaskProjectionStore(
                TaskService,
                historyService,
                clock);
            StateWriter = new DownloadTaskStateWriter(TaskService);
            Queue = new RecordingDownloadTaskQueue();
            Scheduler = new RecordingSchedulerControl();
            State = new DownloadListState();
            ApplicationCancellation = new ApplicationCancellation();
            Launcher = new RecordingPlatformLauncher();
            Staging = useStaging
                ? new DownloadTaskStaging(NullLogger<DownloadTaskStaging>.Instance)
                : null;
            var fileService = new DownloadTaskFileService(
                NullLogger<DownloadTaskFileService>.Instance, Staging, StateWriter, historyService);
            var queue = taskQueue ?? Queue;
            Coordinator = new DownloadManagerCoordinator(
                ApplicationCancellation,
                Storage,
                StateWriter,
                queue,
                new DownloadCommittedTaskDispatcher(queue, StateWriter),
                schedulerControl ?? Scheduler,
                runtimeAvailability ?? new ReadyDownloadRuntimeAvailability(),
                fileService,
                State,
                Launcher,
                uiDispatcher ?? new ImmediateUiDispatcher(),
                logger);
        }

        public SqliteDownloadTaskStore Store { get; private set; }

        public ApplicationCancellation ApplicationCancellation { get; }

        public DownloadTaskProjectionStore Storage { get; private set; }

        public DownloadTaskApplicationService TaskService { get; private set; }

        public DownloadTaskStateWriter StateWriter { get; private set; }

        public DownloadTaskStaging? Staging { get; }

        public RecordingDownloadTaskQueue Queue { get; }

        public RecordingSchedulerControl Scheduler { get; }

        public DownloadListState State { get; }

        public RecordingPlatformLauncher Launcher { get; }

        public DownloadManagerCoordinator Coordinator { get; private set; }

        public string DirectoryPath => _directory;

        public async Task<DownloadTask> GetTaskAsync(DownloadingItem item)
        {
            return Assert.IsType<DownloadTask>(await Store.FindAsync(
                new DownloadTaskId(item.DownloadBase.Id),
                TestContext.Current.CancellationToken).ConfigureAwait(true));
        }

        public void ReopenStorage()
        {
            Coordinator.Dispose();
            Storage.Dispose();
            TaskService.Dispose();
            Store.Dispose();
            Store = new SqliteDownloadTaskStore(
                new SqliteDownloadTaskStoreOptions(_databasePath), new SystemClock());
            var clock = new SystemClock();
            var historyService = DownloadHistoryService.CreateForSharedStore(Store);
            TaskService = new DownloadTaskApplicationService(Store, historyService, clock);
            Storage = new DownloadTaskProjectionStore(
                TaskService,
                historyService,
                clock);
            StateWriter = new DownloadTaskStateWriter(TaskService);
            Coordinator = new DownloadManagerCoordinator(
                ApplicationCancellation, Storage, StateWriter, Queue,
                new DownloadCommittedTaskDispatcher(Queue, StateWriter),
                Scheduler,
                new ReadyDownloadRuntimeAvailability(),
                new DownloadTaskFileService(
                    NullLogger<DownloadTaskFileService>.Instance, stateWriter: StateWriter),
                State, Launcher, new ImmediateUiDispatcher());
        }

        public DownloadingItem CreateDownloadingItem(string id, DownloadStatus status)
        {
            return new DownloadingItem
            {
                DownloadBase = new DownloadBase
                {
                    Id = id,
                    Name = id,
                    FilePath = Path.Combine(_directory, id)
                },
                Downloading = new Downloading
                {
                    Id = id,
                    DownloadStatus = status
                }
            };
        }

        public async Task<DownloadedItem> CreateCompletedItemAsync(string id, string key, string fileName)
        {
            var downloading = CreateDownloadingItem(id, DownloadStatus.WaitForDownload);
            downloading.DownloadBase.NeedDownloadContent = key switch
            {
                "media" => DownloadContentSelection.None with { Video = true },
                var subtitle when subtitle.StartsWith("subtitle:", StringComparison.Ordinal) =>
                    DownloadContentSelection.None with { Subtitle = true },
                _ => downloading.DownloadBase.NeedDownloadContent
            };
            await Storage.AddDownloadingAsync(downloading, TestContext.Current.CancellationToken)
                .ConfigureAwait(true);
            var taskId = new DownloadTaskId(id);
            await StateWriter.StartAsync(taskId, TestContext.Current.CancellationToken)
                .ConfigureAwait(true);
            var publishing = new DownloadPublishingArtifact(key, Path.GetFileName(fileName), 0,
                new string('A', 64));
            await StateWriter.BeginPublishingArtifactAsync(taskId, publishing,
                TestContext.Current.CancellationToken).ConfigureAwait(true);
            await StateWriter.RecordPublishedArtifactAsync(
                taskId, publishing, Path.Combine(_directory, fileName),
                TestContext.Current.CancellationToken)
                .ConfigureAwait(true);
            await StateWriter.CompleteAsync(taskId,
                new DownloadCompletion(1, "completed", null), TestContext.Current.CancellationToken)
                .ConfigureAwait(true);
            var page = await Storage.GetDownloadedPageAsync(
                null,
                10,
                TestContext.Current.CancellationToken).ConfigureAwait(true);
            return DownloadTaskProjectionMapper.ToDownloadedItem(
                Assert.Single(page.Items, item => item.Id == taskId));
        }

        public string CreateFile(string name, string contents)
        {
            var path = Path.Combine(_directory, name);
            File.WriteAllText(path, contents);
            return path;
        }

        public void Dispose()
        {
            Coordinator.Dispose();
            ApplicationCancellation.Dispose();
            Staging?.CleanupCurrentSession();
            Storage.Dispose();
            TaskService.Dispose();
            Store.Dispose();
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = _databasePath,
                Mode = SqliteOpenMode.ReadWriteCreate,
                Pooling = true,
                DefaultTimeout = 5
            }.ToString());
            SqliteConnection.ClearPool(connection);
            if (Directory.Exists(_directory))
            {
                Directory.Delete(_directory, recursive: true);
            }
        }
    }

    private sealed class RecordingSchedulerControl : IDownloadSchedulerControl
    {
        public int PauseCount { get; private set; }

        public int ResumeCount { get; private set; }

        public Task PauseAllAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            PauseCount++;
            return Task.CompletedTask;
        }

        public Task ResumeAllAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ResumeCount++;
            return Task.CompletedTask;
        }
    }

    private sealed class BlockingUiDispatcher : IUiDispatcher
    {
        private readonly TaskCompletionSource _invoked =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _secondInvoked =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _invocations;

        public Task Invoked => _invoked.Task;

        public Task SecondInvoked => _secondInvoked.Task;

        public async Task InvokeAsync(Action action)
        {
            ArgumentNullException.ThrowIfNull(action);
            if (Interlocked.Increment(ref _invocations) == 2) _secondInvoked.TrySetResult();
            _invoked.TrySetResult();
            await _release.Task.ConfigureAwait(false);
            action();
        }

        public void Release() => _release.TrySetResult();
    }

    private sealed class RecordingPlatformLauncher : IPlatformLauncher
    {
        public string? OpenedFile { get; private set; }

        public string? OpenedFolder { get; private set; }

        public Task<bool> OpenFileAsync(string path, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            OpenedFile = path;
            return Task.FromResult(true);
        }

        public Task<bool> OpenFolderAsync(string path, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            OpenedFolder = path;
            return Task.FromResult(true);
        }

        public Task<bool> OpenUriAsync(Uri uri, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(true);
        }
    }

    private sealed class RuntimeUnavailableTaskQueue : IDownloadTaskQueue
    {
        public Task EnqueueAsync(
            DownloadTaskId taskId,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new DownloadRuntimeUnavailableException(
                "Synthetic unavailable download runtime.");
        }

        public Task<bool> CancelAsync(DownloadTaskId taskId)
        {
            return Task.FromResult(false);
        }
    }

    private sealed class FirstTimeoutTaskQueue : IDownloadTaskQueue
    {
        public Task EnqueueAsync(
            DownloadTaskId taskId,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        }

        public Task<bool> CancelAsync(DownloadTaskId taskId)
        {
            ArgumentNullException.ThrowIfNull(taskId);
            return taskId.Value == "timeout-first"
                ? Task.FromException<bool>(
                    new TimeoutException("Synthetic active worker cancellation timeout."))
                : Task.FromResult(false);
        }
    }

    private sealed class BlockingCancelTaskQueue : IDownloadTaskQueue
    {
        private readonly int _expectedCount;
        private readonly TaskCompletionSource<bool> _release =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _releaseLast =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _allRequested =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _requestCount;

        public BlockingCancelTaskQueue(int expectedCount)
        {
            _expectedCount = expectedCount;
        }

        public List<DownloadTaskId> Requested { get; } = [];

        public Task AllRequested => _allRequested.Task;

        public Task EnqueueAsync(
            DownloadTaskId taskId,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        }

        public Task<bool> CancelAsync(DownloadTaskId taskId)
        {
            ArgumentNullException.ThrowIfNull(taskId);
            Requested.Add(taskId);
            if (Interlocked.Increment(ref _requestCount) == _expectedCount)
            {
                _allRequested.TrySetResult();
                return _releaseLast.Task;
            }

            return _release.Task;
        }

        public void ReleaseLast() => _releaseLast.TrySetResult(false);

        public void Release()
        {
            ReleaseLast();
            _release.TrySetResult(false);
        }
    }

    private sealed class UnavailableDownloadRuntimeAvailability : IDownloadRuntimeAvailability
    {
        public void EnsureAcceptingTasks()
        {
            throw new DownloadRuntimeUnavailableException(
                "Synthetic unavailable download runtime.");
        }

        public Task<DownloadRuntimeStartupOutcome> WaitForStartupOutcomeAsync(
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(DownloadRuntimeStartupOutcome.Faulted(
                new DownloadRuntimeUnavailableException(
                    "Synthetic unavailable download runtime.")));
        }
    }

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        private readonly ConcurrentQueue<(LogLevel Level, string Message)> _entries = new();
        public IReadOnlyCollection<(LogLevel Level, string Message)> Entries => _entries.ToArray();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => _entries.Enqueue((logLevel, formatter(state, exception)));
    }
}
