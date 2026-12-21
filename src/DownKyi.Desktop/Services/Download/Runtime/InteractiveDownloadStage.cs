using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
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
    private readonly InteractivePackageExtras _extras;

    public InteractiveDownloadStage(
        IBilibiliApiClient client, IWbiKeyProvider wbiKeys,
        DownloadTaskProjectionStore projections, DownloadPlaybackResolver playback,
        DownloadMediaStage media, MuxStage mux, DownloadTaskFileService files,
        DownloadTaskStateWriter writer, DownloadCompletionProjector completion,
        DownloadArtifactWriter artifactWriter)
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
        _extras = new InteractivePackageExtras(artifactWriter);
    }

    public async Task<OperationResult<DownloadStageResult>> ExecuteAsync(
        DownloadExecutionContext context, CancellationToken cancellationToken)
    {
        try
        {
            context.EnsureActive(cancellationToken);
            if (!context.NeedsVideo)
            {
                return Failure("互动影片需要选择视频。");
            }
            if (context.StagingDirectory == null)
            {
                return Failure("互动影片的预处理区不可用。");
            }

            if (!context.PublishedArtifacts.ContainsKey(DownloadTaskFileService.InteractivePackageKey))
            {
                var packageName = Path.GetFileName(context.Input.OutputBasePath) + " - 互动影片-" +
                                  context.Input.StagingToken[..8];
                var namedPackage = Path.Combine(context.StagingDirectory, packageName);
                if (!Directory.Exists(namedPackage))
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
                    var packageResult = await InteractivePackageBuilder.BuildAsync(graph, context.StagingDirectory,
                        (cid, destination, token) => DownloadSegmentAsync(context, cid, destination, token),
                        cancellationToken, player.Options?.Is360 == true).ConfigureAwait(false);
                    if (!packageResult.TryGetValue(out var package))
                    {
                        return OperationResult.Failure<DownloadStageResult>(packageResult.Error!);
                    }
                    try
                    {
                        var extras = await _extras.DownloadAsync(context, graph, package, cancellationToken).ConfigureAwait(false);
                        if (!extras.TryGetValue(out var assets))
                            return OperationResult.Failure<DownloadStageResult>(extras.Error!);
                        var mediaPaths = graph.Nodes.Values.Select(node => node.Cid).Distinct().ToDictionary(
                            cid => cid, cid => $"videos/{cid.ToString(CultureInfo.InvariantCulture)}.mp4");
                        var html = InteractiveVideoPlayer.CreateHtml(graph, mediaPaths, player.Options?.Is360 == true, assets);
                        await File.WriteAllTextAsync(Path.Combine(package, "index.html"), html,
                            new UTF8Encoding(false), cancellationToken).ConfigureAwait(false);
                        Directory.Move(package, namedPackage);
                    }
                    finally
                    {
                        if (Directory.Exists(package)) Directory.Delete(package, recursive: true);
                    }
                }

                context.MarkArtifactsValidated();
                var result = await _files.PublishInteractivePackageAsync(context, namedPackage, cancellationToken)
                    .ConfigureAwait(false);
                if (!result.IsSuccess)
                {
                    return OperationResult.Failure<DownloadStageResult>(result.Error ?? OperationError.Unexpected(
                        "download.interactive.publish", "互动影片无法交付。"));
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
            return Failure("读取互动影片超时。", OperationErrorKind.Network);
        }
        catch (AggregateException exception) when (exception.InnerExceptions.Count == 2 &&
                                                   exception.InnerExceptions[1] is IOException or UnauthorizedAccessException)
        {
            return Failure("互动影片处理失败，预处理文件无法清理。", OperationErrorKind.Unexpected);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
                                           HttpRequestException or BilibiliApiResponseException or
                                           NotSupportedException or InvalidOperationException or
                                           ArgumentException or TimeoutException or Newtonsoft.Json.JsonException or
                                           System.Xml.XmlException)
        {
            return Failure(exception switch
            {
                NotSupportedException => "此互动影片包含暂不支持的剧情功能。",
                BilibiliApiResponseException => "无法读取互动影片的完整剧情。",
                HttpRequestException or TimeoutException => "读取互动影片时发生网络错误。",
                IOException or UnauthorizedAccessException => "互动影片的文件处理失败。",
                _ => "互动影片片段处理失败。"
            }, exception switch
            {
                HttpRequestException or TimeoutException => OperationErrorKind.Network,
                NotSupportedException or ArgumentException or Newtonsoft.Json.JsonException or System.Xml.XmlException => OperationErrorKind.Validation,
                _ => OperationErrorKind.Unexpected
            });
        }
    }

    private async Task<OperationResult> DownloadSegmentAsync(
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
        if (child.NeedsPendingMedia)
        {
            var playback = await _playback.ResolveAsync(child, cancellationToken).ConfigureAwait(false);
            if (!playback.TryGetValue(out var playUrl))
            {
                return OperationResult.Failure(playback.Error ?? OperationError.Unexpected(
                    "download.interactive.playback", "无法读取互动影片片段。"));
            }
            child.PlayUrl = playUrl;
        }
        var download = await _media.ExecuteAsync(child, cancellationToken).ConfigureAwait(false);
        if (!download.IsSuccess)
        {
            return OperationResult.Failure(download.Error ?? OperationError.Unexpected(
                "download.interactive.media", "互动影片片段下载失败。"));
        }
        var muxed = await _mux.ExecuteAsync(child, cancellationToken).ConfigureAwait(false);
        if (!muxed.IsSuccess || child.OutputMedia == null)
        {
            return OperationResult.Failure(muxed.Error ?? OperationError.Unexpected(
                "download.interactive.mux", "互动影片片段合成失败。"));
        }
        File.Move(child.OutputMedia, destination, overwrite: false);
        return OperationResult.Success();
    }

    private static OperationResult<DownloadStageResult> Failure(
        string message, OperationErrorKind kind = OperationErrorKind.Validation) =>
        OperationResult.Failure<DownloadStageResult>(new OperationError(
            "download.interactive.failed", message, kind)
        { UserDetail = message });

}
