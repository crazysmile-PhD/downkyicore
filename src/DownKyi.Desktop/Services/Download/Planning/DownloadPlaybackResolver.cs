using System;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using DownKyi.Application.Bilibili;
using DownKyi.Core.BiliApi;
using DownKyi.Core.BiliApi.BiliUtils;
using DownKyi.Core.BiliApi.Sign;
using DownKyi.Core.BiliApi.VideoStream;
using DownKyi.Core.BiliApi.VideoStream.Models;
using DownKyi.Domain.Downloads;
using DownKyi.Domain.Results;
using DownKyi.Utils;

namespace DownKyi.Services.Download;

internal sealed class DownloadPlaybackResolver
{
    private readonly IWbiKeyProvider _wbiKeyProvider;
    private readonly TimeProvider _timeProvider;
    private readonly IBilibiliApiClient _client;

    public DownloadPlaybackResolver(
        IWbiKeyProvider wbiKeyProvider,
        TimeProvider timeProvider,
        IBilibiliApiClient client)
    {
        _wbiKeyProvider = wbiKeyProvider ?? throw new ArgumentNullException(nameof(wbiKeyProvider));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _client = client ?? throw new ArgumentNullException(nameof(client));
    }

    public async Task<OperationResult<PlayUrl>> ResolveAsync(
        DownloadExecutionContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var input = context.Input;
        var media = input.Metadata.Media;
        var selection = new FinalizedPlaybackSelection(
            input.Metadata.Resolution.Id,
            context.NeedsPendingVideo
                ? ResolveVideoCodecId(input.Metadata.VideoCodecName)
                : null,
            context.NeedsPendingAudio
            && input.RequestedContent.MediaKind == DownloadMediaKind.Dash
                ? input.Metadata.AudioCodec.Id
                : null,
            input.RequestedContent.MediaKind switch
            {
                DownloadMediaKind.Dash => PlayUrlStreamKind.Dash,
                DownloadMediaKind.Durl => PlayUrlStreamKind.Durl,
                _ => null
            },
            context.NeedsPendingVideo);
        PlayUrl? playUrl;
        try
        {
            var playbackStreamType = input.StreamType == PlayStreamType.Bangumi
                                     && media.EpisodeId == -1
                ? PlayStreamType.Video
                : input.StreamType;
            playUrl = await (playbackStreamType switch
            {
                PlayStreamType.Video when context.IsInteractiveSegment => WbiRequestExecutor.ExecuteAsync(
                    _wbiKeyProvider,
                    (keys, unixTimeSeconds) => _client.GetInteractiveVideoFinalizedPlaybackAsync(
                        keys, unixTimeSeconds, media.Avid, media.Bvid, media.Cid, selection,
                        cancellationToken: cancellationToken),
                    _timeProvider,
                    cancellationToken),
                PlayStreamType.Video => WbiRequestExecutor.ExecuteAsync(
                    _wbiKeyProvider,
                    (keys, unixTimeSeconds) => _client.GetVideoFinalizedPlaybackAsync(
                        keys,
                        unixTimeSeconds,
                        media.Avid,
                        media.Bvid,
                        media.Cid,
                        media.Page,
                        selection,
                        cancellationToken: cancellationToken),
                    _timeProvider,
                    cancellationToken),
                PlayStreamType.Bangumi => _client.GetBangumiFinalizedPlaybackAsync(
                    media.Avid,
                    media.Bvid,
                    media.Cid,
                    media.EpisodeId,
                    selection,
                    cancellationToken: cancellationToken),
                PlayStreamType.Cheese => _client.GetCheeseFinalizedPlaybackAsync(
                    media.Avid,
                    media.Bvid,
                    media.Cid,
                    media.EpisodeId,
                    selection,
                    cancellationToken: cancellationToken),
                _ => Task.FromResult<PlayUrl?>(null)
            }).ConfigureAwait(false);
        }
        catch (PlaybackUnavailableException exception)
        {
            return OperationResult.Failure<PlayUrl>(
                DownloadMediaContract.SelectionUnavailable(exception.Message));
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested &&
            exception is HttpRequestException or IOException or TimeoutException or OperationCanceledException or BilibiliApiResponseException)
        {
            var detail = exception is BilibiliApiResponseException { Code: null }
                ? InvalidPlaybackResponse()
                : DownloadDiagnosticLogger.DescribeFailure(exception)!;
            return OperationResult.Failure<PlayUrl>(
                new OperationError("download.resolve.playback", detail) { UserDetail = detail });
        }

        if (playUrl == null)
        {
            var detail = InvalidPlaybackResponse();
            return OperationResult.Failure<PlayUrl>(new OperationError("download.resolve.playback", detail) { UserDetail = detail });
        }

        var contractFailure = DownloadMediaContract.Validate(context, playUrl);
        return contractFailure == null
            ? OperationResult.Success(playUrl)
            : OperationResult.Failure<PlayUrl>(contractFailure);
    }

    private static string InvalidPlaybackResponse() =>
        DictionaryResource.GetString("DownloadUnavailableReasonInvalidResponse", "Bilibili returned incomplete or unrecognized video data.");

    private static int? ResolveVideoCodecId(string codecName)
    {
        return PlaybackQualityCatalog.GetCodecIds()
            .FirstOrDefault(codec => string.Equals(
                codec.Name,
                codecName,
                StringComparison.Ordinal))
            ?.Id;
    }
}
