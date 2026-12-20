using System;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using DownKyi.Application.Bilibili;
using DownKyi.Core.BiliApi;
using DownKyi.Core.BiliApi.Sign;
using DownKyi.Core.BiliApi.Video;
using DownKyi.Core.BiliApi.VideoStream;
using DownKyi.Domain.Downloads;
using DownKyi.Domain.Results;

namespace DownKyi.Services.Download;

internal sealed class InteractiveDownloadStage
{
    private readonly IBilibiliApiClient _client;
    private readonly IWbiKeyProvider _wbiKeys;
    private readonly DownloadTaskProjectionStore _projections;
    private readonly DownloadPlaybackResolver _playback;
    private readonly DownloadMediaStage _media;
    private readonly MuxStage _mux;
    private readonly DownloadTaskFileService _files;
    private readonly DownloadTaskStateWriter _writer;
    private readonly DownloadCompletionProjector _completion;

    public InteractiveDownloadStage(
        IBilibiliApiClient client, IWbiKeyProvider wbiKeys,
        DownloadTaskProjectionStore projections, DownloadPlaybackResolver playback,
        DownloadMediaStage media, MuxStage mux, DownloadTaskFileService files,
        DownloadTaskStateWriter writer, DownloadCompletionProjector completion)
    {
        _client = client;
        _wbiKeys = wbiKeys;
        _projections = projections;
        _playback = playback;
        _media = media;
        _mux = mux;
        _files = files;
        _writer = writer;
        _completion = completion;
    }

    public async Task<OperationResult<DownloadStageResult>> ExecuteAsync(
        DownloadExecutionContext context, CancellationToken cancellationToken)
    {
        try
        {
            context.EnsureActive(cancellationToken);
            if (!context.NeedsVideo || context.Input.RequestedContent.Danmaku ||
                context.Input.RequestedContent.Subtitle || context.Input.RequestedContent.Cover ||
                context.Input.NfoRequest != null)
            {
                return Failure("互动影片需要选择视频，暂不支持同时下载弹幕、字幕、封面或元数据。");
            }
            if (context.StagingDirectory == null)
            {
                return Failure("互动影片的预处理区不可用。");
            }

            if (!context.PublishedArtifacts.ContainsKey(DownloadTaskFileService.InteractivePackageKey))
            {
                var media = context.Input.Metadata.Media;
                var player = await WbiRequestExecutor.ExecuteAsync(_wbiKeys,
                    (keys, now) => _client.PlayerV2Async(keys, now, media.Avid, media.Bvid,
                        media.Cid, cancellationToken), TimeProvider.System, cancellationToken).ConfigureAwait(false);
                if (player?.Interaction?.GraphVersion is not > 0)
                {
                    return Failure("无法读取互动影片的剧情版本。");
                }
                var graph = await _client.GetInteractiveVideoGraphAsync(media.Bvid,
                    player.Interaction.GraphVersion, media.Cid, cancellationToken).ConfigureAwait(false);
                var package = await InteractivePackageBuilder.BuildAsync(graph, context.StagingDirectory,
                    (cid, destination, token) => DownloadSegmentAsync(context, cid, destination, token),
                    cancellationToken, player.Options?.Is360 == true).ConfigureAwait(false);
                var packageName = Path.GetFileName(context.Input.OutputBasePath) + " - 互动影片-" +
                                  context.Input.StagingToken[..8];
                var namedPackage = Path.Combine(context.StagingDirectory, packageName);
                Directory.Move(package, namedPackage);
                context.MarkArtifactsValidated();
                var result = await _files.PublishInteractivePackageAsync(context, namedPackage, cancellationToken)
                    .ConfigureAwait(false);
                if (!result.IsSuccess)
                {
                    return Failure(result.Error?.Message ?? "互动影片无法交付。");
                }
            }

            var completion = FinalizeStage.CreateCompletionSummary(
                _projections.GetRequiredSnapshot(context.TaskId).Transfer.MaximumBytesPerSecond, TimeProvider.System);
            var completed = await _writer.CompleteAsync(context.TaskId, completion, cancellationToken).ConfigureAwait(false);
            try
            {
                await _completion.ProjectAsync(context, completed).ConfigureAwait(false);
            }
            finally
            {
                await _files.CleanupStagingAsync(completed).ConfigureAwait(false);
            }
            return DownloadStageResult.Success(nameof(InteractiveDownloadStage));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (DownloadPausedException)
        {
            throw;
        }
        catch (OperationCanceledException) when (
            _projections.GetRequiredSnapshot(context.TaskId).Phase == DownloadPhase.Downloading)
        {
            return Failure("读取互动影片超时。");
        }
        catch (AggregateException exception) when (exception.InnerExceptions.Count == 2 &&
                                                   exception.InnerExceptions[1] is IOException or UnauthorizedAccessException)
        {
            return Failure("互动影片处理失败，预处理文件无法清理。");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
                                           HttpRequestException or BilibiliApiResponseException or
                                           NotSupportedException or InvalidOperationException or
                                           ArgumentException or TimeoutException or Newtonsoft.Json.JsonException)
        {
            return Failure(exception switch
            {
                NotSupportedException => "此互动影片包含暂不支持的剧情功能。",
                BilibiliApiResponseException => "无法读取互动影片的完整剧情。",
                HttpRequestException or TimeoutException => "读取互动影片时发生网络错误。",
                IOException or UnauthorizedAccessException => "互动影片的文件处理失败。",
                _ => "互动影片片段处理失败。"
            });
        }
    }

    private async Task DownloadSegmentAsync(
        DownloadExecutionContext parent, long cid, string destination, CancellationToken cancellationToken)
    {
        var snapshot = _projections.GetRequiredSnapshot(parent.TaskId);
        var identity = parent.Input.Metadata.Media with { Cid = cid };
        var input = parent.Input with
        {
            Metadata = parent.Input.Metadata with { Media = identity },
            StreamType = PlayStreamType.Video,
            TransferFiles = snapshot.Plan.TransferFiles,
            CompletedTransferKeys = snapshot.Transfer.CompletedFileKeys,
            OutputBasePath = Path.Combine(parent.StagingDirectory!, $"interactive-segment-{cid}")
        };
        var child = new DownloadExecutionContext(parent.TaskId, input, (_, token) => parent.EnsureActive(token))
        {
            IsInteractiveSegment = true,
            StagingDirectory = parent.StagingDirectory,
            DownloadDirectory = parent.StagingDirectory
        };
        ResolvePlaybackStage.RestoreCompletedDashTransfers(child);
        var playback = await _playback.ResolveAsync(child, cancellationToken).ConfigureAwait(false);
        if (!playback.TryGetValue(out var playUrl))
        {
            throw new InvalidOperationException(playback.Error?.UserDetail ?? "无法读取互动影片片段。");
        }
        child.PlayUrl = playUrl;
        var download = await _media.ExecuteAsync(child, cancellationToken).ConfigureAwait(false);
        if (!download.IsSuccess)
        {
            throw new InvalidOperationException(download.Error?.UserDetail ?? "互动影片片段下载失败。");
        }
        var muxed = await _mux.ExecuteAsync(child, cancellationToken).ConfigureAwait(false);
        if (!muxed.IsSuccess || child.OutputMedia == null)
        {
            throw new InvalidOperationException(muxed.Error?.UserDetail ?? "互动影片片段合成失败。");
        }
        File.Move(child.OutputMedia, destination, overwrite: false);
    }

    private static OperationResult<DownloadStageResult> Failure(string message) =>
        OperationResult.Failure<DownloadStageResult>(new OperationError(
            "download.interactive.failed", message, OperationErrorKind.Validation)
        { UserDetail = message });
}
