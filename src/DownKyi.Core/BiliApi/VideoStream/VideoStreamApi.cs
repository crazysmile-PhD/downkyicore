using System.Text.RegularExpressions;
using DownKyi.Application.Bilibili;
using DownKyi.Core.BiliApi.BiliUtils;
using DownKyi.Core.BiliApi.Sign;
using DownKyi.Core.BiliApi.VideoStream.Models;
using Newtonsoft.Json;

namespace DownKyi.Core.BiliApi.VideoStream;

public static partial class VideoStreamApi
{
    private const int BangumiFnval = 4048;
    private const int BangumiRestoredFnval = 12240;

    internal enum PlayUrlPayloadField
    {
        Data,
        Result
    }

    public static Task<PlayUrl?> GetVideoPlayUrlAsync(
        this IBilibiliApiClient client,
        WbiKeys keys,
        long unixTimeSeconds,
        long avid,
        string bvid,
        long cid,
        int quality = 125,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(keys);
        var parameters = new Dictionary<string, object?>
        {
            { "fourk", 1 },
            { "fnver", 0 },
            { "fnval", 4048 },
            { "cid", cid },
            { "qn", quality },
        };

        if (bvid != null)
        {
            parameters.Add("bvid", bvid);
        }
        else if (avid > -1)
        {
            parameters.Add("aid", avid);
        }
        else
        {
            return Task.FromResult<PlayUrl?>(null);
        }

        var query = WbiSign.ParametersToQuery(WbiSign.EncodeWbi(
            parameters,
            keys.ImgKey,
            keys.SubKey,
            unixTimeSeconds));
        var url = $"https://api.bilibili.com/x/player/wbi/playurl?{query}";

        return GetPlayUrlAsync(
            client,
            url,
            PlayUrlPayloadField.Data,
            nameof(GetVideoPlayUrlAsync),
            cancellationToken);
    }

    public static async Task<PlayUrl?> GetVideoPlaybackDiscoveryAsync(
        this IBilibiliApiClient client,
        IWbiKeyProvider keyProvider,
        TimeProvider timeProvider,
        long avid,
        string bvid,
        long cid,
        int page,
        PlaybackDiscoveryRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(keyProvider);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(request);
        var webpage = await TryGetVideoWebPageAsync(
            client,
            avid,
            bvid,
            page,
            cancellationToken).ConfigureAwait(false);

        var webpageAvailability = webpage is null ? null : PlayUrlAvailability.From(webpage);
        if (webpageAvailability is not null && !request.NeedsApiSupplement(webpageAvailability))
        {
            return webpage;
        }

        var probeQuality = request.GetProbeQuality(webpageAvailability);
        var orderedProbe = request.GetNextOrderedVideoProbe(webpageAvailability) == probeQuality;
        PlayUrl? api = null;
        try
        {
            api = await WbiRequestExecutor.ExecuteAsync(
                keyProvider,
                (keys, unixTimeSeconds) => client.GetVideoPlayUrlAsync(
                    keys,
                    unixTimeSeconds,
                    avid,
                    bvid,
                    cid,
                    probeQuality,
                    cancellationToken),
                timeProvider,
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (webpage != null
            && !orderedProbe
            && probeQuality != PlaybackQualityCatalog.LargeViewQuality &&
            IsRecoverableSupplementFailure(exception, cancellationToken))
        {
            return await CompleteVideoDiscoveryAsync(
                client, keyProvider, timeProvider, avid, bvid, cid, request,
                webpage, supplement: null, probeQuality, probeSucceeded: false, cancellationToken).ConfigureAwait(false);
        }

        var primary = webpage ?? api;
        if (primary is null)
        {
            return null;
        }

        return await CompleteVideoDiscoveryAsync(
            client, keyProvider, timeProvider, avid, bvid, cid, request,
            primary, webpage is null ? null : api, probeQuality, api is not null, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<PlayUrl> CompleteVideoDiscoveryAsync(
        IBilibiliApiClient client,
        IWbiKeyProvider keyProvider,
        TimeProvider timeProvider,
        long avid,
        string bvid,
        long cid,
        PlaybackDiscoveryRequest request,
        PlayUrl primary,
        PlayUrl? supplement,
        int probeQuality,
        bool probeSucceeded,
        CancellationToken cancellationToken)
    {
        var availability = PlayUrlAvailability.Combine(primary, supplement);
        if (probeSucceeded)
        {
            availability = availability.WithVideoQualityProbe(probeQuality);
        }

        while (request.GetNextOrderedVideoProbe(availability) is { } nextQuality)
        {
            var additional = await WbiRequestExecutor.ExecuteAsync(
                keyProvider,
                (keys, unixTimeSeconds) => client.GetVideoPlayUrlAsync(
                    keys, unixTimeSeconds, avid, bvid, cid, nextQuality, cancellationToken),
                timeProvider,
                cancellationToken).ConfigureAwait(false)
                ?? throw new PlaybackResourceUnavailableException(nameof(GetVideoPlaybackDiscoveryAsync));
            availability = PlayUrlAvailability.Combine(availability, PlayUrlAvailability.From(additional))
                .WithVideoQualityProbe(nextQuality);
        }

        if (request.NeedsLargeViewFallbackProbe(availability, probeQuality))
        {
            var largeView = await WbiRequestExecutor.ExecuteAsync(
                keyProvider,
                (keys, unixTimeSeconds) => client.GetVideoPlayUrlAsync(
                    keys, unixTimeSeconds, avid, bvid, cid,
                    PlaybackQualityCatalog.LargeViewQuality, cancellationToken),
                timeProvider,
                cancellationToken).ConfigureAwait(false)
                ?? throw new PlaybackResourceUnavailableException(nameof(GetVideoPlaybackDiscoveryAsync));
            availability = PlayUrlAvailability.Combine(availability, PlayUrlAvailability.From(largeView))
                .WithVideoQualityProbe(PlaybackQualityCatalog.LargeViewQuality);
        }

        if (request.NeedsMaximumAudioProbe(availability))
        {
            var audio = await WbiRequestExecutor.ExecuteAsync(
                keyProvider,
                (keys, unixTimeSeconds) => client.GetVideoPlayUrlAsync(
                    keys, unixTimeSeconds, avid, bvid, cid,
                    PlaybackQualityCatalog.MaximumProbeQuality, cancellationToken),
                timeProvider,
                cancellationToken).ConfigureAwait(false)
                ?? throw new PlaybackResourceUnavailableException(nameof(GetVideoPlaybackDiscoveryAsync));
            availability = PlayUrlAvailability.Combine(availability, PlayUrlAvailability.From(audio))
                .WithVideoQualityProbe(PlaybackQualityCatalog.MaximumProbeQuality);
        }

        primary.Availability = availability;
        return primary;
    }

    public static async Task<PlayUrl?> GetVideoFinalizedPlaybackAsync(
        this IBilibiliApiClient client,
        WbiKeys keys,
        long unixTimeSeconds,
        long avid,
        string bvid,
        long cid,
        int page,
        FinalizedPlaybackSelection selection,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(selection);
        if (!selection.IsActionable)
        {
            throw SelectionUnavailable(selection);
        }

        var webpage = await TryGetVideoWebPageAsync(
            client,
            avid,
            bvid,
            page,
            cancellationToken).ConfigureAwait(false);
        if (webpage is not null && FinalizedPlaybackResolver.TrySelect(
                webpage,
                supplement: null,
                selection,
                out var selectedWebpage))
        {
            return selectedWebpage;
        }

        var api = await client.GetVideoPlayUrlAsync(
            keys,
            unixTimeSeconds,
            avid,
            bvid,
            cid,
            selection.ProbeQuality,
            cancellationToken).ConfigureAwait(false);
        var primary = webpage ?? api;
        if (primary is null)
        {
            return null;
        }

        PlayUrl[] sources = webpage is null || api is null ? [primary] : [webpage, api];
        var supplemented = await SupplementFinalizedAudioAsync(
            sources,
            selection,
            quality => client.GetVideoPlayUrlAsync(
                keys, unixTimeSeconds, avid, bvid, cid, quality, cancellationToken)).ConfigureAwait(false);

        return FinalizedPlaybackResolver.TrySelect(supplemented, selection, out var selected)
            ? selected
            : throw SelectionUnavailable(selection);
    }

    public static async Task<PlayUrl?> GetInteractiveVideoFinalizedPlaybackAsync(
        this IBilibiliApiClient client,
        WbiKeys keys,
        long unixTimeSeconds,
        long avid,
        string bvid,
        long cid,
        FinalizedPlaybackSelection selection,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(selection);
        if (!selection.IsActionable)
        {
            throw SelectionUnavailable(selection);
        }

        var api = await client.GetVideoPlayUrlAsync(
            keys, unixTimeSeconds, avid, bvid, cid, selection.ProbeQuality, cancellationToken)
            .ConfigureAwait(false);
        if (api == null)
        {
            return null;
        }

        var supplemented = await SupplementFinalizedAudioAsync(
            [api], selection,
            quality => client.GetVideoPlayUrlAsync(
                keys, unixTimeSeconds, avid, bvid, cid, quality, cancellationToken)).ConfigureAwait(false);
        return FinalizedPlaybackResolver.TrySelect(supplemented, selection, out var selected)
            ? selected
            : throw SelectionUnavailable(selection);
    }

    internal static string BuildVideoPlayPageUrl(long avid, string bvid, int p)
    {
        const string baseUrl = "https://www.bilibili.com/video";
        if (!string.IsNullOrEmpty(bvid))
        {
            return $"{baseUrl}/{bvid}/?p={p}";
        }

        if (avid > -1)
        {
            return $"{baseUrl}/av{avid}/?p={p}";
        }

        return baseUrl;
    }

    private static async Task<PlayUrl?> TryGetVideoWebPageAsync(
        IBilibiliApiClient client,
        long avid,
        string bvid,
        int page,
        CancellationToken cancellationToken)
    {
        try
        {
            return await GetPlayUrlWebPageAsync(
                client,
                BuildVideoPlayPageUrl(avid, bvid, page),
                cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException)
        {
            return null;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    public static Task<PlayUrl?> GetBangumiPlaybackDiscoveryAsync(
        this IBilibiliApiClient client,
        long avid,
        string bvid,
        long cid,
        long episodeId,
        PlaybackDiscoveryRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return GetBangumiPlaybackCoreAsync(
            client,
            avid,
            bvid,
            cid,
            episodeId,
            request,
            selection: null,
            cancellationToken);
    }

    public static Task<PlayUrl?> GetBangumiPlayUrlAsync(
        this IBilibiliApiClient client,
        long avid,
        string bvid,
        long cid,
        long episodeId,
        int quality = PlaybackQualityCatalog.MaximumProbeQuality,
        int? videoCodecId = null,
        int? audioId = null,
        PlayUrlStreamKind? streamKind = null,
        bool requireVideo = true,
        CancellationToken cancellationToken = default)
    {
        return GetBangumiPlaybackCoreAsync(
            client,
            avid,
            bvid,
            cid,
            episodeId,
            discoveryRequest: null,
            new FinalizedPlaybackSelection(quality, videoCodecId, audioId, streamKind, requireVideo),
            cancellationToken);
    }

    public static Task<PlayUrl?> GetBangumiFinalizedPlaybackAsync(
        this IBilibiliApiClient client,
        long avid,
        string bvid,
        long cid,
        long episodeId,
        FinalizedPlaybackSelection selection,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(selection);
        if (!selection.IsActionable)
        {
            throw SelectionUnavailable(selection);
        }

        return GetBangumiPlaybackCoreAsync(
            client,
            avid,
            bvid,
            cid,
            episodeId,
            discoveryRequest: null,
            selection,
            cancellationToken);
    }

    private static async Task<PlayUrl?> GetBangumiPlaybackCoreAsync(
        IBilibiliApiClient client,
        long avid,
        string bvid,
        long cid,
        long episodeId,
        PlaybackDiscoveryRequest? discoveryRequest,
        FinalizedPlaybackSelection? selection,
        CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(episodeId);
        var quality = GetBangumiProbeQuality(discoveryRequest, selection, availability: null);
        if (selection is { RequireVideo: false, AudioId: null })
        {
            throw SelectionUnavailable(selection);
        }

        var referer = BuildBangumiPlayPageUrl(episodeId);
        var apiFallbackReason = "embedded-playback-unavailable";
        PlayUrl? embeddedPlayUrl = null;
        string? embeddedPlayDetail = null;
        try
        {
            var webpage = await BiliApiRequest.RequestTextAsync(
                client,
                referer,
                referer,
                nameof(GetBangumiPlayUrlAsync),
                "GetBangumiPlayPage()",
                cancellationToken: cancellationToken).ConfigureAwait(false);
            if (!BangumiPlaybackResolver.TryParseEmbeddedPayload(
                    webpage,
                    nameof(GetBangumiPlayUrlAsync),
                    out embeddedPlayUrl,
                    out embeddedPlayDetail))
            {
                apiFallbackReason = "embedded-playback-unavailable";
            }
            else
            {
                PlaybackSourceProvenance.Mark(
                    embeddedPlayUrl,
                    PlayUrlResolutionSource.WebPage);
                var embeddedAvailability = PlayUrlAvailability.From(embeddedPlayUrl);
                quality = GetBangumiProbeQuality(discoveryRequest, selection, embeddedAvailability);
                var requireVideo = discoveryRequest?.RequireVideo ?? selection!.RequireVideo;
                var hasUsableEmbeddedPlayback = requireVideo
                    ? embeddedAvailability.Video.Count > 0
                    : embeddedAvailability.Audio.Count > 0;
                if (discoveryRequest is not null
                    && hasUsableEmbeddedPlayback
                    && !discoveryRequest.NeedsApiSupplement(embeddedAvailability))
                {
                    return CompleteBangumiPlayback(
                        embeddedPlayUrl,
                        supplement: null,
                        selection,
                        quality,
                        embeddedPlayDetail,
                        PlayUrlResolutionSource.WebPage,
                        "embedded-availability-selected");
                }

                if (selection is not null
                    && FinalizedPlaybackResolver.TrySelect(
                        embeddedPlayUrl,
                        supplement: null,
                        selection,
                        out var selectedEmbeddedPlayUrl))
                {
                    return AttachBangumiDiagnostics(
                        selectedEmbeddedPlayUrl!,
                        quality,
                        embeddedPlayDetail,
                        PlayUrlResolutionSource.WebPage,
                        "embedded-playback-selected",
                        [PlayUrlProtectionDiagnostics.From(embeddedPlayUrl, PlayUrlResolutionSource.WebPage)]);
                }

                apiFallbackReason = hasUsableEmbeddedPlayback
                    ? "embedded-playback-selection-unavailable"
                    : "embedded-playback-without-usable-address";
            }
        }
        catch (HttpRequestException exception)
        {
            apiFallbackReason = $"web-request-failed:{DescribePlaybackFailure(exception)}";
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            apiFallbackReason = "web-request-timeout";
        }

        if (bvid == null && avid <= -1)
        {
            return null;
        }

        BangumiPlayUrlV2Origin response;
        PlayUrl playUrl;
        var orderedProbe = discoveryRequest is not null
            && discoveryRequest.GetNextOrderedVideoProbe(
                embeddedPlayUrl is null ? null : PlayUrlAvailability.From(embeddedPlayUrl)) == quality;
        try
        {
            (response, playUrl) = await RequestBangumiPlaybackAsync(
                client, avid, bvid, cid, episodeId, quality, referer, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (discoveryRequest is not null && embeddedPlayUrl != null
            && !orderedProbe
            && quality != PlaybackQualityCatalog.LargeViewQuality
            && IsRecoverableSupplementFailure(exception, cancellationToken))
        {
            var fallback = CompleteBangumiPlayback(
                embeddedPlayUrl,
                supplement: null,
                selection,
                quality,
                embeddedPlayDetail,
                PlayUrlResolutionSource.WebPage,
                $"embedded-availability-api-supplement-unavailable:{DescribePlaybackFailure(exception)}");
            return await CompleteBangumiDiscoveryAsync(
                client, avid, bvid, cid, episodeId, referer, discoveryRequest,
                fallback, quality, cancellationToken).ConfigureAwait(false);
        }

        PlaybackSourceProvenance.Mark(playUrl, PlayUrlResolutionSource.Api);
        var completed = await CompleteBangumiApiPlaybackAsync(
            client, avid, bvid, cid, episodeId, referer, embeddedPlayUrl, playUrl,
            selection, quality, response.Result?.PlayCheck?.PlayDetail, apiFallbackReason,
            cancellationToken).ConfigureAwait(false);
        if (discoveryRequest is null)
        {
            return completed;
        }

        completed.Availability = (completed.Availability ?? PlayUrlAvailability.From(completed))
            .WithVideoQualityProbe(quality);
        return await CompleteBangumiDiscoveryAsync(
            client, avid, bvid, cid, episodeId, referer, discoveryRequest,
            completed, quality, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<PlayUrl> CompleteBangumiApiPlaybackAsync(
        IBilibiliApiClient client,
        long avid,
        string? bvid,
        long cid,
        long episodeId,
        string referer,
        PlayUrl? embeddedPlayUrl,
        PlayUrl playUrl,
        FinalizedPlaybackSelection? selection,
        int quality,
        string? playDetail,
        string apiFallbackReason,
        CancellationToken cancellationToken)
    {
        var primary = embeddedPlayUrl ?? playUrl;
        var supplement = embeddedPlayUrl == null ? null : playUrl;
        PlayUrl[] sources = supplement is null ? [primary] : [primary, supplement];
        if (selection is not null)
        {
            var supplemented = await SupplementFinalizedAudioAsync(
                sources,
                selection,
                async probeQuality =>
                {
                    var (_, audioSource) = await RequestBangumiPlaybackAsync(
                        client, avid, bvid, cid, episodeId, probeQuality,
                        referer, cancellationToken).ConfigureAwait(false);
                    return PlaybackSourceProvenance.Mark(audioSource, PlayUrlResolutionSource.Api);
                }).ConfigureAwait(false);
            if (supplemented.Count > sources.Length
                && FinalizedPlaybackResolver.TrySelect(supplemented, selection, out var selected))
            {
                return AttachBangumiDiagnostics(
                    selected!, quality, playDetail,
                    PlayUrlResolutionSource.Api, "audio-supplement-selected",
                    supplemented.Select(source => PlayUrlProtectionDiagnostics.From(
                        source, ReferenceEquals(source, embeddedPlayUrl)
                            ? PlayUrlResolutionSource.WebPage : PlayUrlResolutionSource.Api)).ToArray());
            }
        }

        return CompleteBangumiPlayback(
            primary,
            supplement,
            selection,
            quality,
            playDetail,
            PlayUrlResolutionSource.Api,
            $"api-fallback-selected:{apiFallbackReason}");
    }

    private static Task<(BangumiPlayUrlV2Origin Response, PlayUrl Playback)> RequestBangumiPlaybackAsync(
        IBilibiliApiClient client,
        long avid,
        string? bvid,
        long cid,
        long episodeId,
        int quality,
        string referer,
        CancellationToken cancellationToken)
    {
        var fnval = quality == PlaybackQualityCatalog.RestoredQuality ? BangumiRestoredFnval : BangumiFnval;
        var baseUrl = $"https://api.bilibili.com/pgc/player/web/v2/playurl?cid={cid}&ep_id={episodeId}&qn={quality}&fourk=1&fnver=0&fnval={fnval}";
        var url = bvid != null ? $"{baseUrl}&bvid={bvid}" : $"{baseUrl}&aid={avid}";
        return RequestPlaybackWithApiCodeRetryAsync(
            () => BiliApiRequest.RequestJsonAsync<BangumiPlayUrlV2Origin>(
                client, url, referer, nameof(GetBangumiPlayUrlAsync), "GetBangumiPlayUrl()",
                cancellationToken: cancellationToken),
            result => BangumiPlayUrlV2Contract.SelectPayload(result, nameof(GetBangumiPlayUrlAsync)),
            cancellationToken);
    }

    private static async Task<PlayUrl> CompleteBangumiDiscoveryAsync(
        IBilibiliApiClient client,
        long avid,
        string? bvid,
        long cid,
        long episodeId,
        string referer,
        PlaybackDiscoveryRequest request,
        PlayUrl result,
        int probeQuality,
        CancellationToken cancellationToken)
    {
        var availability = result.Availability ?? PlayUrlAvailability.From(result);
        while (request.GetNextOrderedVideoProbe(availability) is { } nextQuality)
        {
            var (_, additional) = await RequestBangumiPlaybackAsync(
                client, avid, bvid, cid, episodeId, nextQuality, referer, cancellationToken).ConfigureAwait(false);
            availability = MergeBangumiDiscoveryProbe(result, availability, additional, nextQuality, "ordered-quality-probed");
        }

        if (request.NeedsLargeViewFallbackProbe(availability, probeQuality))
        {
            var (_, largeView) = await RequestBangumiPlaybackAsync(
                client, avid, bvid, cid, episodeId, PlaybackQualityCatalog.LargeViewQuality,
                referer, cancellationToken).ConfigureAwait(false);
            availability = MergeBangumiDiscoveryProbe(
                result, availability, largeView, PlaybackQualityCatalog.LargeViewQuality, "large-view-probed");
        }

        if (request.NeedsMaximumAudioProbe(availability))
        {
            var (_, audio) = await RequestBangumiPlaybackAsync(
                client, avid, bvid, cid, episodeId, PlaybackQualityCatalog.MaximumProbeQuality,
                referer, cancellationToken).ConfigureAwait(false);
            availability = MergeBangumiDiscoveryProbe(
                result, availability, audio, PlaybackQualityCatalog.MaximumProbeQuality, "audio-probed");
        }

        result.Availability = availability;
        return result;
    }

    private static PlayUrlAvailability MergeBangumiDiscoveryProbe(
        PlayUrl result,
        PlayUrlAvailability availability,
        PlayUrl additional,
        int quality,
        string outcome)
    {
        PlaybackSourceProvenance.Mark(additional, PlayUrlResolutionSource.Api);
        var combined = PlayUrlAvailability.Combine(availability, PlayUrlAvailability.From(additional))
            .WithVideoQualityProbe(quality);
        result.Availability = combined;
        if (result.Diagnostics is { } diagnostics)
        {
            var addedMedia = combined.Video.Count > availability.Video.Count || combined.Audio.Count > availability.Audio.Count;
            result.Diagnostics = diagnostics with
            {
                Source = addedMedia && diagnostics.Source == PlayUrlResolutionSource.WebPage
                    ? PlayUrlResolutionSource.Mixed : diagnostics.Source,
                Fnval = addedMedia ? BangumiFnval : diagnostics.Fnval,
                Outcome = $"{diagnostics.Outcome}:{outcome}",
                Protection = [.. diagnostics.Protection, PlayUrlProtectionDiagnostics.From(additional, PlayUrlResolutionSource.Api)]
            };
        }

        return combined;
    }

    private static int GetBangumiProbeQuality(
        PlaybackDiscoveryRequest? discovery,
        FinalizedPlaybackSelection? selection,
        PlayUrlAvailability? availability) =>
        selection?.ProbeQuality
        ?? (discovery is { RequireVideo: true, PreferredVideoQuality: PlaybackQualityCatalog.RestoredQuality }
            ? PlaybackQualityCatalog.RestoredQuality
            : discovery!.GetProbeQuality(availability));

    private static bool NeedsFinalizedAudioSupplement(
        IReadOnlyList<PlayUrl> sources,
        FinalizedPlaybackSelection selection)
    {
        if (!selection.RequireVideo
            || selection.StreamKind != PlayUrlStreamKind.Dash
            || selection.AudioId is null
            || FinalizedPlaybackResolver.TrySelect(sources, selection, out _))
        {
            return false;
        }

        return FinalizedPlaybackResolver.TrySelect(sources, selection with { AudioId = null }, out _);
    }

    private static async Task<IReadOnlyList<PlayUrl>> SupplementFinalizedAudioAsync(
        IReadOnlyList<PlayUrl> sources,
        FinalizedPlaybackSelection selection,
        Func<int, Task<PlayUrl?>> request)
    {
        if (!NeedsFinalizedAudioSupplement(sources, selection))
        {
            return sources;
        }

        var supplemented = sources.ToList();
        foreach (var quality in PlaybackQualityCatalog.GetAudioSupplementProbeQualities(selection.VideoQuality))
        {
            var audioSource = await request(quality).ConfigureAwait(false);
            if (audioSource is null)
            {
                continue;
            }

            supplemented.Add(audioSource);
            if (FinalizedPlaybackResolver.TrySelect(supplemented, selection, out _))
            {
                break;
            }
        }

        return supplemented;
    }

    private static bool IsRecoverableSupplementFailure(
        Exception exception,
        CancellationToken cancellationToken) =>
        exception is BilibiliApiResponseException
        or PlaybackResourceUnavailableException
        or HttpRequestException
        || (exception is OperationCanceledException && !cancellationToken.IsCancellationRequested);

    private static string DescribePlaybackFailure(Exception exception)
    {
        var type = exception.GetType().Name;
        if (exception is BilibiliHttpRequestException request)
        {
            var reason = $"{type}:request:{request.FailureKind}";
            if (request.StatusCode is { } status)
            {
                return FormattableString.Invariant($"{reason}:http:{(int)status}");
            }

            return request.InnerException is { } cause ? $"{reason}:{DescribePlaybackFailure(cause)}" : reason;
        }

        var detail = exception switch
        {
            HttpRequestException { StatusCode: { } status } => FormattableString.Invariant($"http:{(int)status}"),
            HttpRequestException { HttpRequestError: not HttpRequestError.Unknown } http => $"transport:{http.HttpRequestError}",
            HttpRequestException { InnerException: { } cause } => DescribePlaybackFailure(cause),
            HttpIOException io => $"transport:{io.HttpRequestError}",
            System.Net.Sockets.SocketException socket => $"socket:{socket.SocketErrorCode}",
            BilibiliApiResponseException { Code: { } code } => FormattableString.Invariant($"api-code:{code}"),
            BilibiliApiResponseException => "invalid-api-response",
            PlaybackResourceUnavailableException => "no-playback-media",
            OperationCanceledException or TimeoutException => "timeout",
            _ => null
        };
        return detail == null ? type : $"{type}:{detail}";
    }

    private static PlayUrl CompleteBangumiPlayback(
        PlayUrl playUrl,
        PlayUrl? supplement,
        FinalizedPlaybackSelection? selection,
        int quality,
        string? playDetail,
        PlayUrlResolutionSource source,
        string outcome)
    {
        IReadOnlyList<PlayUrlProtectionDiagnostics> protection = supplement is null
            ? [PlayUrlProtectionDiagnostics.From(playUrl, source)]
            : [PlayUrlProtectionDiagnostics.From(playUrl, PlayUrlResolutionSource.WebPage),
                PlayUrlProtectionDiagnostics.From(supplement, PlayUrlResolutionSource.Api)];
        if (selection is null)
        {
            var primaryAvailability = PlayUrlAvailability.From(playUrl);
            var combinedAvailability = supplement is null
                ? primaryAvailability
                : PlayUrlAvailability.Combine(primaryAvailability, PlayUrlAvailability.From(supplement));
            playUrl.Availability = combinedAvailability;
            var result = AttachBangumiDiagnostics(
                playUrl,
                quality,
                playDetail,
                source,
                outcome,
                protection);
            if (supplement != null
                && (combinedAvailability.Video.Count > primaryAvailability.Video.Count
                    || combinedAvailability.Audio.Count > primaryAvailability.Audio.Count))
            {
                result.Diagnostics = result.Diagnostics! with
                {
                    Source = PlayUrlResolutionSource.Mixed,
                    Fnval = quality == PlaybackQualityCatalog.RestoredQuality ? BangumiRestoredFnval : BangumiFnval,
                    Outcome = "api-supplement-selected"
                };
            }

            return result;
        }

        if (!FinalizedPlaybackResolver.TrySelect(
                playUrl,
                supplement,
                selection,
                out var selected))
        {
            throw SelectionUnavailable(selection);
        }

        return AttachBangumiDiagnostics(
            selected!,
            quality,
            playDetail,
            source,
            outcome,
            protection);
    }

    internal static string BuildBangumiPlayPageUrl(long episodeId)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(episodeId);
        return $"https://www.bilibili.com/bangumi/play/ep{episodeId}";
    }

    private static PlayUrl AttachBangumiDiagnostics(
        PlayUrl playUrl,
        int requestedQuality,
        string? playDetail,
        PlayUrlResolutionSource source,
        string outcome,
        IReadOnlyList<PlayUrlProtectionDiagnostics> protection)
    {
        var retainedSource = PlaybackSourceProvenance.FromRetainedStreams(playUrl, source);
        playUrl.Diagnostics = new PlayUrlDiagnostics(
            requestedQuality,
            retainedSource is PlayUrlResolutionSource.Api or PlayUrlResolutionSource.Mixed
                ? requestedQuality == PlaybackQualityCatalog.RestoredQuality ? BangumiRestoredFnval : BangumiFnval
                : null,
            playDetail,
            retainedSource,
            outcome)
        {
            Protection = protection
        };
        return playUrl;
    }

    public static Task<PlayUrl?> GetCheesePlayUrlAsync(
        this IBilibiliApiClient client,
        long avid,
        string bvid,
        long cid,
        long episodeId,
        int quality = 125,
        CancellationToken cancellationToken = default)
    {
        var baseUrl = $"https://api.bilibili.com/pugv/player/web/playurl?cid={cid}&qn={quality}&fourk=1&fnver=0&fnval=4048";
        string url;
        if (bvid != null)
        {
            url = $"{baseUrl}&bvid={bvid}";
        }
        else if (avid > -1)
        {
            url = $"{baseUrl}&aid={avid}";
        }
        else
        {
            return Task.FromResult<PlayUrl?>(null);
        }

        if (episodeId != 0)
        {
            url += $"&ep_id={episodeId}";
        }

        return GetPlayUrlAsync(
            client,
            url,
            PlayUrlPayloadField.Data,
            nameof(GetCheesePlayUrlAsync),
            cancellationToken);
    }

    public static async Task<PlayUrl?> GetCheeseFinalizedPlaybackAsync(
        this IBilibiliApiClient client,
        long avid,
        string bvid,
        long cid,
        long episodeId,
        FinalizedPlaybackSelection selection,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(selection);
        if (!selection.IsActionable)
        {
            throw SelectionUnavailable(selection);
        }

        var playback = await client.GetCheesePlayUrlAsync(
            avid,
            bvid,
            cid,
            episodeId,
            selection.ProbeQuality,
            cancellationToken).ConfigureAwait(false);
        return SelectFinalizedPlayback(playback, supplement: null, selection);
    }

    private static PlayUrl? SelectFinalizedPlayback(
        PlayUrl? playback,
        PlayUrl? supplement,
        FinalizedPlaybackSelection selection)
    {
        if (playback == null)
        {
            return null;
        }

        return FinalizedPlaybackResolver.TrySelect(
            playback,
            supplement,
            selection,
            out var selected)
            ? selected
            : throw SelectionUnavailable(selection);
    }

    private static PlaybackSelectionUnavailableException SelectionUnavailable(
        FinalizedPlaybackSelection selection) =>
        new(
            selection.VideoQuality,
            selection.VideoCodecId,
            selection.AudioId,
            selection.StreamKind);

    private static async Task<PlayUrl?> GetPlayUrlAsync(
        IBilibiliApiClient client,
        string url,
        PlayUrlPayloadField payloadField,
        string operationName,
        CancellationToken cancellationToken = default)
    {
        const string referer = "https://www.bilibili.com";
        var (_, playback) = await RequestPlaybackWithApiCodeRetryAsync(
            () => BiliApiRequest.RequestJsonAsync<PlayUrlOrigin>(
                client,
                url,
                referer,
                operationName,
                "GetPlayUrl()",
                cancellationToken: cancellationToken),
            response => SelectPlayUrlPayload(response, payloadField, operationName),
            cancellationToken).ConfigureAwait(false);
        return PlaybackSourceProvenance.Mark(playback, PlayUrlResolutionSource.Api);
    }

    private static async Task<(TResponse Response, PlayUrl Playback)> RequestPlaybackWithApiCodeRetryAsync<TResponse>(
        Func<Task<TResponse>> request,
        Func<TResponse, PlayUrl> select,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                var response = await request().ConfigureAwait(false);
                return (response, select(response));
            }
            catch (Exception exception) when (ShouldRetryPlaybackQuery(
                       exception,
                       attempt,
                       cancellationToken))
            {
                continue;
            }
        }
    }

    private static bool ShouldRetryPlaybackQuery(
        Exception exception,
        int attempt,
        CancellationToken cancellationToken) =>
        (attempt, cancellationToken.IsCancellationRequested, exception) switch
        {
            (0, false, BilibiliApiResponseException { Code: not (-403 or -404) }) => true,
            (0, false, BilibiliHttpRequestException) => false,
            (0, false, HttpRequestException) => true,
            (0, false, OperationCanceledException) => true,
            _ => false
        };

    internal static PlayUrl SelectPlayUrlPayload(
        PlayUrlOrigin response,
        PlayUrlPayloadField payloadField,
        string operationName)
    {
        ArgumentNullException.ThrowIfNull(response);
        ArgumentException.ThrowIfNullOrWhiteSpace(operationName);
        var payload = payloadField switch
        {
            PlayUrlPayloadField.Data => response.Data,
            PlayUrlPayloadField.Result => response.Result,
            _ => throw new ArgumentOutOfRangeException(nameof(payloadField), payloadField, null)
        };
        var fieldName = payloadField == PlayUrlPayloadField.Data ? "data" : "result";
        if (payload == null)
        {
            throw new BilibiliApiResponseException(
                operationName,
                $"{operationName} returned no '{fieldName}' playback payload.");
        }

        if (payload.IsPreview == true)
        {
            throw new BilibiliApiResponseException(
                operationName,
                $"{operationName} returned preview-only playback content.");
        }

        return PlayUrlAvailability.From(payload).HasPlayableMedia
            ? payload
            : throw new PlaybackResourceUnavailableException(operationName);
    }

    private static async Task<PlayUrl?> GetPlayUrlWebPageAsync(
        IBilibiliApiClient client,
        string url,
        CancellationToken cancellationToken = default)
    {
        const string referer = "https://www.bilibili.com";
        var response = await BiliApiRequest.RequestTextAsync(
            client,
            url,
            referer,
            nameof(GetPlayUrlWebPageAsync),
            "GetPlayUrlPc()",
            cancellationToken: cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(response))
        {
            return null;
        }

        try
        {
            var regex = new Regex(@"<script>window\.__playinfo__=(.*?)<\/script>");
            var m = regex.Match(response);
            PlayUrlOrigin? playUrl = null;
            if (m.Success)
            {
                playUrl = JsonConvert.DeserializeObject<PlayUrlOrigin>(m.Groups[1].ToString());
            }

            if (playUrl == null)
            {
                return null;
            }

            return PlaybackSourceProvenance.Mark(SelectPlayUrlPayload(
                playUrl,
                PlayUrlPayloadField.Data,
                nameof(GetPlayUrlWebPageAsync)), PlayUrlResolutionSource.WebPage);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (JsonException)
        {
            return null;
        }
        catch (RegexMatchTimeoutException)
        {
            return null;
        }
        catch (BilibiliApiResponseException)
        {
            return null;
        }
        catch (PlaybackResourceUnavailableException)
        {
            return null;
        }
    }
}
