using System.Globalization;
using System.Net.Http;
using DownKyi.Application.Bilibili;
using DownKyi.Core.BiliApi;
using DownKyi.Core.BiliApi.Sign;
using DownKyi.Core.BiliApi.Video;
using DownKyi.Core.BiliApi.VideoStream;
using DownKyi.Core.BiliApi.VideoStream.Models;
using DownKyi.Domain.Downloads;
using DownKyi.Domain.Results;
using DownKyi.Utils;

namespace DownKyi.Services.Download;

internal sealed class InteractiveDownloadStage(
    IBilibiliApiClient client,
    IWbiKeyProvider wbiKeys,
    IReadOnlyList<IDownloadPipelineStage> segmentStages,
    DownloadArtifactsStage artifacts) : IDownloadPipelineStage
{
    public string Name => nameof(InteractiveDownloadStage);

    public async Task<OperationResult<DownloadStageResult>> ExecuteAsync(
        DownloadExecutionContext context, CancellationToken cancellationToken)
    {
        context.EnsureActive(cancellationToken);
        if (!context.NeedsVideo || context.StagingDirectory == null)
        {
            return Failure("互动影片需要选择视频并启用预处理区。");
        }

        const string key = DownloadArtifactIdentity.InteractivePackageKey;
        if (context.PublishedArtifacts.TryGetValue(key, out var published))
        {
            context.ValidatedOutput = DownloadActionExecutionSummary.InteractivePackage(published, alreadyPublished: true);
            return DownloadStageResult.Success(Name);
        }

        var name = OutputFileName.AppendSuffix(
            Path.GetFileName(context.Input.OutputBasePath), " - 互动影片-" + context.Input.StagingToken[..8]);
        var package = Path.Combine(context.StagingDirectory, name);
        try
        {
            if (!Directory.Exists(package))
            {
                var result = await BuildPackageAsync(context, cancellationToken).ConfigureAwait(false);
                if (!result.TryGetValue(out var temporary))
                {
                    return OperationResult.Failure<DownloadStageResult>(result.Error!);
                }

                Directory.Move(temporary, package);
            }

            context.ValidatedOutput = DownloadActionExecutionSummary.InteractivePackage(package, alreadyPublished: false);
            return context.ValidatedOutput == null
                ? Failure("互动影片播放页无效或剧情片段不完整。")
                : DownloadStageResult.Success(Name);
        }
        catch (OperationCanceledException exception) when (exception is not DownloadPausedException)
        {
            context.EnsureActive(cancellationToken);
            return Failure("读取互动影片超时。", OperationErrorKind.Network);
        }
        catch (AggregateException exception) when (exception.InnerExceptions.Count == 2 &&
            exception.InnerExceptions[1] is IOException or UnauthorizedAccessException)
        {
            return Failure("互动影片处理失败，预处理文件无法清理。", OperationErrorKind.Unexpected);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
            HttpRequestException or BilibiliApiResponseException or NotSupportedException or
            InvalidOperationException or ArgumentException or TimeoutException or Newtonsoft.Json.JsonException)
        {
            return exception switch
            {
                NotSupportedException => Failure("此互动影片包含暂不支持的剧情功能。"),
                BilibiliApiResponseException => Failure("无法读取互动影片的完整剧情。", OperationErrorKind.Unexpected),
                HttpRequestException or TimeoutException => Failure("读取互动影片时发生网络错误。", OperationErrorKind.Network),
                IOException or UnauthorizedAccessException => Failure("互动影片的文件处理失败。", OperationErrorKind.Unexpected),
                InvalidOperationException => Failure("互动影片片段处理失败。", OperationErrorKind.Unexpected),
                _ => Failure("互动影片片段处理失败。")
            };
        }
    }

    private async Task<OperationResult<string>> BuildPackageAsync(
        DownloadExecutionContext context, CancellationToken cancellationToken)
    {
        var input = context.Input;
        var media = input.Metadata.Media;
        var player = await WbiRequestExecutor.ExecuteAsync(wbiKeys,
            (keys, now) => client.PlayerV2Async(keys, now, media.Avid, media.Bvid, media.Cid, cancellationToken),
            TimeProvider.System, cancellationToken).ConfigureAwait(false);
        if (player?.Interaction?.GraphVersion is not > 0)
        {
            return OperationResult.Failure<string>(Error("无法读取互动影片的剧情版本。", OperationErrorKind.Validation));
        }

        var graph = await client.GetInteractiveVideoGraphAsync(media.Bvid, player.Interaction.GraphVersion,
            media.Cid, cancellationToken).ConfigureAwait(false);
        var extras = new DownloadExecutionContext(context.TaskId, input with
        {
            RequestedContent = DownloadContentSelection.None with { Cover = context.NeedsCover },
            OutputBasePath = Path.Combine(context.StagingDirectory!, "video")
        }, (_, token) => context.EnsureActive(token))
        {
            StagingDirectory = context.StagingDirectory
        };
        var result = await artifacts.ExecuteAsync(extras, cancellationToken).ConfigureAwait(false);
        if (!result.IsSuccess)
        {
            return OperationResult.Failure<string>(result.Error!);
        }

        var first = input.RequestedContent with { Cover = false };
        var remaining = GetSegmentSelection(first, player);
        return await InteractivePackageBuilder.BuildAsync(graph, context.StagingDirectory!,
            (cid, destination, token) => DownloadSegmentAsync(context, cid, destination,
                cid == media.Cid ? first : remaining, cid == media.Cid ? player : null, token),
            cancellationToken, player.Options?.Is360 == true, extras.GetPreferredUsableCoverFile(),
            extras.UnpublishedArtifacts.GetValueOrDefault("nfo")).ConfigureAwait(false);
    }

    private static DownloadContentSelection GetSegmentSelection(DownloadContentSelection content, PlayerV2 player)
    {
        if (content.SelectedSubtitleTrackIds is not { Length: > 0 } selected)
        {
            return content;
        }

        var defaultId = content.DefaultSubtitleTrackId ?? selected[0];
        var source = player.Subtitle?.Subtitles?.FirstOrDefault(track => track.Id == defaultId);
        return content with
        {
            SelectedSubtitleTrackIds = null,
            DefaultSubtitleTrackId = null,
            PreferredSubtitleLanguage = source == null ? content.PreferredSubtitleLanguage
                : SubtitleTrackSelector.GetLanguagePreference(source.Lan),
            PreferredSubtitleType = source?.Type == 1 ? SubtitleTypePreference.Ai : SubtitleTypePreference.Standard
        };
    }

    private async Task<OperationResult<InteractiveSegmentAssets>> DownloadSegmentAsync(
        DownloadExecutionContext parent, long cid, string destination, DownloadContentSelection content,
        PlayerV2? player, CancellationToken cancellationToken)
    {
        var input = parent.Input;
        var media = input.Metadata.Media;
        var name = cid.ToString(CultureInfo.InvariantCulture);
        var segment = new DownloadExecutionContext(parent.TaskId, input with
        {
            Metadata = input.Metadata with { Media = media with { Cid = cid } },
            RequestedContent = content,
            OutputBasePath = Path.Combine(parent.StagingDirectory!, name),
            NfoRequest = null
        }, (_, token) => parent.EnsureActive(token))
        {
            StagingDirectory = parent.StagingDirectory,
            TransferKeyPrefix = $"interactive-{name}-",
            Player = player
        };
        var (result, _) = await DownloadPipeline.ExecuteStagesAsync(segmentStages, segment, cancellationToken)
            .ConfigureAwait(false);
        if (!result.IsSuccess)
        {
            return OperationResult.Failure<InteractiveSegmentAssets>(result.Error!);
        }

        var subtitle = segment.DefaultSubtitleFile == null ? null
            : await File.ReadAllTextAsync(segment.DefaultSubtitleFile, cancellationToken).ConfigureAwait(false);
        var directory = Path.GetDirectoryName(destination)!;
        foreach (var artifact in segment.ValidatedOutput!.Artifacts)
        {
            File.Move(artifact.Path, Path.Combine(directory, Path.GetFileName(artifact.Path)));
        }

        return OperationResult.Success(new InteractiveSegmentAssets(subtitle, segment.PlayerDanmaku));
    }

    private static OperationResult<DownloadStageResult> Failure(
        string message, OperationErrorKind kind = OperationErrorKind.Validation) =>
        OperationResult.Failure<DownloadStageResult>(Error(message, kind));

    private static OperationError Error(string message, OperationErrorKind kind) =>
        new("download.interactive.failed", message, kind) { UserDetail = message };
}
