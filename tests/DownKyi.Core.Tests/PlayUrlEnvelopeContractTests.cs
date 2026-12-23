using DownKyi.Application.Bilibili;
using DownKyi.Core.BiliApi;
using DownKyi.Core.BiliApi.BiliUtils;
using DownKyi.Core.BiliApi.Sign;
using DownKyi.Core.BiliApi.VideoStream;
using DownKyi.Core.BiliApi.VideoStream.Models;
using Newtonsoft.Json;

namespace DownKyi.Core.Tests;

public sealed class PlayUrlEnvelopeContractTests
{
    private const string ImgKey = "12345678901234567890123456789012";
    private const string SubKey = "abcdefghijklmnopqrstuvwxyzABCDEF";
    private static readonly WbiKeys Keys = new(ImgKey, SubKey);
    private static readonly int[] Ordered1080Qualities = [80, 112, 116];
    private static readonly IWbiKeyProvider KeyProvider = new StaticWbiKeyProvider(Keys);
    private static readonly TimeProvider WbiTimeProvider = new FixedTimeProvider(
        DateTimeOffset.FromUnixTimeSeconds(1702204169));
    private static readonly PlaybackDiscoveryRequest AnyVideoDiscovery = new(
        PreferredVideoQuality: 16,
        PreferredAudioQuality: 30216,
        RequireVideo: true,
        RequireAudio: false);
    private static readonly string SampleDirectory = Path.Combine(
        FindRepositoryRoot(),
        "tests",
        "DownKyi.Core.Tests",
        "BiliApi",
        "JsonSamples");

    [Fact]
    public void MissingEnvelopeFieldsRemainNull()
    {
        var response = ReadSample("playurl-missing-payload.json");

        Assert.Null(response.Data);
        Assert.Null(response.Result);
    }

    [Fact]
    public async Task BangumiLargeView4KRefreshRequestsTheExactQuality()
    {
        var requests = new List<BilibiliHttpRequest>();
        var client = new StubBilibiliApiClient((request, _) =>
        {
            requests.Add(request);
            return Task.FromResult(requests.Count == 1 ? "<html></html>" : LargeViewBangumiApiResponse);
        });

        var payload = await client.GetBangumiPlayUrlAsync(
            1, "BV1fixture", 2, 3489,
            quality: 122,
            videoCodecId: 12,
            streamKind: PlayUrlStreamKind.Dash,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(2, requests.Count);
        Assert.Contains("qn=122", requests[1].RequestAddress, StringComparison.Ordinal);
        Assert.Equal(122, Assert.Single(payload!.Dash.Video).Id);
        Assert.Equal(12, Assert.Single(payload.Dash.Video).CodecId);
        var protection = Assert.Single(payload.Diagnostics!.Protection);
        Assert.Equal(PlayUrlResolutionSource.Api, protection.Source);
        Assert.True(protection.IsDrm);
        Assert.Equal(2, protection.DrmTechType);
        Assert.Equal([122], protection.WidevineVideoIds);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BangumiProtectionDiagnosticsRetainBothSourcesAcrossSelection(bool finalized)
    {
        var requests = 0;
        var client = new StubBilibiliApiClient((_, _) =>
            Task.FromResult(++requests == 1 ? Ordinary1080EmbeddedBangumiPage : LargeViewBangumiApiResponse));

        var payload = finalized
            ? await client.GetBangumiPlayUrlAsync(
                1, "BV1fixture", 2, 3489, quality: 122, videoCodecId: 12,
                cancellationToken: TestContext.Current.CancellationToken)
            : await client.GetBangumiPlaybackDiscoveryAsync(
                1, "BV1fixture", 2, 3489,
                new PlaybackDiscoveryRequest(122, 30280, RequireVideo: true, RequireAudio: false),
                TestContext.Current.CancellationToken);

        Assert.Equal(2, requests);
        var protection = payload!.Diagnostics!.Protection;
        Assert.Equal(2, protection.Count);
        Assert.Equal(PlayUrlResolutionSource.WebPage, protection[0].Source);
        Assert.Null(protection[0].IsDrm);
        Assert.Null(protection[0].DrmTechType);
        Assert.Empty(protection[0].WidevineVideoIds);
        Assert.Equal(PlayUrlResolutionSource.Api, protection[1].Source);
        Assert.True(protection[1].IsDrm);
        Assert.Equal(2, protection[1].DrmTechType);
        Assert.Equal([122], protection[1].WidevineVideoIds);
    }

    private const string LargeViewBangumiApiResponse = """
        {"code":0,"result":{"video_info":{"quality":122,"is_drm":true,"drm_tech_type":2,
          "dash":{"video":[{"id":122,"codecid":12,"base_url":"https://api.invalid/video-122","widevine_pssh":"initialization-data"}],"audio":[]}}}}
        """;

    [Fact]
    public void DataOnlyResponseSelectsData()
    {
        var response = ReadSample("playurl-video-data.json");

        var payload = VideoStreamApi.SelectPlayUrlPayload(
            response,
            VideoStreamApi.PlayUrlPayloadField.Data,
            "video");

        Assert.Same(response.Data, payload);
        Assert.Null(response.Result);
        Assert.Equal(80, Assert.Single(payload.Dash.Video).Id);
    }

    [Fact]
    public void ResultOnlyResponseSelectsResultWithoutEmptyDataMaskingIt()
    {
        var response = ReadSample("playurl-bangumi-result.json");

        var payload = VideoStreamApi.SelectPlayUrlPayload(
            response,
            VideoStreamApi.PlayUrlPayloadField.Result,
            "bangumi");

        Assert.Null(response.Data);
        Assert.Same(response.Result, payload);
        Assert.Equal(1, Assert.Single(payload.Durl).Order);
    }

    [Fact]
    public void MissingExpectedEnvelopeThrowsTypedContractFailure()
    {
        var response = ReadSample("playurl-missing-payload.json");

        var exception = Assert.Throws<BilibiliApiResponseException>(() =>
            VideoStreamApi.SelectPlayUrlPayload(
                response,
                VideoStreamApi.PlayUrlPayloadField.Data,
                "video"));

        Assert.Equal("video", exception.Operation);
        Assert.Contains("no 'data'", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PresentButEmptyEnvelopeIsUnavailable()
    {
        var response = ReadSample("playurl-empty-data.json");

        var exception = Assert.Throws<PlaybackResourceUnavailableException>(() =>
            VideoStreamApi.SelectPlayUrlPayload(
                response,
                VideoStreamApi.PlayUrlPayloadField.Data,
                "video"));

        Assert.Equal("video", exception.Operation);
    }

    [Fact]
    public async Task OrdinaryVideoEndpointUsesDataEnvelope()
    {
        var client = CreateClient("playurl-video-data.json");

        var payload = await client.GetVideoPlayUrlAsync(
            Keys,
            1702204169,
            1,
            "BV1fixture",
            2,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(80, Assert.Single(payload?.Dash.Video ?? []).Id);
    }

    [Fact]
    public async Task InteractivePlaybackUsesRequestedCidRatherThanPageEmbeddedMedia()
    {
        var requests = new List<BilibiliHttpRequest>();
        var client = new StubBilibiliApiClient((request, _) =>
        {
            requests.Add(request);
            return Task.FromResult("""
                {"code":0,"data":{"dash":{"video":[{"id":80,"codecid":7,"base_url":"https://api.invalid/branch"}],"audio":[]}}}
                """);
        });

        var selected = await client.GetVideoFinalizedPlaybackAsync(
            Keys, 1702204169, 1, "BV1fixture", 200, page: null,
            new FinalizedPlaybackSelection(80, 7, null, PlayUrlStreamKind.Dash, true),
            TestContext.Current.CancellationToken);

        Assert.Equal("https://api.invalid/branch", Assert.Single(selected!.Dash.Video).BaseAddress);
        var request = Assert.Single(requests);
        Assert.Contains("/x/player/wbi/playurl?", request.RequestAddress, StringComparison.Ordinal);
        Assert.Contains("cid=200", request.RequestAddress, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(112, 7)]
    [InlineData(80, 12)]
    public async Task FinalizedVideoRefreshQueriesApiWhenWebPageLacksExactRendition(
        int webQuality,
        int webCodec)
    {
        var requests = new List<BilibiliHttpRequest>();
        var webpage = """
            <script>window.__playinfo__={"code":0,"data":{"dash":{"video":[{"id":WEB_QUALITY,"codecid":WEB_CODEC,"base_url":"https://web.invalid/video"}],"audio":[]}}}</script>
            """
            .Replace("WEB_QUALITY", webQuality.ToString(System.Globalization.CultureInfo.InvariantCulture),
                StringComparison.Ordinal)
            .Replace("WEB_CODEC", webCodec.ToString(System.Globalization.CultureInfo.InvariantCulture),
                StringComparison.Ordinal);
        var client = new StubBilibiliApiClient((request, _) =>
        {
            requests.Add(request);
            return Task.FromResult(request.RequestAddress.StartsWith(
                "https://www.bilibili.com/video/",
                StringComparison.Ordinal)
                ? webpage
                : """
                  {"code":0,"data":{"dash":{"video":[{"id":80,"codecid":7,"base_url":"https://api.invalid/video"}],"audio":[]}}}
                  """);
        });

        var selected = await client.GetVideoFinalizedPlaybackAsync(
            Keys,
            1702204169,
            1,
            "BV1fixture",
            2,
            1,
            new FinalizedPlaybackSelection(80, 7, null, PlayUrlStreamKind.Dash, true),
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("https://api.invalid/video", Assert.Single(selected!.Dash.Video).BaseAddress);
        Assert.Equal(2, requests.Count);
        Assert.Contains("qn=80", requests[1].RequestAddress, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FinalizedAudioOnlyRefreshRequiresExactAudioWithoutVideoSelection()
    {
        var requests = new List<BilibiliHttpRequest>();
        var client = new StubBilibiliApiClient((request, _) =>
        {
            requests.Add(request);
            return Task.FromResult(request.RequestAddress.StartsWith(
                "https://www.bilibili.com/video/",
                StringComparison.Ordinal)
                ? """
                  <script>window.__playinfo__={"code":0,"data":{"dash":{"video":[{"id":80,"codecid":7,"base_url":"https://web.invalid/video"}],"audio":[{"id":30232,"base_url":"https://web.invalid/audio"}]}}}</script>
                  """
                : """
                  {"code":0,"data":{"dash":{"video":[],"audio":[{"id":30280,"base_url":"https://api.invalid/audio"}]}}}
                  """);
        });

        var selected = await client.GetVideoFinalizedPlaybackAsync(
            Keys,
            1702204169,
            1,
            "BV1fixture",
            2,
            1,
            new FinalizedPlaybackSelection(0, null, 30280, PlayUrlStreamKind.Dash, false),
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Empty(selected!.Dash.Video);
        Assert.Equal("https://api.invalid/audio", Assert.Single(selected.Dash.Audio).BaseAddress);
        Assert.Equal(2, requests.Count);
        Assert.Contains("qn=", requests[1].RequestAddress, StringComparison.Ordinal);
        Assert.DoesNotContain("qn=0", requests[1].RequestAddress, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FinalizedOrdinaryPlaybackCanUseWebVideoWithApiAudio()
    {
        var requests = new List<BilibiliHttpRequest>();
        var client = new StubBilibiliApiClient((request, _) =>
        {
            requests.Add(request);
            return Task.FromResult(request.RequestAddress.StartsWith(
                "https://www.bilibili.com/video/",
                StringComparison.Ordinal)
                ? """
                  <script>window.__playinfo__={"code":0,"data":{"dash":{"video":[{"id":80,"codecid":7,"base_url":"https://web.invalid/video"}],"audio":[]}}}</script>
                  """
                : """
                  {"code":0,"data":{"dash":{"video":[],"audio":[{"id":30280,"base_url":"https://api.invalid/audio"}]}}}
                  """);
        });

        var selected = await client.GetVideoFinalizedPlaybackAsync(
            Keys,
            1702204169,
            1,
            "BV1fixture",
            2,
            1,
            new FinalizedPlaybackSelection(80, 7, 30280, PlayUrlStreamKind.Dash, true),
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(2, requests.Count);
        Assert.Equal(
            PlayUrlResolutionSource.WebPage,
            Assert.Single(selected!.Dash.Video).ResolutionSource);
        Assert.Equal(
            PlayUrlResolutionSource.Api,
            Assert.Single(selected.Dash.Audio).ResolutionSource);
    }

    [Fact]
    public async Task OrdinaryLargeViewDiscoveryAndFinalizationRequestExact122WhenWebpageOnlyAdvertisesIt()
    {
        var requests = new List<BilibiliHttpRequest>();
        var client = new StubBilibiliApiClient((request, _) =>
        {
            requests.Add(request);
            return Task.FromResult(request.RequestAddress.StartsWith("https://www.bilibili.com/video/", StringComparison.Ordinal)
                ? """
                  <script>window.__playinfo__={"code":0,"data":{"accept_quality":[127,122,120],"dash":{"video":[{"id":127,"codecid":13,"base_url":"https://web.invalid/video-127"},{"id":120,"codecid":12,"base_url":"https://web.invalid/video-120"}],"audio":[]}}}</script>
                  """
                : request.RequestAddress.Contains("qn=122", StringComparison.Ordinal)
                    ? """
                      {"code":0,"data":{"dash":{"video":[{"id":122,"codecid":12,"base_url":"https://api.invalid/video-122"}],"audio":[]}}}
                      """
                    : """
                      {"code":0,"data":{"dash":{"video":[{"id":120,"codecid":12,"base_url":"https://api.invalid/video-120"}],"audio":[]}}}
                      """);
        });

        var discovered = await client.GetVideoPlaybackDiscoveryAsync(
            KeyProvider, WbiTimeProvider, 1, "BV1fixture", 2, 1,
            new PlaybackDiscoveryRequest(122, 30280, RequireVideo: true, RequireAudio: false),
            TestContext.Current.CancellationToken);
        var selected = await client.GetVideoFinalizedPlaybackAsync(
            Keys, 1702204169, 1, "BV1fixture", 2, 1,
            new FinalizedPlaybackSelection(122, 12, null, PlayUrlStreamKind.Dash, true),
            TestContext.Current.CancellationToken);

        Assert.Contains(discovered!.Availability!.Video, video => video.Quality == 122);
        Assert.Equal(122, Assert.Single(selected!.Dash.Video).Id);
        Assert.Equal(4, requests.Count);
        Assert.Contains("qn=122", requests[1].RequestAddress, StringComparison.Ordinal);
        Assert.Contains("qn=122", requests[3].RequestAddress, StringComparison.Ordinal);
    }

    [Fact]
    public async Task BangumiLargeViewDiscoveryAndFinalizationRequestExact122WhenWebpageOnlyAdvertisesIt()
    {
        var requests = new List<BilibiliHttpRequest>();
        var client = new StubBilibiliApiClient((request, _) =>
        {
            requests.Add(request);
            return Task.FromResult(request.RequestAddress.StartsWith("https://www.bilibili.com/bangumi/", StringComparison.Ordinal)
                ? """
                  <script>const playurlSSRData = {"code":0,"result":{"video_info":{"accept_quality":[127,122,120],"dash":{"video":[{"id":127,"codecid":13,"base_url":"https://web.invalid/video-127"},{"id":120,"codecid":12,"base_url":"https://web.invalid/video-120"}],"audio":[]}}}};</script>
                  """
                : request.RequestAddress.Contains("qn=122", StringComparison.Ordinal)
                    ? """
                      {"code":0,"result":{"video_info":{"dash":{"video":[{"id":122,"codecid":12,"base_url":"https://api.invalid/video-122"}],"audio":[]}}}}
                      """
                    : """
                      {"code":0,"result":{"video_info":{"dash":{"video":[{"id":120,"codecid":12,"base_url":"https://api.invalid/video-120"}],"audio":[]}}}}
                      """);
        });

        var discovered = await client.GetBangumiPlaybackDiscoveryAsync(
            1, "BV1fixture", 2, 3489,
            new PlaybackDiscoveryRequest(122, 30280, RequireVideo: true, RequireAudio: false),
            TestContext.Current.CancellationToken);
        var selected = await client.GetBangumiFinalizedPlaybackAsync(
            1, "BV1fixture", 2, 3489,
            new FinalizedPlaybackSelection(122, 12, null, PlayUrlStreamKind.Dash, true),
            TestContext.Current.CancellationToken);

        Assert.Contains(discovered!.Availability!.Video, video => video.Quality == 122);
        Assert.Equal(122, Assert.Single(selected!.Dash.Video).Id);
        Assert.Equal(4, requests.Count);
        Assert.Contains("qn=122", requests[1].RequestAddress, StringComparison.Ordinal);
        Assert.Contains("qn=122", requests[3].RequestAddress, StringComparison.Ordinal);
    }

    [Fact]
    public async Task BangumiLargeViewAdvertisementWithoutReturnedStreamDoesNotInventAvailability()
    {
        var requests = new List<BilibiliHttpRequest>();
        var client = new StubBilibiliApiClient((request, _) =>
        {
            requests.Add(request);
            return Task.FromResult(request.RequestAddress.StartsWith("https://www.bilibili.com/bangumi/", StringComparison.Ordinal)
                ? """
                  <script>const playurlSSRData = {"code":0,"result":{"video_info":{"accept_quality":[122,120],"dash":{"video":[{"id":120,"codecid":12,"base_url":"https://web.invalid/video-120"}],"audio":[]}}}};</script>
                  """
                : """
                  {"code":0,"result":{"video_info":{"accept_quality":[122,120],"dash":{"video":[{"id":120,"codecid":12,"base_url":"https://api.invalid/video-120"}],"audio":[]}}}}
                  """);
        });

        var discoveryRequest = new PlaybackDiscoveryRequest(122, 30280, RequireVideo: true, RequireAudio: false);
        var discovered = await client.GetBangumiPlaybackDiscoveryAsync(
            1, "BV1fixture", 2, 3489,
            discoveryRequest,
            TestContext.Current.CancellationToken);

        Assert.Equal(2, requests.Count);
        Assert.Contains("qn=122", requests[1].RequestAddress, StringComparison.Ordinal);
        Assert.DoesNotContain(discovered!.Availability!.Video, video => video.Quality == 122);
        Assert.Contains(discovered.Availability.Video, video => video.Quality == 120);
        Assert.False(discoveryRequest.NeedsApiSupplement(discovered.Availability));
    }

    [Theory]
    [InlineData(false, 125)]
    [InlineData(false, 126)]
    [InlineData(false, 127)]
    [InlineData(true, 125)]
    [InlineData(true, 126)]
    [InlineData(true, 127)]
    public async Task HigherQualityFallbackProbesLargeViewBeforeOrdinary4K(bool bangumi, int preferred)
    {
        var requests = new List<BilibiliHttpRequest>();
        var client = new StubBilibiliApiClient((request, _) =>
        {
            requests.Add(request);
            return Task.FromResult(IsPlaybackPage(request)
                ? FallbackPage(bangumi)
                : FallbackApi(bangumi, request.RequestAddress.Contains("qn=122", StringComparison.Ordinal) ? 122 : 120));
        });
        var discoveryRequest = new PlaybackDiscoveryRequest(preferred, 30280, RequireVideo: true, RequireAudio: true);

        var discovered = await DiscoverFallbackAsync(client, bangumi, discoveryRequest);

        Assert.Equal(3, requests.Count);
        Assert.Contains("qn=127", requests[1].RequestAddress, StringComparison.Ordinal);
        Assert.Contains("qn=122", requests[2].RequestAddress, StringComparison.Ordinal);
        Assert.Equal([122, 120, 80], discovered!.Availability!.Video.Select(video => video.Quality).ToArray());
        Assert.Equal([30280, 30232], discovered.Availability.Audio);
        if (bangumi)
        {
            Assert.Equal(PlayUrlResolutionSource.Mixed, discovered.Diagnostics!.Source);
            Assert.EndsWith(":large-view-probed", discovered.Diagnostics.Outcome, StringComparison.Ordinal);
        }
        var match = PlaybackQualityCatalog.SelectVideoQuality(
            discovered.Availability.Video.Select(video => video.Quality), preferred);
        Assert.Equal(122, match.SelectedQuality);
        Assert.Equal(PlaybackQualityMatchKind.Lower, match.Kind);

        var selection = new FinalizedPlaybackSelection(122, 12, 30280, PlayUrlStreamKind.Dash, true);
        var selected = bangumi
            ? await client.GetBangumiFinalizedPlaybackAsync(1, "BV1fixture", 2, 3489, selection, TestContext.Current.CancellationToken)
            : await client.GetVideoFinalizedPlaybackAsync(Keys, 1702204169, 1, "BV1fixture", 2, 1, selection, TestContext.Current.CancellationToken);
        Assert.Equal(122, Assert.Single(selected!.Dash.Video).Id);
        Assert.Equal(30280, Assert.Single(selected.Dash.Audio).Id);
        Assert.Contains("qn=122", requests[^1].RequestAddress, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LargeViewFallbackRetainsAudioOnlyAvailableFromHigherQualityProbe(bool bangumi)
    {
        var requests = new List<BilibiliHttpRequest>();
        var client = new StubBilibiliApiClient((request, _) =>
        {
            requests.Add(request);
            if (IsPlaybackPage(request))
            {
                return Task.FromResult(FallbackPage(bangumi).Replace("30280", "30232", StringComparison.Ordinal));
            }

            return Task.FromResult(request.RequestAddress.Contains("qn=122", StringComparison.Ordinal)
                ? FallbackApi(bangumi, 122)
                : FallbackApi(bangumi, 120).Replace("30232", "30280", StringComparison.Ordinal));
        });
        var discovery = new PlaybackDiscoveryRequest(127, 30280, true, true);
        var discovered = await DiscoverFallbackAsync(client, bangumi, discovery);
        Assert.Contains(30280, discovered!.Availability!.Audio);
        Assert.Contains(discovered.Availability.Video, video => video.Quality == 122);

        var selection = new FinalizedPlaybackSelection(122, 12, 30280, PlayUrlStreamKind.Dash, true);
        var selected = bangumi
            ? await client.GetBangumiFinalizedPlaybackAsync(1, "BV1fixture", 2, 3489, selection, TestContext.Current.CancellationToken)
            : await client.GetVideoFinalizedPlaybackAsync(Keys, 1702204169, 1, "BV1fixture", 2, 1, selection, TestContext.Current.CancellationToken);

        Assert.Equal(122, Assert.Single(selected!.Dash.Video).Id);
        Assert.Equal(30280, Assert.Single(selected.Dash.Audio).Id);
        Assert.Equal(6, requests.Count);
        Assert.Contains("qn=122", requests[4].RequestAddress, StringComparison.Ordinal);
        Assert.Contains("qn=127", requests[5].RequestAddress, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HigherQualityFallbackUsesOrdinary4KOnlyAfterLargeViewReturnsNoStream(bool bangumi)
    {
        var requests = new List<BilibiliHttpRequest>();
        var client = new StubBilibiliApiClient((request, _) =>
        {
            requests.Add(request);
            return Task.FromResult(IsPlaybackPage(request) ? FallbackPage(bangumi) : FallbackApi(bangumi, 120));
        });

        var result = await DiscoverFallbackAsync(client, bangumi, new PlaybackDiscoveryRequest(127, 30280, true, true));

        Assert.Equal(3, requests.Count);
        Assert.Contains("qn=122", requests[2].RequestAddress, StringComparison.Ordinal);
        Assert.DoesNotContain(result!.Availability!.Video, video => video.Quality == 122);
        var match = PlaybackQualityCatalog.SelectVideoQuality(result.Availability.Video.Select(video => video.Quality), 127);
        Assert.Equal(120, match.SelectedQuality);
        Assert.True(match.RequiresLowerQualityConfirmation);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LargeViewProbeFailureDoesNotTreatUnknownAvailabilityAsMissing(bool bangumi)
    {
        var requests = new List<BilibiliHttpRequest>();
        var client = new StubBilibiliApiClient((request, _) =>
        {
            requests.Add(request);
            return Task.FromResult(IsPlaybackPage(request)
                ? FallbackPage(bangumi)
                : request.RequestAddress.Contains("qn=122", StringComparison.Ordinal)
                    ? """{"code":-10403,"message":"temporary failure"}"""
                    : FallbackApi(bangumi, 120));
        });

        await Assert.ThrowsAsync<BilibiliApiResponseException>(() =>
            DiscoverFallbackAsync(client, bangumi, new PlaybackDiscoveryRequest(127, 30280, true, true)));

        Assert.Contains(requests, request => request.RequestAddress.Contains("qn=122", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HigherProbeFailureStillChecksLargeViewBeforeLowering(bool bangumi)
    {
        var requests = new List<BilibiliHttpRequest>();
        var client = new StubBilibiliApiClient((request, _) =>
        {
            requests.Add(request);
            return Task.FromResult(IsPlaybackPage(request)
                ? FallbackPage(bangumi)
                : request.RequestAddress.Contains("qn=122", StringComparison.Ordinal)
                    ? FallbackApi(bangumi, 122)
                    : """{"code":-10403,"message":"temporary failure"}""");
        });

        var result = await DiscoverFallbackAsync(client, bangumi, new PlaybackDiscoveryRequest(127, 30280, true, true));

        Assert.Equal(4, requests.Count);
        Assert.Contains("qn=122", requests[^1].RequestAddress, StringComparison.Ordinal);
        Assert.Contains(result!.Availability!.Video, video => video.Quality == 122);
        Assert.Contains(30280, result.Availability.Audio);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HigherFallbackDoesNotProbeLargeViewWhenHdrIsAlreadyAvailable(bool bangumi)
    {
        var requests = new List<BilibiliHttpRequest>();
        var client = new StubBilibiliApiClient((request, _) =>
        {
            requests.Add(request);
            return Task.FromResult(IsPlaybackPage(request) ? FallbackPage(bangumi) : FallbackApi(bangumi, 125));
        });

        var result = await DiscoverFallbackAsync(client, bangumi, new PlaybackDiscoveryRequest(127, 30280, true, true));

        Assert.Equal(2, requests.Count);
        Assert.DoesNotContain(requests, request => request.RequestAddress.Contains("qn=122", StringComparison.Ordinal));
        Assert.Contains(result!.Availability!.Video, video => video.Quality == 125);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HigherFallbackWithoutWebpageStillChecksLargeView(bool bangumi)
    {
        var requests = new List<BilibiliHttpRequest>();
        var client = new StubBilibiliApiClient((request, _) =>
        {
            requests.Add(request);
            return Task.FromResult(IsPlaybackPage(request)
                ? "<html></html>"
                : FallbackApi(bangumi, request.RequestAddress.Contains("qn=122", StringComparison.Ordinal) ? 122 : 120));
        });

        var result = await DiscoverFallbackAsync(client, bangumi, new PlaybackDiscoveryRequest(127, 30280, true, false));

        Assert.Equal(3, requests.Count);
        Assert.Contains("qn=127", requests[1].RequestAddress, StringComparison.Ordinal);
        Assert.Contains("qn=122", requests[2].RequestAddress, StringComparison.Ordinal);
        Assert.Equal([122, 120], result!.Availability!.Video.Select(video => video.Quality).ToArray());
        if (bangumi)
        {
            Assert.Equal(PlayUrlResolutionSource.Api, result.Diagnostics!.Source);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellingLargeViewFallbackProbeDoesNotContinueToLowerQuality(bool bangumi)
    {
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var requests = new List<BilibiliHttpRequest>();
        var client = new StubBilibiliApiClient(async (request, _) =>
        {
            requests.Add(request);
            if (request.RequestAddress.Contains("qn=122", StringComparison.Ordinal))
            {
                await caller.CancelAsync().ConfigureAwait(false);
                caller.Token.ThrowIfCancellationRequested();
            }

            return IsPlaybackPage(request) ? FallbackPage(bangumi) : FallbackApi(bangumi, 120);
        });
        var discovery = new PlaybackDiscoveryRequest(127, 30280, true, true);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => bangumi
            ? client.GetBangumiPlaybackDiscoveryAsync(1, "BV1fixture", 2, 3489, discovery, caller.Token)
            : client.GetVideoPlaybackDiscoveryAsync(KeyProvider, WbiTimeProvider, 1, "BV1fixture", 2, 1, discovery, caller.Token));

        Assert.Equal(3, requests.Count);
        Assert.Contains("qn=122", requests[^1].RequestAddress, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AudioOnlyDiscoveryDoesNotProbeLargeView(bool bangumi)
    {
        var requests = new List<BilibiliHttpRequest>();
        var client = new StubBilibiliApiClient((request, _) =>
        {
            requests.Add(request);
            return Task.FromResult(IsPlaybackPage(request) ? FallbackPage(bangumi) : FallbackApi(bangumi, 120));
        });

        var result = await DiscoverFallbackAsync(client, bangumi, new PlaybackDiscoveryRequest(127, 30251, false, true));

        Assert.Equal(2, requests.Count);
        Assert.DoesNotContain(requests, request => request.RequestAddress.Contains("qn=122", StringComparison.Ordinal));
        Assert.Contains(30280, result!.Availability!.Audio);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DirectLargeViewProbeFailureDoesNotSilentlyReturnLowerQuality(bool bangumi)
    {
        var requests = new List<BilibiliHttpRequest>();
        var client = new StubBilibiliApiClient((request, _) =>
        {
            requests.Add(request);
            return Task.FromResult(IsPlaybackPage(request)
                ? FallbackPage(bangumi)
                : """{"code":-10403,"message":"temporary failure"}""");
        });

        await Assert.ThrowsAsync<BilibiliApiResponseException>(() =>
            DiscoverFallbackAsync(client, bangumi, new PlaybackDiscoveryRequest(122, 30280, true, true)));

        Assert.Contains(requests, request => request.RequestAddress.Contains("qn=122", StringComparison.Ordinal));
    }

    private static bool IsPlaybackPage(BilibiliHttpRequest request) =>
        request.RequestAddress.StartsWith("https://www.bilibili.com/", StringComparison.Ordinal);

    private static string FallbackPage(bool bangumi) => bangumi
        ? """
          <script>const playurlSSRData = {"code":0,"result":{"video_info":{"dash":{"video":[{"id":80,"codecid":7,"base_url":"https://web.invalid/video-80"}],"audio":[{"id":30280,"base_url":"https://web.invalid/audio"}]}}}};</script>
          """
        : """
          <script>window.__playinfo__={"code":0,"data":{"dash":{"video":[{"id":80,"codecid":7,"base_url":"https://web.invalid/video-80"}],"audio":[{"id":30280,"base_url":"https://web.invalid/audio"}]}}}</script>
          """;

    private static string FallbackApi(bool bangumi, int quality)
    {
        var payload = """
            {"dash":{"video":[{"id":QUALITY,"codecid":12,"base_url":"https://api.invalid/video"}],"audio":[{"id":30232,"base_url":"https://api.invalid/audio"}]}}
            """.Replace("QUALITY", quality.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);
        return bangumi ? $"{{\"code\":0,\"result\":{{\"video_info\":{payload}}}}}" : $"{{\"code\":0,\"data\":{payload}}}";
    }

    private static Task<PlayUrl?> DiscoverFallbackAsync(
        IBilibiliApiClient client,
        bool bangumi,
        PlaybackDiscoveryRequest request) => bangumi
        ? client.GetBangumiPlaybackDiscoveryAsync(1, "BV1fixture", 2, 3489, request, TestContext.Current.CancellationToken)
        : client.GetVideoPlaybackDiscoveryAsync(KeyProvider, WbiTimeProvider, 1, "BV1fixture", 2, 1, request, TestContext.Current.CancellationToken);

    [Theory]
    [InlineData(false, 80)]
    [InlineData(false, 112)]
    [InlineData(false, 116)]
    [InlineData(false, 120)]
    [InlineData(true, 80)]
    [InlineData(true, 112)]
    [InlineData(true, 116)]
    [InlineData(true, 120)]
    public async Task DiscoveryProbesEachEarlier1080QualityBeforeSelecting4K(bool bangumi, int availableQuality)
    {
        var requests = new List<BilibiliHttpRequest>();
        var client = new StubBilibiliApiClient((request, _) =>
        {
            requests.Add(request);
            if (IsPlaybackPage(request))
            {
                return Task.FromResult(FallbackPage(bangumi).Replace("video-80", "video-120", StringComparison.Ordinal)
                    .Replace("\"id\":80", "\"id\":120", StringComparison.Ordinal));
            }

            var selected = request.RequestAddress.Contains($"qn={availableQuality}", StringComparison.Ordinal)
                ? availableQuality : 120;
            return Task.FromResult(FallbackApi(bangumi, selected));
        });
        var discovery = new PlaybackDiscoveryRequest(80, 30280, true, false);

        var result = await DiscoverFallbackAsync(client, bangumi, discovery);

        var expectedProbes = Ordered1080Qualities.TakeWhile(quality => quality != availableQuality)
            .Concat(availableQuality == 120 ? [] : [availableQuality]).ToArray();
        Assert.Equal(expectedProbes.Length + 1, requests.Count);
        for (var index = 0; index < expectedProbes.Length; index++)
        {
            Assert.Contains($"qn={expectedProbes[index]}", requests[index + 1].RequestAddress, StringComparison.Ordinal);
        }
        Assert.Equal(availableQuality, PlaybackQualityCatalog.SelectVideoQuality(
            result!.Availability!.Video.Select(video => video.Quality), 80).SelectedQuality);
        Assert.False(discovery.NeedsApiSupplement(result.Availability));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DiscoveryStopsProbingOnceAnExistingIntermediateStreamIsNext(bool bangumi)
    {
        var requests = new List<BilibiliHttpRequest>();
        var client = new StubBilibiliApiClient((request, _) =>
        {
            requests.Add(request);
            return Task.FromResult(IsPlaybackPage(request)
                ? FallbackPage(bangumi).Replace("\"id\":80", "\"id\":112", StringComparison.Ordinal)
                : FallbackApi(bangumi, 120));
        });

        var discovered = await DiscoverFallbackAsync(client, bangumi, new PlaybackDiscoveryRequest(80, 30280, true, false));

        Assert.Equal(2, requests.Count);
        Assert.Contains("qn=80", requests[1].RequestAddress, StringComparison.Ordinal);
        Assert.Equal(112, PlaybackQualityCatalog.SelectVideoQuality(
            discovered!.Availability!.Video.Select(video => video.Quality), 80).SelectedQuality);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedIntermediateProbeDoesNotSkipToHigherQuality(bool bangumi)
    {
        var requests = new List<BilibiliHttpRequest>();
        var client = new StubBilibiliApiClient((request, _) =>
        {
            requests.Add(request);
            return Task.FromResult(IsPlaybackPage(request)
                ? FallbackPage(bangumi).Replace("\"id\":80", "\"id\":120", StringComparison.Ordinal)
                : request.RequestAddress.Contains("qn=112", StringComparison.Ordinal)
                    ? """{"code":-10403,"message":"temporary failure"}"""
                    : FallbackApi(bangumi, 120));
        });

        await Assert.ThrowsAsync<BilibiliApiResponseException>(() =>
            DiscoverFallbackAsync(client, bangumi, new PlaybackDiscoveryRequest(80, 30280, true, false)));

        Assert.Contains(requests, request => request.RequestAddress.Contains("qn=112", StringComparison.Ordinal));
        Assert.DoesNotContain(requests, request => request.RequestAddress.Contains("qn=116", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellingIntermediateProbeDoesNotContinueToHigherQuality(bool bangumi)
    {
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var requests = new List<BilibiliHttpRequest>();
        var client = new StubBilibiliApiClient(async (request, _) =>
        {
            requests.Add(request);
            if (request.RequestAddress.Contains("qn=112", StringComparison.Ordinal))
            {
                await caller.CancelAsync().ConfigureAwait(false);
                caller.Token.ThrowIfCancellationRequested();
            }

            return IsPlaybackPage(request)
                ? FallbackPage(bangumi).Replace("\"id\":80", "\"id\":120", StringComparison.Ordinal)
                : FallbackApi(bangumi, 120);
        });
        var discovery = new PlaybackDiscoveryRequest(80, 30280, true, false);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => bangumi
            ? client.GetBangumiPlaybackDiscoveryAsync(1, "BV1fixture", 2, 3489, discovery, caller.Token)
            : client.GetVideoPlaybackDiscoveryAsync(KeyProvider, WbiTimeProvider, 1, "BV1fixture", 2, 1, discovery, caller.Token));

        Assert.Contains("qn=112", requests[^1].RequestAddress, StringComparison.Ordinal);
        Assert.DoesNotContain(requests, request => request.RequestAddress.Contains("qn=116", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DirectLargeViewDiscoverySkipsAudioProbeWhenPreferredAudioIsPresent(bool bangumi)
    {
        var requests = new List<BilibiliHttpRequest>();
        var client = new StubBilibiliApiClient((request, _) =>
        {
            requests.Add(request);
            return Task.FromResult(IsPlaybackPage(request)
                ? FallbackPage(bangumi)
                : FallbackApi(bangumi, 122));
        });

        var discovered = await DiscoverFallbackAsync(client, bangumi, new PlaybackDiscoveryRequest(122, 30280, true, true));

        Assert.Equal(2, requests.Count);
        Assert.Contains("qn=122", requests[1].RequestAddress, StringComparison.Ordinal);
        Assert.Contains(30280, discovered!.Availability!.Audio);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DirectLargeViewDiscoverySupplementsMissingPreferredAudio(bool bangumi)
    {
        var requests = new List<BilibiliHttpRequest>();
        var client = new StubBilibiliApiClient((request, _) =>
        {
            requests.Add(request);
            if (IsPlaybackPage(request))
            {
                return Task.FromResult(FallbackPage(bangumi).Replace("30280", "30232", StringComparison.Ordinal));
            }

            return Task.FromResult(request.RequestAddress.Contains("qn=122", StringComparison.Ordinal)
                ? FallbackApi(bangumi, 122)
                : FallbackApi(bangumi, 120).Replace("30232", "30280", StringComparison.Ordinal));
        });
        var request = new PlaybackDiscoveryRequest(122, 30280, true, true);

        var discovered = await DiscoverFallbackAsync(client, bangumi, request);

        Assert.Equal(3, requests.Count);
        Assert.Contains("qn=122", requests[1].RequestAddress, StringComparison.Ordinal);
        Assert.Contains("qn=127", requests[2].RequestAddress, StringComparison.Ordinal);
        Assert.Contains(discovered!.Availability!.Video, video => video.Quality == 122);
        Assert.Contains(30280, discovered.Availability.Audio);
        Assert.False(request.NeedsApiSupplement(discovered.Availability));

        var selection = new FinalizedPlaybackSelection(122, 12, 30280, PlayUrlStreamKind.Dash, true);
        var selected = bangumi
            ? await client.GetBangumiFinalizedPlaybackAsync(1, "BV1fixture", 2, 3489, selection, TestContext.Current.CancellationToken)
            : await client.GetVideoFinalizedPlaybackAsync(Keys, 1702204169, 1, "BV1fixture", 2, 1, selection, TestContext.Current.CancellationToken);
        Assert.Equal(122, Assert.Single(selected!.Dash.Video).Id);
        Assert.Equal(30280, Assert.Single(selected.Dash.Audio).Id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DirectLargeViewAudioProbeFailureDoesNotConfirmAnAudioDowngrade(bool bangumi)
    {
        var requests = new List<BilibiliHttpRequest>();
        var client = new StubBilibiliApiClient((request, _) =>
        {
            requests.Add(request);
            return Task.FromResult(IsPlaybackPage(request)
                ? FallbackPage(bangumi).Replace("30280", "30232", StringComparison.Ordinal)
                : request.RequestAddress.Contains("qn=122", StringComparison.Ordinal)
                    ? FallbackApi(bangumi, 122)
                    : """{"code":-10403,"message":"temporary failure"}""");
        });

        await Assert.ThrowsAsync<BilibiliApiResponseException>(() =>
            DiscoverFallbackAsync(client, bangumi, new PlaybackDiscoveryRequest(122, 30280, true, true)));

        Assert.Contains(requests, request => request.RequestAddress.Contains("qn=127", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FinalizedUpgradeRetainsAudioFromEarlierQualityProbe(bool bangumi)
    {
        var requests = new List<BilibiliHttpRequest>();
        var client = new StubBilibiliApiClient((request, _) =>
        {
            requests.Add(request);
            if (IsPlaybackPage(request))
            {
                return Task.FromResult(FallbackPage(bangumi).Replace("\"id\":80", "\"id\":120", StringComparison.Ordinal)
                    .Replace("30280", "30232", StringComparison.Ordinal));
            }

            if (request.RequestAddress.Contains("qn=80", StringComparison.Ordinal))
            {
                return Task.FromResult(FallbackApi(bangumi, 120).Replace("30232", "30280", StringComparison.Ordinal));
            }

            return Task.FromResult(FallbackApi(bangumi,
                request.RequestAddress.Contains("qn=112", StringComparison.Ordinal) ? 112 : 120));
        });
        var discovered = await DiscoverFallbackAsync(client, bangumi, new PlaybackDiscoveryRequest(80, 30280, true, true));
        Assert.Contains(30280, discovered!.Availability!.Audio);
        Assert.Equal(3, requests.Count);

        var selection = new FinalizedPlaybackSelection(112, 12, 30280, PlayUrlStreamKind.Dash, true);
        var selected = bangumi
            ? await client.GetBangumiFinalizedPlaybackAsync(1, "BV1fixture", 2, 3489, selection, TestContext.Current.CancellationToken)
            : await client.GetVideoFinalizedPlaybackAsync(Keys, 1702204169, 1, "BV1fixture", 2, 1, selection, TestContext.Current.CancellationToken);

        Assert.Equal(112, Assert.Single(selected!.Dash.Video).Id);
        Assert.Equal(30280, Assert.Single(selected.Dash.Audio).Id);
        Assert.Equal(7, requests.Count);
        Assert.Contains("qn=127", requests[5].RequestAddress, StringComparison.Ordinal);
        Assert.Contains("qn=80", requests[6].RequestAddress, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OrdinaryDiscoverySupplementsLowerWebpageQualityBeforeConfirmingFallback()
    {
        var requests = new List<BilibiliHttpRequest>();
        var client = new StubBilibiliApiClient((request, _) =>
        {
            requests.Add(request);
            return Task.FromResult(request.RequestAddress.StartsWith(
                "https://www.bilibili.com/video/", StringComparison.Ordinal)
                ? """
                  <script>window.__playinfo__={"code":0,"data":{"dash":{"video":[{"id":64,"codecid":7,"base_url":"https://web.invalid/video-64"}],"audio":[{"id":30280,"base_url":"https://web.invalid/audio"}]}}}</script>
                  """
                : """
                  {"code":0,"data":{"dash":{"video":[{"id":80,"codecid":7,"base_url":"https://api.invalid/video-80"}],"audio":[]}}}
                  """);
        });

        var discovered = await client.GetVideoPlaybackDiscoveryAsync(
            KeyProvider, WbiTimeProvider, 1, "BV1fixture", 2, 1,
            new PlaybackDiscoveryRequest(80, 30280, RequireVideo: true, RequireAudio: true),
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(2, requests.Count);
        Assert.Contains("qn=80", requests[1].RequestAddress, StringComparison.Ordinal);
        Assert.Equal([80, 64], discovered!.Availability!.Video.Select(video => video.Quality).ToArray());
        Assert.Equal(PlayUrlResolutionSource.WebPage, Assert.Single(discovered.Dash.Video).ResolutionSource);
    }

    [Fact]
    public async Task OrdinaryDiscoverySkipsApiWhenSelectedWebpageVideoIsSufficient()
    {
        var requests = 0;
        var provider = new RecordingWbiKeyProvider(Keys);
        var webpage = """
            <script>window.__playinfo__={"code":0,"data":{"dash":{"video":[{"id":VIDEO_QUALITY,"codecid":7,"base_url":"https://web.invalid/video"}],"audio":[]}}}</script>
            """.Replace("VIDEO_QUALITY", "80",
                StringComparison.Ordinal);
        var client = new StubBilibiliApiClient((_, _) =>
        {
            requests++;
            return Task.FromResult(webpage);
        });

        var discovered = await client.GetVideoPlaybackDiscoveryAsync(
            provider, WbiTimeProvider, 1, "BV1fixture", 2, 1,
            new PlaybackDiscoveryRequest(80, 30280, RequireVideo: true, RequireAudio: false),
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Single(discovered!.Dash.Video);
        Assert.Equal(1, requests);
        Assert.Equal(0, provider.ValidKeyRequestCount);
    }

    [Fact]
    public async Task OrdinaryDiscoveryKeepsWebpageVideoAndSupplementsOnlyMissingAudio()
    {
        var requests = 0;
        var client = new StubBilibiliApiClient((request, _) =>
        {
            requests++;
            return Task.FromResult(request.RequestAddress.StartsWith(
                "https://www.bilibili.com/video/", StringComparison.Ordinal)
                ? """
                  <script>window.__playinfo__={"code":0,"data":{"dash":{"video":[{"id":80,"codecid":7,"base_url":"https://web.invalid/video"}],"audio":[]}}}</script>
                  """
                : """
                  {"code":0,"data":{"dash":{"video":[],"audio":[{"id":30280,"base_url":"https://api.invalid/audio"}]}}}
                  """);
        });

        var discovered = await client.GetVideoPlaybackDiscoveryAsync(
            KeyProvider, WbiTimeProvider, 1, "BV1fixture", 2, 1,
            new PlaybackDiscoveryRequest(80, 30280, RequireVideo: true, RequireAudio: true),
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(2, requests);
        Assert.Contains(30280, discovered!.Availability!.Audio);
        Assert.Equal(80, Assert.Single(discovered.Availability.Video).Quality);
    }

    [Fact]
    public async Task OrdinaryDiscoveryDoesNotTreatEmptyProbeAsConfirmedAbsence()
    {
        var requests = 0;
        var client = new StubBilibiliApiClient((request, _) =>
        {
            requests++;
            return Task.FromResult(request.RequestAddress.StartsWith(
                "https://www.bilibili.com/video/", StringComparison.Ordinal)
                ? """
                  <script>window.__playinfo__={"code":0,"data":{"dash":{"video":[{"id":64,"codecid":7,"base_url":"https://web.invalid/video"}],"audio":[]}}}</script>
                  """
                : """
                  {"code":0,"data":{"dash":{"video":[],"audio":[]}}}
                  """);
        });

        await Assert.ThrowsAsync<PlaybackResourceUnavailableException>(() => client.GetVideoPlaybackDiscoveryAsync(
            KeyProvider, WbiTimeProvider, 1, "BV1fixture", 2, 1,
            new PlaybackDiscoveryRequest(80, 30280, RequireVideo: true, RequireAudio: false),
            cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(2, requests);
    }

    [Fact]
    public async Task OrdinaryDiscoveryDoesNotTreatRejectedProbeAsConfirmedAbsence()
    {
        var requests = 0;
        var client = new StubBilibiliApiClient((request, _) =>
        {
            requests++;
            return Task.FromResult(request.RequestAddress.StartsWith(
                "https://www.bilibili.com/video/", StringComparison.Ordinal)
                ? """
                  <script>window.__playinfo__={"code":0,"data":{"dash":{"video":[{"id":64,"codecid":7,"base_url":"https://web.invalid/video"}],"audio":[]}}}</script>
                  """
                : """
                  {"code":-10403,"message":"restricted","data":null}
                  """);
        });

        await Assert.ThrowsAsync<BilibiliApiResponseException>(() => client.GetVideoPlaybackDiscoveryAsync(
            KeyProvider, WbiTimeProvider, 1, "BV1fixture", 2, 1,
            new PlaybackDiscoveryRequest(80, 30280, RequireVideo: true, RequireAudio: false),
            cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(3, requests);
    }

    [Fact]
    public async Task OrdinaryDiscoveryRefreshesWbiBeforeUsingApiSupplement()
    {
        var requests = 0;
        var provider = new RecordingWbiKeyProvider(Keys);
        var client = new StubBilibiliApiClient((request, _) =>
        {
            requests++;
            if (request.RequestAddress.StartsWith(
                    "https://www.bilibili.com/video/", StringComparison.Ordinal))
            {
                return Task.FromResult(
                    """
                    <script>window.__playinfo__={"code":0,"data":{"dash":{"video":[{"id":64,"codecid":7,"base_url":"https://web.invalid/video"}],"audio":[]}}}</script>
                    """);
            }

            return Task.FromResult(requests == 2
                ? """
                  {"code":-403,"message":"signature rejected","data":null}
                  """
                : """
                  {"code":0,"data":{"dash":{"video":[{"id":80,"codecid":7,"base_url":"https://api.invalid/video"}],"audio":[]}}}
                  """);
        });

        var discovered = await client.GetVideoPlaybackDiscoveryAsync(
            provider, WbiTimeProvider, 1, "BV1fixture", 2, 1,
            new PlaybackDiscoveryRequest(80, 30280, RequireVideo: true, RequireAudio: false),
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(3, requests);
        Assert.Equal(1, provider.RefreshCount);
        Assert.Equal([80, 64], discovered!.Availability!.Video.Select(video => video.Quality).ToArray());
    }

    [Fact]
    public async Task FinalizedOrdinaryPlaybackUsesApiAfterWebpageTransportFailure()
    {
        var requests = 0;
        var client = new StubBilibiliApiClient((request, _) =>
        {
            requests++;
            return request.RequestAddress.StartsWith(
                "https://www.bilibili.com/video/", StringComparison.Ordinal)
                ? Task.FromException<string>(new HttpRequestException("webpage unavailable"))
                : Task.FromResult(
                    """
                    {"code":0,"data":{"dash":{"video":[{"id":80,"codecid":7,"base_url":"https://api.invalid/video"}],"audio":[]}}}
                    """);
        });

        var selected = await client.GetVideoFinalizedPlaybackAsync(
            Keys, 1702204169, 1, "BV1fixture", 2, 1,
            new FinalizedPlaybackSelection(80, 7, null, PlayUrlStreamKind.Dash, true),
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(2, requests);
        Assert.Equal("https://api.invalid/video", Assert.Single(selected!.Dash.Video).BaseAddress);
    }

    [Fact]
    public async Task BangumiDiscoverySupplementsWebVideoWithApiAudio()
    {
        var requests = 0;
        var client = new StubBilibiliApiClient((_, _) =>
        {
            requests++;
            return Task.FromResult(requests == 1
                ? """
                  <script>const playurlSSRData = {"code":0,"result":{"video_info":{"dash":{"video":[{"id":80,"codecid":7,"base_url":"https://web.invalid/video"}],"audio":[]}}}};</script>
                  """
                : """
                  {"code":0,"result":{"video_info":{"dash":{"video":[],"audio":[{"id":30280,"base_url":"https://api.invalid/audio"}]}}}}
                  """);
        });

        var discovered = await client.GetBangumiPlaybackDiscoveryAsync(
            1, "BV1fixture", 2, 3489,
            new PlaybackDiscoveryRequest(80, 30280, RequireVideo: true, RequireAudio: true),
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(2, requests);
        Assert.Equal(80, Assert.Single(discovered!.Availability!.Video).Quality);
        Assert.Contains(30280, discovered.Availability.Audio);
        Assert.Equal(PlayUrlResolutionSource.Mixed, discovered.Diagnostics?.Source);
        Assert.Equal("api-supplement-selected", discovered.Diagnostics?.Outcome);
        Assert.Equal(PlayUrlResolutionSource.WebPage, Assert.Single(discovered.Dash.Video).ResolutionSource);
    }

    [Fact]
    public async Task BangumiDiscoveryChecksApiWhenWebpageOnlyHasLowerQuality()
    {
        var requests = 0;
        var client = new StubBilibiliApiClient((_, _) =>
        {
            requests++;
            return Task.FromResult(requests == 1
                ? """
                  <script>const playurlSSRData = {"code":0,"result":{"video_info":{"dash":{"video":[{"id":64,"codecid":7,"base_url":"https://web.invalid/video"}],"audio":[]}}}};</script>
                  """
                : """
                  {"code":0,"result":{"video_info":{"dash":{"video":[{"id":80,"codecid":7,"base_url":"https://api.invalid/video"}],"audio":[]}}}}
                  """);
        });

        var discovered = await client.GetBangumiPlaybackDiscoveryAsync(
            1, "BV1fixture", 2, 3489,
            new PlaybackDiscoveryRequest(80, 30280, RequireVideo: true, RequireAudio: false),
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(2, requests);
        Assert.Equal([80, 64], discovered!.Availability!.Video.Select(video => video.Quality).ToArray());
        Assert.Equal(PlayUrlResolutionSource.Mixed, discovered.Diagnostics?.Source);
    }

    [Fact]
    public async Task BangumiDiscoveryDoesNotTreatRejectedProbeAsConfirmedAbsence()
    {
        var requests = 0;
        var client = new StubBilibiliApiClient((_, _) =>
        {
            requests++;
            return Task.FromResult(requests == 1
                ? """
                  <script>const playurlSSRData = {"code":0,"result":{"video_info":{"dash":{"video":[{"id":64,"codecid":7,"base_url":"https://web.invalid/video"}],"audio":[]}}}};</script>
                  """
                : """
                  {"code":-10403,"message":"restricted","result":null}
                  """);
        });

        await Assert.ThrowsAsync<BilibiliApiResponseException>(() => client.GetBangumiPlaybackDiscoveryAsync(
            1, "BV1fixture", 2, 3489,
            new PlaybackDiscoveryRequest(80, 30280, RequireVideo: true, RequireAudio: false),
            cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(3, requests);
    }

    [Fact]
    public async Task BangumiRestoredPreferenceRequestsAndSelectsRestoredDashStream()
    {
        var requests = new List<BilibiliHttpRequest>();
        var client = new StubBilibiliApiClient((request, _) =>
        {
            requests.Add(request);
            return Task.FromResult(requests.Count % 2 == 1
                ? """
                  <script>const playurlSSRData = {"code":0,"result":{"video_info":{"dash":{"video":[{"id":112,"codecid":7,"base_url":"https://web.invalid/video"}],"audio":[]}}}};</script>
                  """
                : """
                  {"code":0,"result":{"video_info":{"dash":{"video":[{"id":100,"codecid":7,"base_url":"https://api.invalid/restored"}],"audio":[]}}}}
                  """);
        });

        var discovery = await client.GetBangumiPlaybackDiscoveryAsync(
            1, "BV1fixture", 2, 3489,
            new PlaybackDiscoveryRequest(100, 30280, RequireVideo: true, RequireAudio: false),
            TestContext.Current.CancellationToken);
        var selected = await client.GetBangumiFinalizedPlaybackAsync(
            1, "BV1fixture", 2, 3489,
            new FinalizedPlaybackSelection(100, 7, null, PlayUrlStreamKind.Dash, true),
            TestContext.Current.CancellationToken);

        Assert.Contains(discovery!.Availability!.Video, video => video.Quality == 100);
        Assert.Equal(100, Assert.Single(selected!.Dash.Video).Id);
        Assert.Equal(12240, selected.Diagnostics!.Fnval);
        Assert.All(new[] { requests[1], requests[3] }, request =>
        {
            Assert.Contains("qn=100", request.RequestAddress, StringComparison.Ordinal);
            Assert.Contains("fnval=12240", request.RequestAddress, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task BangumiEndpointUsesResultVideoInfoEnvelope()
    {
        var requests = new List<BilibiliHttpRequest>();
        var client = CreateClient(
            "playurl-bangumi-v2-result.json",
            requests.Add);

        var payload = await client.GetBangumiPlayUrlAsync(
            1,
            "BV1fixture",
            2,
            3489,
            quality: 80,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(1, Assert.Single(payload?.Durl ?? []).Order);
        Assert.Equal(2, requests.Count);
        Assert.Equal(
            "https://www.bilibili.com/bangumi/play/ep3489",
            requests[0].RequestAddress);
        var request = requests[1];
        var requestUri = new Uri(request.RequestAddress);
        Assert.Equal("/pgc/player/web/v2/playurl", requestUri.AbsolutePath);
        Assert.Contains("cid=2", requestUri.Query, StringComparison.Ordinal);
        Assert.Contains("ep_id=3489", requestUri.Query, StringComparison.Ordinal);
        Assert.Contains("qn=80", requestUri.Query, StringComparison.Ordinal);
        Assert.Contains("fourk=1", requestUri.Query, StringComparison.Ordinal);
        Assert.Contains("fnver=0", requestUri.Query, StringComparison.Ordinal);
        Assert.Contains("fnval=4048", requestUri.Query, StringComparison.Ordinal);
        Assert.Contains("bvid=BV1fixture", requestUri.Query, StringComparison.Ordinal);
        Assert.Equal("https://www.bilibili.com/bangumi/play/ep3489", request.Referer);
        Assert.Equal(80, payload?.Diagnostics?.RequestedQuality);
        Assert.Equal(4048, payload?.Diagnostics?.Fnval);
        Assert.Equal(PlayUrlResolutionSource.Api, payload?.Diagnostics?.Source);
        Assert.Equal(
            "api-fallback-selected:embedded-playback-unavailable",
            payload?.Diagnostics?.Outcome);
    }

    [Fact]
    public async Task BangumiDiscoveryUsesEmbeddedPageAsPrimarySource()
    {
        var requests = new List<BilibiliHttpRequest>();
        var client = new StubBilibiliApiClient((request, _) =>
        {
            requests.Add(request);
            return Task.FromResult(BetterEmbeddedBangumiPage);
        });

        var payload = await client.GetBangumiPlaybackDiscoveryAsync(
            1,
            "BV1fixture",
            2,
            3489,
            AnyVideoDiscovery,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(2, payload!.Dash.Video.Count);
        Assert.Contains(payload.Dash.Video, video =>
            video.Id == 112
            && video.BaseAddress == "https://media.invalid/video-112");
        Assert.Equal(
            [112, 64],
            payload.Availability!.Video.Select(video => video.Quality).ToArray());
        Assert.Single(requests);
        Assert.Equal("https://www.bilibili.com/bangumi/play/ep3489", requests[0].RequestAddress);
        Assert.Equal(requests[0].RequestAddress, requests[0].Referer);
        Assert.Equal(PlayUrlResolutionSource.WebPage, payload.Diagnostics?.Source);
        Assert.Null(payload.Diagnostics?.Fnval);
        Assert.Equal("PLAY_WHOLE", payload?.Diagnostics?.PlayDetail);
        Assert.Equal("embedded-availability-selected", payload!.Diagnostics?.Outcome);
    }

    [Fact]
    public async Task BangumiDiscoveryDoesNotCallApiWhenPageHasOrdinary1080P()
    {
        var requests = new List<BilibiliHttpRequest>();
        var client = new StubBilibiliApiClient((request, _) =>
        {
            requests.Add(request);
            return Task.FromResult(requests.Count == 1
                ? Ordinary1080EmbeddedBangumiPage
                : DegradedBangumiApiResponse);
        });

        var payload = await client.GetBangumiPlaybackDiscoveryAsync(
            1,
            "BV1fixture",
            2,
            3489,
            AnyVideoDiscovery,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Single(requests);
        Assert.Equal(2, payload!.Dash.Video.Count);
        Assert.Equal(
            [80, 64],
            payload.Availability!.Video.Select(video => video.Quality).ToArray());
        Assert.Equal(PlayUrlResolutionSource.WebPage, payload.Diagnostics?.Source);
        Assert.Equal("embedded-availability-selected", payload.Diagnostics?.Outcome);
    }

    [Fact]
    public async Task BangumiDiscoveryKeepsEmbeddedDurlManifestWithoutApiMerge()
    {
        var requests = new List<BilibiliHttpRequest>();
        var client = new StubBilibiliApiClient((request, _) =>
        {
            requests.Add(request);
            return Task.FromResult(requests.Count == 1
                ? BetterEmbeddedBangumiDurlPage
                : DegradedBangumiApiResponse);
        });

        var payload = await client.GetBangumiPlaybackDiscoveryAsync(
            1,
            "BV1fixture",
            2,
            3489,
            AnyVideoDiscovery,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Single(requests);
        Assert.Single(payload!.Durl);
        Assert.Empty(payload.Dash.Video);
        var availability = Assert.Single(payload.Availability!.Video);
        Assert.Equal(112, availability.Quality);
        Assert.Equal(PlayUrlStreamKind.Durl, availability.StreamKind);
        Assert.Equal(PlayUrlResolutionSource.WebPage, payload.Diagnostics?.Source);
        Assert.Equal("embedded-availability-selected", payload.Diagnostics?.Outcome);
    }

    [Fact]
    public void DiscoveryTreatsRequestedDurlVideoAsContainingAudio()
    {
        var request = new PlaybackDiscoveryRequest(
            80,
            30280,
            RequireVideo: true,
            RequireAudio: true);
        var availability = new PlayUrlAvailability(
        [
            new PlayUrlVideoAvailability(
                80,
                7,
                PlayUrlStreamKind.Durl,
                "1080P 高清")
        ],
        []);

        Assert.False(request.NeedsApiSupplement(availability));
    }

    [Fact]
    public void DiscoveryDoesNotTreatDurlAsAnAudioOnlyStream()
    {
        var request = new PlaybackDiscoveryRequest(
            80,
            30280,
            RequireVideo: false,
            RequireAudio: true);
        var availability = new PlayUrlAvailability(
        [
            new PlayUrlVideoAvailability(
                80,
                7,
                PlayUrlStreamKind.Durl,
                "1080P 高清")
        ],
        []);

        Assert.True(request.NeedsApiSupplement(availability));
    }

    [Fact]
    public void AvailabilityIncludesOnlyAudioTracksWithUsableUrls()
    {
        var primary = new PlayUrl
        {
            Dash = new PlayUrlDash
            {
                Video =
                [
                    new PlayUrlDashVideo
                    {
                        Id = 64,
                        CodecId = 7,
                        BaseAddress = "https://api.invalid/video-64"
                    }
                ],
                Audio = [new PlayUrlDashVideo { Id = 30280, BaseAddress = " " }],
                Dolby = new PlayUrlDashDolby
                {
                    Audio = [new PlayUrlDashVideo { Id = 30250 }]
                },
                Flac = new PlayUrlDashFlac
                {
                    Audio = new PlayUrlDashVideo { Id = 30251 }
                }
            }
        };
        var supplement = new PlayUrl
        {
            Dash = new PlayUrlDash
            {
                Video =
                [
                    new PlayUrlDashVideo
                    {
                        Id = 112,
                        CodecId = 13,
                        BaseAddress = "https://media.invalid/video-112"
                    }
                ],
                Audio =
                [
                    new PlayUrlDashVideo
                    {
                        Id = 30280,
                        BackupUrl = ["https://media.invalid/audio"]
                    }
                ],
                Dolby = new PlayUrlDashDolby
                {
                    Audio =
                    [
                        new PlayUrlDashVideo
                        {
                            Id = 30250,
                            BackupUrl = ["https://media.invalid/dolby"]
                        }
                    ]
                },
                Flac = new PlayUrlDashFlac
                {
                    Audio = new PlayUrlDashVideo
                    {
                        Id = 30251,
                        BackupUrl = ["https://media.invalid/flac"]
                    }
                }
            }
        };

        var availability = PlayUrlAvailability.Combine(primary, supplement);

        Assert.Equal([30280, 30251, 30250], availability.Audio);
    }

    [Fact]
    public void FinalizedSelectionDoesNotConsumeTheSourceForAnotherTransport()
    {
        var source = new PlayUrl
        {
            Quality = 80,
            VideoCodecid = 7,
            Durl = [new PlayUrlDurl { Order = 1, SourceAddress = "https://media.invalid/durl" }],
            Dash = new PlayUrlDash
            {
                Video = [new PlayUrlDashVideo
                {
                    Id = 80,
                    CodecId = 7,
                    BaseAddress = "https://media.invalid/dash"
                }]
            }
        };

        Assert.True(FinalizedPlaybackResolver.TrySelect(
            source,
            supplement: null,
            new FinalizedPlaybackSelection(80, 7, null, PlayUrlStreamKind.Dash, true),
            out var dash));
        Assert.True(FinalizedPlaybackResolver.TrySelect(
            source,
            supplement: null,
            new FinalizedPlaybackSelection(80, 7, null, PlayUrlStreamKind.Durl, true),
            out var durl));

        Assert.NotSame(source, dash);
        Assert.NotSame(source, durl);
        Assert.Single(source.Dash.Video);
        Assert.Single(source.Durl);
        Assert.Single(dash!.Dash.Video);
        Assert.Empty(dash.Durl);
        Assert.Empty(durl!.Dash.Video);
        Assert.Single(durl.Durl);
    }

    [Fact]
    public void DownloadSelectionKeepsOneSourceManifestAndOnlyItsUsableAudio()
    {
        var primary = new PlayUrl
        {
            Dash = new PlayUrlDash
            {
                Video =
                [
                    new PlayUrlDashVideo
                    {
                        Id = 64,
                        CodecId = 7,
                        BaseAddress = "https://api.invalid/video-64"
                    }
                ],
                Audio =
                [
                    new PlayUrlDashVideo
                    {
                        Id = 30280,
                        BaseAddress = "https://api.invalid/audio-30280"
                    }
                ],
                Dolby = new PlayUrlDashDolby
                {
                    Audio = [new PlayUrlDashVideo { Id = 30250 }]
                },
                Flac = new PlayUrlDashFlac
                {
                    Audio = new PlayUrlDashVideo
                    {
                        Id = 30251,
                        BaseAddress = "https://api.invalid/flac"
                    }
                }
            }
        };
        var supplement = new PlayUrl
        {
            Dash = new PlayUrlDash
            {
                Video =
                [
                    new PlayUrlDashVideo
                    {
                        Id = 112,
                        CodecId = 13,
                        BaseAddress = "https://media.invalid/video-112"
                    }
                ],
                Audio =
                [
                    new PlayUrlDashVideo { Id = 30280, BaseAddress = " " },
                    new PlayUrlDashVideo
                    {
                        Id = 30232,
                        BackupUrl = ["https://media.invalid/audio-30232"]
                    }
                ],
                Dolby = new PlayUrlDashDolby
                {
                    Audio =
                    [
                        new PlayUrlDashVideo
                        {
                            Id = 30250,
                            BackupUrl = ["https://media.invalid/dolby"]
                        }
                    ]
                },
                Flac = new PlayUrlDashFlac
                {
                    Audio = new PlayUrlDashVideo { Id = 30251, BaseAddress = " " }
                }
            }
        };

        var found = FinalizedPlaybackResolver.TrySelect(
            primary,
            supplement,
            new FinalizedPlaybackSelection(112, null, null, null, true),
            out var selected);

        Assert.True(found);
        Assert.NotSame(supplement, selected);
        Assert.Equal([30232], selected!.Dash.Audio.Select(audio => audio.Id));
        Assert.Equal(
            "https://media.invalid/dolby",
            Assert.Single(Assert.Single(selected.Dash.Dolby!.Audio).BackupUrl));
        Assert.Null(selected.Dash.Flac);
        Assert.DoesNotContain(
            selected.Dash.Audio,
            audio => audio.BaseAddress.Contains("api.invalid", StringComparison.Ordinal));
        Assert.Equal(2, supplement.Dash.Audio.Count);
        Assert.NotNull(supplement.Dash.Flac);
    }

    [Fact]
    public async Task BangumiDiscoveryDoesNotCreateAdvertisedQualityWithoutAStreamUrl()
    {
        var requests = 0;
        var client = new StubBilibiliApiClient((_, _) =>
        {
            requests++;
            return Task.FromResult(requests == 1
                ? """
                  <script>const playurlSSRData = {"code":0,"result":{"video_info":{"quality":112,"support_formats":[{"quality":112}],"durl":[],"dash":{"video":[{"id":112,"codecid":13}],"audio":[]}}}};</script>
                  """
                : DegradedBangumiApiResponse);
        });

        var payload = await client.GetBangumiPlaybackDiscoveryAsync(
            1,
            "BV1fixture",
            2,
            3489,
            AnyVideoDiscovery,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(64, Assert.Single(payload!.Availability!.Video).Quality);
        Assert.Equal(2, requests);
        Assert.Equal(PlayUrlResolutionSource.Api, payload.Diagnostics?.Source);
        Assert.Equal(
            "api-fallback-selected:embedded-playback-unavailable",
            payload.Diagnostics?.Outcome);
    }

    [Fact]
    public async Task BangumiDiscoveryFallsBackToApiWhenEmbeddedObjectsHaveNoUsableUrls()
    {
        var requests = 0;
        var client = new StubBilibiliApiClient((_, _) =>
        {
            requests++;
            return Task.FromResult(requests == 1
                ? """
                  <script>const playurlSSRData = {"code":0,"result":{"video_info":{"quality":112,"durl":[],"dash":{"video":[{"id":112,"codecid":13}],"audio":[]}}}};</script>
                  """
                : """
                  {"code":0,"result":{"video_info":{"quality":112,"durl":[],"dash":{"video":[{"id":112,"codecid":13,"base_url":"https://api.invalid/video-112"}],"audio":[]}}}}
                  """);
        });

        var payload = await client.GetBangumiPlaybackDiscoveryAsync(
            1,
            "BV1fixture",
            2,
            3489,
            AnyVideoDiscovery,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(2, requests);
        var availability = Assert.IsType<PlayUrlAvailability>(payload!.Availability);
        Assert.Contains(availability.Video, video =>
            video.Quality == 112
            && video.CodecId == 13
            && video.StreamKind == PlayUrlStreamKind.Dash);
        Assert.Equal(PlayUrlResolutionSource.Api, payload.Diagnostics?.Source);
        Assert.Equal(
            "api-fallback-selected:embedded-playback-unavailable",
            payload.Diagnostics?.Outcome);
    }

    [Fact]
    public async Task BangumiDownloadSelectsRequestedEmbeddedPlaybackWithoutCallingApi()
    {
        var requests = new List<BilibiliHttpRequest>();
        var client = new StubBilibiliApiClient((request, _) =>
        {
            requests.Add(request);
            return Task.FromResult(requests.Count == 1
                ? BetterEmbeddedBangumiPage
                : DegradedBangumiApiResponse);
        });

        var payload = await client.GetBangumiPlayUrlAsync(
            1,
            "BV1fixture",
            2,
            3489,
            quality: 112,
            videoCodecId: 13,
            audioId: 30280,
            streamKind: PlayUrlStreamKind.Dash,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Single(requests);
        Assert.Equal(
            "https://media.invalid/video-112",
            Assert.Single(payload!.Dash.Video).BaseAddress);
        Assert.DoesNotContain(payload.Dash.Video, video =>
            video.BaseAddress.Contains("api.invalid", StringComparison.Ordinal));
        Assert.Equal(
            "https://media.invalid/audio-30280",
            Assert.Single(payload.Dash.Audio).BaseAddress);
        Assert.Equal(PlayUrlResolutionSource.WebPage, payload.Diagnostics?.Source);
        Assert.Equal("embedded-playback-selected", payload.Diagnostics?.Outcome);
    }

    [Fact]
    public async Task BangumiDownloadFallsBackToApiWhenEmbeddedPlaybackCannotSatisfySelection()
    {
        var requests = new List<BilibiliHttpRequest>();
        var client = new StubBilibiliApiClient((request, _) =>
        {
            requests.Add(request);
            return Task.FromResult(requests.Count == 1
                ? Ordinary1080EmbeddedBangumiPage
                : """
                  {"code":0,"result":{"video_info":{"quality":74,"accept_quality":[112,80,74],"support_formats":[{"quality":112},{"quality":80},{"quality":74}],"durl":[],"dash":{"video":[{"id":74,"codecid":7,"base_url":"https://api.invalid/video-74"}],"audio":[{"id":30280,"base_url":"https://api.invalid/audio-30280"}]}}}}
                  """);
        });

        var payload = await client.GetBangumiPlayUrlAsync(
            1,
            "BV1fixture",
            2,
            3489,
            quality: 74,
            videoCodecId: 7,
            audioId: 30280,
            streamKind: PlayUrlStreamKind.Dash,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(2, requests.Count);
        Assert.Equal(
            "https://www.bilibili.com/bangumi/play/ep3489",
            requests[0].RequestAddress);
        Assert.Contains("qn=74", requests[1].RequestAddress, StringComparison.Ordinal);
        Assert.Equal("https://api.invalid/video-74", Assert.Single(payload!.Dash.Video).BaseAddress);
        Assert.Equal(
            "https://api.invalid/audio-30280",
            Assert.Single(payload.Dash.Audio).BaseAddress);
        Assert.Equal(PlayUrlResolutionSource.Api, payload.Diagnostics?.Source);
        Assert.Equal(
            "api-fallback-selected:embedded-playback-selection-unavailable",
            payload.Diagnostics?.Outcome);
    }

    [Theory]
    [InlineData(80, null, null, null)]
    [InlineData(112, 12, 30280, PlayUrlStreamKind.Dash)]
    [InlineData(112, 13, 30251, PlayUrlStreamKind.Dash)]
    [InlineData(112, 13, 30280, PlayUrlStreamKind.Durl)]
    public async Task BangumiDownloadClassifiesUnavailableSelection(
        int quality,
        int? videoCodecId,
        int? audioId,
        PlayUrlStreamKind? streamKind)
    {
        var requests = new List<BilibiliHttpRequest>();
        var client = new StubBilibiliApiClient((request, _) =>
        {
            requests.Add(request);
            return Task.FromResult(requests.Count == 1
                ? BetterEmbeddedBangumiPage
                : DegradedBangumiApiResponse);
        });

        var exception = await Assert.ThrowsAsync<PlaybackSelectionUnavailableException>(() =>
            client.GetBangumiPlayUrlAsync(
                1,
                "BV1fixture",
                2,
                3489,
                quality,
                videoCodecId,
                audioId,
                streamKind,
                cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(audioId == 30251 ? 4 : 2, requests.Count);
        Assert.Equal(quality, exception.Quality);
        Assert.Equal(videoCodecId, exception.VideoCodecId);
        Assert.Equal(audioId, exception.AudioId);
        Assert.Equal(streamKind, exception.StreamKind);
    }

    [Fact]
    public async Task BangumiDownloadKeepsVideoAndAudioFromTheirActualSources()
    {
        var requests = 0;
        var client = new StubBilibiliApiClient((_, _) =>
        {
            requests++;
            return Task.FromResult(requests == 1
                ? """
                  <script>const playurlSSRData = {"code":0,"result":{"video_info":{"quality":64,"durl":[],"dash":{"video":[{"id":64,"codecid":7,"base_url":"https://media.invalid/video-64"}],"audio":[{"id":30280,"base_url":"https://media.invalid/audio-30280"}]}}}};</script>
                  """
                : """
                  {"code":0,"result":{"video_info":{"quality":112,"durl":[],"dash":{"video":[{"id":112,"codecid":13,"base_url":"https://api.invalid/video-112"}],"audio":[{"id":30232,"base_url":"https://api.invalid/audio-30232"}]}}}}
                  """);
        });

        var selected = await client.GetBangumiPlayUrlAsync(
            1,
            "BV1fixture",
            2,
            3489,
            quality: 112,
            videoCodecId: 13,
            audioId: 30280,
            streamKind: PlayUrlStreamKind.Dash,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(2, requests);
        Assert.Equal(
            "https://api.invalid/video-112",
            Assert.Single(selected!.Dash.Video).BaseAddress);
        Assert.Equal(
            PlayUrlResolutionSource.Api,
            Assert.Single(selected.Dash.Video).ResolutionSource);
        Assert.Equal(
            "https://media.invalid/audio-30280",
            Assert.Single(selected.Dash.Audio).BaseAddress);
        Assert.Equal(
            PlayUrlResolutionSource.WebPage,
            Assert.Single(selected.Dash.Audio).ResolutionSource);
        Assert.Equal(PlayUrlResolutionSource.Mixed, selected.Diagnostics?.Source);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void BangumiPendingSelectionAcceptsVideoOnlyFromEitherSingleSource(
        bool videoIsPrimary)
    {
        var videoOnly = CreateDashVideoOnlyPlayback();
        var audioOnly = CreateDashAudioOnlyPlayback();

        var found = FinalizedPlaybackResolver.TrySelect(
            videoIsPrimary ? videoOnly : audioOnly,
            videoIsPrimary ? audioOnly : videoOnly,
            new FinalizedPlaybackSelection(112, 13, null, PlayUrlStreamKind.Dash, true),
            out var selected);

        Assert.True(found);
        Assert.NotSame(videoOnly, selected);
        Assert.Equal(112, Assert.Single(selected!.Dash.Video).Id);
        Assert.Empty(selected.Dash.Audio);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void BangumiPendingSelectionAcceptsAudioOnlyFromEitherSingleSource(
        bool audioIsPrimary)
    {
        var videoOnly = CreateDashVideoOnlyPlayback();
        var audioOnly = CreateDashAudioOnlyPlayback();

        var found = FinalizedPlaybackResolver.TrySelect(
            audioIsPrimary ? audioOnly : videoOnly,
            audioIsPrimary ? videoOnly : audioOnly,
            new FinalizedPlaybackSelection(112, 13, 30280, PlayUrlStreamKind.Dash, false),
            out var selected);

        Assert.True(found);
        Assert.NotSame(audioOnly, selected);
        Assert.Empty(selected!.Dash.Video);
        Assert.Equal(30280, Assert.Single(selected.Dash.Audio).Id);
    }

    [Fact]
    public void FinalizedSelectionAcceptsExactDashVideoAndAudioAcrossSources()
    {
        var found = FinalizedPlaybackResolver.TrySelect(
            CreateDashVideoOnlyPlayback(),
            CreateDashAudioOnlyPlayback(),
            new FinalizedPlaybackSelection(112, 13, 30280, PlayUrlStreamKind.Dash, true),
            out var selected);

        Assert.True(found);
        Assert.Equal(112, Assert.Single(selected!.Dash.Video).Id);
        Assert.Equal(30280, Assert.Single(selected.Dash.Audio).Id);
    }

    [Fact]
    public void BangumiPendingSelectionRejectsRequestWithoutPendingComponents()
    {
        var found = FinalizedPlaybackResolver.TrySelect(
            CreateDashVideoOnlyPlayback(),
            CreateDashAudioOnlyPlayback(),
            new FinalizedPlaybackSelection(112, 13, null, PlayUrlStreamKind.Dash, false),
            out var selected);

        Assert.False(found);
        Assert.Null(selected);
    }

    [Fact]
    public async Task BangumiDownloadFallsBackToApiWhenPageHasNoEmbeddedPlayback()
    {
        var requests = new List<BilibiliHttpRequest>();
        var client = new StubBilibiliApiClient((request, _) =>
        {
            requests.Add(request);
            return Task.FromResult(requests.Count == 1
                ? "<html><body>No embedded playback</body></html>"
                : """
                  {"code":0,"result":{"video_info":{"quality":74,"accept_quality":[112,74],"support_formats":[{"quality":112},{"quality":74}],"durl":[],"dash":{"video":[{"id":74,"codecid":7,"base_url":"https://api.invalid/video-74"}],"audio":[{"id":30280,"base_url":"https://api.invalid/audio"}]}}}}
                  """);
        });

        var payload = await client.GetBangumiPlayUrlAsync(
            1,
            "BV1fixture",
            2,
            3489,
            quality: 74,
            videoCodecId: 7,
            audioId: 30280,
            streamKind: PlayUrlStreamKind.Dash,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(2, requests.Count);
        Assert.Contains("qn=74", requests[1].RequestAddress, StringComparison.Ordinal);
        Assert.Equal(74, Assert.Single(payload!.Dash.Video).Id);
        Assert.Equal(PlayUrlResolutionSource.Api, payload.Diagnostics?.Source);
        Assert.Equal(
            "api-fallback-selected:embedded-playback-unavailable",
            payload.Diagnostics?.Outcome);
    }

    [Fact]
    public async Task BangumiDownloadSelectsOneCompleteDurlManifest()
    {
        var requests = new List<BilibiliHttpRequest>();
        var client = new StubBilibiliApiClient((request, _) =>
        {
            requests.Add(request);
            return Task.FromResult(requests.Count == 1
                ? BetterEmbeddedBangumiDurlPage
                : DegradedBangumiApiResponse);
        });

        var payload = await client.GetBangumiPlayUrlAsync(
            1,
            "BV1fixture",
            2,
            3489,
            quality: 112,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(112, payload!.Quality);
        Assert.Equal(
            "https://media.invalid/durl-112",
            Assert.Single(payload.Durl).SourceAddress);
        Assert.Empty(payload.Dash.Video);
        Assert.Single(requests);
        Assert.Equal(PlayUrlResolutionSource.WebPage, payload.Diagnostics?.Source);
        Assert.Equal("embedded-playback-selected", payload.Diagnostics?.Outcome);
    }

    [Fact]
    public async Task BangumiSelectionWithUnspecifiedKindFallsBackWhenDurlLacksRequestedAudio()
    {
        var requests = new List<BilibiliHttpRequest>();
        var client = new StubBilibiliApiClient((request, _) =>
        {
            requests.Add(request);
            return Task.FromResult(requests.Count == 1
                ? BetterEmbeddedBangumiDurlPage
                : """
                  {"code":0,"result":{"video_info":{"quality":112,"video_codecid":7,"durl":[],"dash":{"video":[{"id":112,"codecid":7,"base_url":"https://api.invalid/video-112"}],"audio":[{"id":30280,"base_url":"https://api.invalid/audio-30280"}]}}}}
                  """);
        });

        var selected = await client.GetBangumiPlayUrlAsync(
            1,
            "BV1fixture",
            2,
            3489,
            quality: 112,
            videoCodecId: 7,
            audioId: 30280,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(2, requests.Count);
        Assert.Empty(selected!.Durl);
        Assert.Equal("https://api.invalid/video-112", Assert.Single(selected.Dash.Video).BaseAddress);
        Assert.Equal("https://api.invalid/audio-30280", Assert.Single(selected.Dash.Audio).BaseAddress);
        Assert.Equal(PlayUrlResolutionSource.Api, selected.Diagnostics?.Source);
    }

    [Fact]
    public async Task BangumiDiscoveryFallsBackToApiWhenWebPageTimesOut()
    {
        var requests = 0;
        var timeoutToken = new CancellationToken(canceled: true);
        var client = new StubBilibiliApiClient((_, _) =>
        {
            requests++;
            return requests == 1
                ? Task.FromCanceled<string>(timeoutToken)
                : Task.FromResult(DegradedBangumiApiResponse);
        });

        var payload = await client.GetBangumiPlaybackDiscoveryAsync(
            1,
            "BV1fixture",
            2,
            3489,
            AnyVideoDiscovery,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(64, Assert.Single(payload!.Availability!.Video).Quality);
        Assert.Equal(2, requests);
        Assert.Equal(PlayUrlResolutionSource.Api, payload.Diagnostics?.Source);
        Assert.Equal(
            "api-fallback-selected:web-request-timeout",
            payload.Diagnostics?.Outcome);
    }

    [Fact]
    public async Task BangumiDownloadFallsBackToApiWhenWebPageTimesOut()
    {
        var requests = 0;
        var timeoutToken = new CancellationToken(canceled: true);
        var client = new StubBilibiliApiClient((_, _) =>
        {
            requests++;
            return requests == 1
                ? Task.FromCanceled<string>(timeoutToken)
                : Task.FromResult(
                    """
                    {"code":0,"result":{"video_info":{"quality":112,"durl":[],"dash":{"video":[{"id":112,"codecid":13,"base_url":"https://api.invalid/video-112"}],"audio":[{"id":30280,"base_url":"https://api.invalid/audio-30280"}]}}}}
                    """);
        });

        var payload = await client.GetBangumiPlayUrlAsync(
            1,
            "BV1fixture",
            2,
            3489,
            quality: 112,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(2, requests);
        Assert.Equal(112, Assert.Single(payload!.Dash.Video).Id);
        Assert.Equal(PlayUrlResolutionSource.Api, payload.Diagnostics?.Source);
        Assert.Equal(
            "api-fallback-selected:web-request-timeout",
            payload.Diagnostics?.Outcome);
    }

    [Theory]
    [InlineData(true, "HttpRequestException:http:503")]
    [InlineData(false, "BilibiliHttpRequestException:request:Transport:HttpRequestException:transport:NameResolutionError")]
    public async Task BangumiDownloadFallsBackToApiWhenWebPageRequestFails(bool hasStatus, string reason)
    {
        var requests = 0;
        var expected = hasStatus
            ? new HttpRequestException("private-page", null, System.Net.HttpStatusCode.ServiceUnavailable)
            : new BilibiliHttpRequestException("private-page", BilibiliHttpFailureKind.Transport,
                innerException: new HttpRequestException(HttpRequestError.NameResolutionError, "private-endpoint"));
        var client = new StubBilibiliApiClient((_, _) =>
        {
            requests++;
            return requests == 1
                ? Task.FromException<string>(expected)
                : Task.FromResult(
                    """
                    {"code":0,"result":{"video_info":{"quality":112,"durl":[],"dash":{"video":[{"id":112,"codecid":13,"base_url":"https://api.invalid/video-112"}],"audio":[{"id":30280,"base_url":"https://api.invalid/audio-30280"}]}}}}
                    """);
        });

        var payload = await client.GetBangumiPlayUrlAsync(
            1,
            "BV1fixture",
            2,
            3489,
            quality: 112,
            videoCodecId: 13,
            audioId: 30280,
            streamKind: PlayUrlStreamKind.Dash,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(2, requests);
        Assert.Equal(112, Assert.Single(payload!.Dash.Video).Id);
        Assert.Equal(PlayUrlResolutionSource.Api, payload.Diagnostics?.Source);
        Assert.Equal(
            $"api-fallback-selected:web-request-failed:{reason}",
            payload.Diagnostics?.Outcome);
    }

    [Fact]
    public async Task BangumiDiscoveryPropagatesCallerCancellation()
    {
        var requests = 0;
        using var caller = new CancellationTokenSource();
        var client = new StubBilibiliApiClient(async (_, _) =>
        {
            requests++;
            await caller.CancelAsync().ConfigureAwait(false);
            return await Task.FromCanceled<string>(caller.Token).ConfigureAwait(false);
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            client.GetBangumiPlaybackDiscoveryAsync(
                1,
                "BV1fixture",
                2,
                3489,
                AnyVideoDiscovery,
                cancellationToken: caller.Token));

        Assert.Equal(1, requests);
    }

    [Fact]
    public async Task BangumiDiscoveryUsesWebPageForLegitimate720PResponse()
    {
        var requests = new List<BilibiliHttpRequest>();
        var client = new StubBilibiliApiClient((request, _) =>
        {
            requests.Add(request);
            return Task.FromResult(
                """
                <script>const playurlSSRData = {"code":0,"result":{"video_info":{"quality":64,"accept_quality":[64,32,16],"support_formats":[{"quality":64}],"durl":[],"dash":{"video":[{"id":64,"codecid":7,"base_url":"https://media.invalid/video-64"}],"audio":[{"id":30280,"base_url":"https://media.invalid/audio"}]}}}};</script>
                """);
        });

        var payload = await client.GetBangumiPlaybackDiscoveryAsync(
            1,
            "BV1fixture",
            2,
            3489,
            AnyVideoDiscovery,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(64, Assert.Single(payload?.Dash.Video ?? []).Id);
        Assert.Single(requests);
        Assert.Equal(PlayUrlResolutionSource.WebPage, payload?.Diagnostics?.Source);
        Assert.Equal("embedded-availability-selected", payload?.Diagnostics?.Outcome);
    }

    [Theory]
    [MemberData(nameof(EmbeddedBangumiPlaybackShapes))]
    public void EmbeddedBangumiPlaybackShapesNormalizeToVideoInfo(string webpage)
    {
        var parsed = BangumiPlaybackResolver.TryParseEmbeddedPayload(
            webpage,
            "embedded-test",
            out var payload,
            out var playDetail);

        Assert.True(parsed);
        Assert.Equal(112, Assert.Single(payload?.Dash.Video ?? []).Id);
        Assert.Equal("PLAY_WHOLE", playDetail);
    }

    [Fact]
    public void EmbeddedBangumiPlaybackRejectsNonSuccessEnvelope()
    {
        const string webpage =
            """
            <script>
            const playurlSSRData = {
              "code": -10403,
              "message": "restricted",
              "result": {
                "video_info": {
                  "durl": [],
                  "dash": {
                    "video": [{"id":112}],
                    "audio": [{"id":30280}]
                  }
                }
              }
            };
            </script>
            """;

        var parsed = BangumiPlaybackResolver.TryParseEmbeddedPayload(
            webpage,
            "embedded-test",
            out var payload,
            out _);

        Assert.False(parsed);
        Assert.Null(payload);
    }

    [Fact]
    public void EmbeddedBangumiPlaybackRejectsPlayVideoTypePreview()
    {
        const string webpage =
            """
            <script>
            const playurlSSRData = {
              "code": 0,
              "result": {
                "play_video_type": "preview",
                "video_info": {
                  "durl": [],
                  "dash": {
                    "video": [{"id":112}],
                    "audio": [{"id":30280}]
                  }
                }
              }
            };
            </script>
            """;

        var parsed = BangumiPlaybackResolver.TryParseEmbeddedPayload(
            webpage,
            "embedded-test",
            out var payload,
            out _);

        Assert.False(parsed);
        Assert.Null(payload);
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(-1L)]
    public async Task BangumiEndpointRejectsInvalidEpisodeIdBeforeRequest(long episodeId)
    {
        var requestCount = 0;
        var client = CreateClient(
            "playurl-bangumi-v2-result.json",
            _ => requestCount++);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            client.GetBangumiPlayUrlAsync(
                1,
                "BV1fixture",
                2,
                episodeId,
                cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(0, requestCount);
    }

    [Fact]
    public void BangumiV2MissingVideoInfoThrowsTypedContractFailure()
    {
        var response = new BangumiPlayUrlV2Origin
        {
            Result = new BangumiPlayUrlV2Result()
        };

        var exception = Assert.Throws<BilibiliApiResponseException>(() =>
            BangumiPlayUrlV2Contract.SelectPayload(response, "bangumi-v2"));

        Assert.Equal("bangumi-v2", exception.Operation);
        Assert.Contains("result.video_info", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(NullBangumiMediaPayloads))]
    public async Task BangumiV2NullMediaKindIsAbsentWhenAnotherKindIsPlayable(
        string responseBody)
    {
        var client = CreateClientFromBody(responseBody);

        var payload = await client.GetBangumiPlaybackDiscoveryAsync(
            1,
            "BV1fixture",
            2,
            3489,
            AnyVideoDiscovery,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.NotNull(payload);
        Assert.True(payload.Availability?.HasPlayableMedia);
    }

    [Fact]
    public async Task BangumiV2EmptyPlaybackCollectionsAreUnavailable()
    {
        var client = CreateClientFromBody(
            """
            {"code":0,"message":"success","result":{"video_info":{"durl":[],"dash":{"video":[],"audio":[]}}}}
            """);

        var exception = await Assert.ThrowsAsync<PlaybackResourceUnavailableException>(() =>
            client.GetBangumiPlayUrlAsync(
                1,
                "BV1fixture",
                2,
                3489,
                cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(nameof(VideoStreamApi.GetBangumiPlayUrlAsync), exception.Operation);
    }

    [Fact]
    public async Task BangumiV2DashOnlyPayloadRemainsValid()
    {
        var client = CreateClientFromBody(
            """
            {"code":0,"message":"success","result":{"video_info":{"dash":{"video":[{"id":80,"codecid":7,"base_url":"https://media.invalid/video-80"}],"audio":[{"id":30280,"base_url":"https://media.invalid/audio-30280"}]}}}}
            """);

        var payload = await client.GetBangumiPlayUrlAsync(
            1,
            "BV1fixture",
            2,
            3489,
            quality: 80,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(80, Assert.Single(payload?.Dash.Video ?? []).Id);
        Assert.Equal(30280, Assert.Single(payload?.Dash.Audio ?? []).Id);
    }

    [Fact]
    public async Task CheeseEndpointUsesDataEnvelope()
    {
        var client = CreateClient("playurl-cheese-data.json");

        var payload = await client.GetCheesePlayUrlAsync(
            1,
            "BV1fixture",
            2,
            3489,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(30280, Assert.Single(payload?.Dash.Audio ?? []).Id);
    }

    [Fact]
    public async Task BangumiV2FullPlaybackRemainsValid()
    {
        var client = CreateClientFromBody(
            """
            {"code":0,"message":"success","result":{"video_info":{"quality":80,"video_codecid":7,"is_preview":0,"durl":[{"order":1,"url":"https://media.invalid/segment.flv"}],"dash":{"video":[],"audio":[]}}}}
            """);

        var payload = await client.GetBangumiPlayUrlAsync(
            1,
            "BV1fixture",
            2,
            3489,
            quality: 80,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(payload?.IsPreview);
        Assert.Single(payload?.Durl ?? []);
    }

    [Fact]
    public async Task BangumiV2PlayCheckPreviewIsRejected()
    {
        var client = CreateClient("playurl-bangumi-v2-preview.json");

        var exception = await Assert.ThrowsAsync<BilibiliApiResponseException>(() =>
            client.GetBangumiPlayUrlAsync(
                1,
                "BV1fixture",
                2,
                3489,
                cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(nameof(VideoStreamApi.GetBangumiPlayUrlAsync), exception.Operation);
        Assert.Contains("preview-only", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task BangumiV2ApiErrorRemainsApiResponseFailure()
    {
        var requests = 0;
        var client = new StubBilibiliApiClient((_, _) =>
        {
            requests++;
            return Task.FromResult(
                """
                {"code":-10403,"message":"restricted","result":{"video_info":{"durl":[],"dash":{"video":[],"audio":[]}}}}
                """);
        });

        var exception = await Assert.ThrowsAsync<BilibiliApiResponseException>(() =>
            client.GetBangumiPlayUrlAsync(
                1,
                "BV1fixture",
                2,
                3489,
                cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(nameof(VideoStreamApi.GetBangumiPlayUrlAsync), exception.Operation);
        Assert.Equal(-10403, exception.Code);
        Assert.Equal(3, requests);
    }

    [Fact]
    public async Task BangumiNotFoundResponseIsNotRetried()
    {
        var requests = 0;
        var client = new StubBilibiliApiClient((request, _) =>
        {
            requests++;
            return Task.FromResult(request.RequestAddress.StartsWith(
                "https://www.bilibili.com/bangumi/play/",
                StringComparison.Ordinal)
                ? "<html></html>"
                : "{\"code\":-404,\"message\":\"not found\"}");
        });

        var exception = await Assert.ThrowsAsync<BilibiliApiResponseException>(() =>
            client.GetBangumiPlayUrlAsync(
                1,
                "BV1fixture",
                2,
                3489,
                cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(-404, exception.Code);
        Assert.Equal(2, requests);
    }

    [Fact]
    public async Task BangumiV2IsPreviewFlagIsRejected()
    {
        var client = CreateClientFromBody(
            """
            {"code":0,"message":"success","result":{"video_info":{"is_preview":1,"durl":[{"order":1}],"dash":{"video":[],"audio":[]}}}}
            """);

        var exception = await Assert.ThrowsAsync<BilibiliApiResponseException>(() =>
            client.GetBangumiPlayUrlAsync(
                1,
                "BV1fixture",
                2,
                3489,
                cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(nameof(VideoStreamApi.GetBangumiPlayUrlAsync), exception.Operation);
        Assert.Contains("preview-only", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OrdinaryVideoEndpointClassifiesEmptyDataAsUnavailable()
    {
        var client = CreateClient("playurl-empty-data.json");

        var exception = await Assert.ThrowsAsync<PlaybackResourceUnavailableException>(() =>
            client.GetVideoPlayUrlAsync(
                Keys,
                1702204169,
                1,
                "BV1fixture",
                2,
                cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(nameof(VideoStreamApi.GetVideoPlayUrlAsync), exception.Operation);
    }

    [Fact]
    public async Task OrdinaryVideoEndpointAcceptsVideoWhenAudioIsExplicitlyNull()
    {
        var client = CreateClientFromBody(
            """
            {"code":0,"data":{"dash":{"video":[{"id":80,"codecid":7,"base_url":"https://media.invalid/video"}],"audio":null}}}
            """);

        var playback = await client.GetVideoPlayUrlAsync(
            Keys,
            1702204169,
            1,
            "BV1fixture",
            2,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(80, Assert.Single(PlayUrlAvailability.From(playback!).Video).Quality);
        Assert.Empty(playback!.Dash.Audio);
    }

    [Fact]
    public async Task OrdinaryVideoEndpointRejectsPreviewEvenWithUsableMedia()
    {
        var requests = 0;
        var client = new StubBilibiliApiClient((_, _) =>
        {
            requests++;
            return Task.FromResult(
                """
                {"code":0,"data":{"is_preview":true,"dash":{"video":[{"id":80,"codecid":7,"base_url":"https://media.invalid/video"}],"audio":[]}}}
                """);
        });

        var failure = await Assert.ThrowsAsync<BilibiliApiResponseException>(() =>
            client.GetVideoPlayUrlAsync(
                Keys,
                1702204169,
                1,
                "BV1fixture",
                2,
                cancellationToken: TestContext.Current.CancellationToken));

        Assert.Contains("preview-only", failure.Message, StringComparison.Ordinal);
        Assert.Equal(2, requests);
    }

    [Fact]
    public async Task OrdinaryVideoEndpointDoesNotTreatInvalidAddressAsMedia()
    {
        var requests = 0;
        var client = new StubBilibiliApiClient((_, _) =>
        {
            requests++;
            return Task.FromResult(
                """
                {"code":0,"data":{"dash":{"video":[{"id":80,"codecid":7,"base_url":"not-a-media-url"}],"audio":[]}}}
                """);
        });

        await Assert.ThrowsAsync<PlaybackResourceUnavailableException>(() =>
            client.GetVideoPlayUrlAsync(
                Keys,
                1702204169,
                1,
                "BV1fixture",
                2,
                cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(1, requests);
    }

    [Fact]
    public async Task OrdinaryVideoEndpointRetriesApiCodeFailureOnce()
    {
        var requests = 0;
        var body = await File.ReadAllTextAsync(
            Path.Combine(SampleDirectory, "playurl-video-data.json"),
            TestContext.Current.CancellationToken);
        var client = new StubBilibiliApiClient((_, _) =>
        {
            requests++;
            return requests == 1
                ? Task.FromResult("{\"code\":-500,\"message\":\"temporary\"}")
                : Task.FromResult(body);
        });

        var playback = await client.GetVideoPlayUrlAsync(
            Keys,
            1702204169,
            1,
            "BV1fixture",
            2,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(80, Assert.Single(playback!.Dash.Video).Id);
        Assert.Equal(2, requests);
    }

    [Fact]
    public async Task OrdinaryVideoEndpointLeavesWbiRejectionToKeyRefresh()
    {
        var requests = 0;
        var client = new StubBilibiliApiClient((_, _) =>
        {
            requests++;
            return Task.FromResult("{\"code\":-403,\"message\":\"stale signature\"}");
        });

        var failure = await Assert.ThrowsAsync<BilibiliApiResponseException>(() =>
            client.GetVideoPlayUrlAsync(
                Keys,
                1702204169,
                1,
                "BV1fixture",
                2,
                cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(-403, failure.Code);
        Assert.Equal(1, requests);
    }

    [Fact]
    public async Task OrdinaryVideoEndpointRetriesTransportFailureOnceAndPreservesFailure()
    {
        var requests = 0;
        var client = new StubBilibiliApiClient((_, _) =>
        {
            requests++;
            return Task.FromException<string>(new HttpRequestException("temporary"));
        });

        await Assert.ThrowsAsync<HttpRequestException>(() =>
            client.GetVideoPlayUrlAsync(
                Keys,
                1702204169,
                1,
                "BV1fixture",
                2,
                cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(2, requests);
    }

    [Fact]
    public async Task OrdinaryVideoEndpointPreservesTransportOwnerTerminalFailure()
    {
        var requests = 0;
        var client = new StubBilibiliApiClient((_, _) =>
        {
            requests++;
            return Task.FromException<string>(new BilibiliHttpRequestException(
                "transport retries exhausted",
                BilibiliHttpFailureKind.Transport));
        });

        var failure = await Assert.ThrowsAsync<BilibiliHttpRequestException>(() =>
            client.GetVideoPlayUrlAsync(
                Keys,
                1702204169,
                1,
                "BV1fixture",
                2,
                cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(BilibiliHttpFailureKind.Transport, failure.FailureKind);
        Assert.Equal(1, requests);
    }

    [Fact]
    public async Task OrdinaryVideoEndpointRecoversFromTransientTransportFailure()
    {
        var requests = 0;
        var body = await File.ReadAllTextAsync(
            Path.Combine(SampleDirectory, "playurl-video-data.json"),
            TestContext.Current.CancellationToken);
        var client = new StubBilibiliApiClient((_, _) =>
        {
            requests++;
            return requests == 1
                ? Task.FromException<string>(new HttpRequestException("temporary"))
                : Task.FromResult(body);
        });

        var playback = await client.GetVideoPlayUrlAsync(
            Keys,
            1702204169,
            1,
            "BV1fixture",
            2,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(80, Assert.Single(playback!.Dash.Video).Id);
        Assert.Equal(2, requests);
    }

    [Fact]
    public async Task OrdinaryVideoEndpointRetriesNonCallerTimeoutOnce()
    {
        var requests = 0;
        var body = await File.ReadAllTextAsync(
            Path.Combine(SampleDirectory, "playurl-video-data.json"),
            TestContext.Current.CancellationToken);
        var timeoutToken = new CancellationToken(canceled: true);
        var client = new StubBilibiliApiClient((_, _) =>
        {
            requests++;
            return requests == 1
                ? Task.FromCanceled<string>(timeoutToken)
                : Task.FromResult(body);
        });

        var playback = await client.GetVideoPlayUrlAsync(
            Keys,
            1702204169,
            1,
            "BV1fixture",
            2,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(80, Assert.Single(playback!.Dash.Video).Id);
        Assert.Equal(2, requests);
    }

    [Fact]
    public async Task OrdinaryVideoEndpointDoesNotRetryCallerCancellation()
    {
        var requests = 0;
        using var caller = new CancellationTokenSource();
        var client = new StubBilibiliApiClient(async (_, _) =>
        {
            requests++;
            await caller.CancelAsync().ConfigureAwait(false);
            return await Task.FromCanceled<string>(caller.Token).ConfigureAwait(false);
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            client.GetVideoPlayUrlAsync(
                Keys,
                1702204169,
                1,
                "BV1fixture",
                2,
                cancellationToken: caller.Token));

        Assert.Equal(1, requests);
    }

    private static PlayUrlOrigin ReadSample(string name)
    {
        return JsonConvert.DeserializeObject<PlayUrlOrigin>(
                   File.ReadAllText(Path.Combine(SampleDirectory, name)))
               ?? throw new InvalidDataException($"Sample '{name}' did not deserialize.");
    }

    private static PlayUrl CreateDashVideoOnlyPlayback() =>
        new()
        {
            Dash = new PlayUrlDash
            {
                Video =
                [
                    new PlayUrlDashVideo
                    {
                        Id = 112,
                        CodecId = 13,
                        BaseAddress = "https://media.invalid/video-112"
                    }
                ]
            }
        };

    private static PlayUrl CreateDashAudioOnlyPlayback() =>
        new()
        {
            Dash = new PlayUrlDash
            {
                Audio =
                [
                    new PlayUrlDashVideo
                    {
                        Id = 30280,
                        BaseAddress = "https://media.invalid/audio-30280"
                    }
                ]
            }
        };

    public static TheoryData<string> NullBangumiMediaPayloads => new()
    {
        {
            """
            {"code":0,"message":"success","result":{"video_info":{"durl":null,"dash":{"video":[{"id":80,"codecid":7,"base_url":"https://media.invalid/video"}],"audio":null}}}}
            """
        },
        {
            """
            {"code":0,"message":"success","result":{"video_info":{"quality":80,"video_codecid":7,"durl":[{"order":1,"url":"https://media.invalid/segment"}],"dash":null}}}
            """
        },
        {
            """
            {"code":0,"message":"success","result":{"video_info":{"durl":[],"dash":{"video":null,"audio":[{"id":30280,"base_url":"https://media.invalid/audio"}]}}}}
            """
        },
        {
            """
            {"code":0,"message":"success","result":{"video_info":{"durl":[],"dash":{"video":[{"id":80,"codecid":7,"base_url":"https://media.invalid/video"}],"audio":null}}}}
            """
        }
    };

    public static TheoryData<string> EmbeddedBangumiPlaybackShapes => new()
    {
        """
        <script>const playurlSSRData = {"code":0,"result":{"play_check":{"play_detail":"PLAY_WHOLE"},"video_info":{"durl":[],"dash":{"video":[{"id":112,"codecid":7,"base_url":"https://media.invalid/video"}],"audio":[{"id":30280,"base_url":"https://media.invalid/audio"}]}}}};</script>
        """,
        """
        <script>const playurlSSRData = {"code":0,"raw":{"data":{"play_check":{"play_detail":"PLAY_WHOLE"},"video_info":{"durl":[],"dash":{"video":[{"id":112,"codecid":7,"base_url":"https://media.invalid/video"}],"audio":[{"id":30280,"base_url":"https://media.invalid/audio"}]}}}}};</script>
        """,
        """
        <script>const playurlSSRData = {"data":{"code":0,"result":{"play_check":{"play_detail":"PLAY_WHOLE"},"video_info":{"durl":[],"dash":{"video":[{"id":112,"codecid":7,"base_url":"https://media.invalid/video"}],"audio":[{"id":30280,"base_url":"https://media.invalid/audio"}]}}}}};</script>
        """
    };

    private const string DegradedBangumiApiResponse =
        """
        {"code":0,"result":{"play_check":{"play_detail":"PLAY_WHOLE"},"video_info":{"quality":64,"accept_quality":[112,80,64],"support_formats":[{"quality":112,"need_login":true,"need_vip":true},{"quality":80},{"quality":64}],"durl":[],"dash":{"video":[{"id":64,"codecid":7,"base_url":"https://api.invalid/video-64"}],"audio":[{"id":30280,"base_url":"https://api.invalid/audio-30280"}]}}}}
        """;

    private const string BetterEmbeddedBangumiPage =
        """
        <html><script>const playurlSSRData = {"data":{"code":0,"result":{"play_check":{"play_detail":"PLAY_WHOLE"},"video_info":{"quality":112,"accept_quality":[112,80,64],"support_formats":[{"quality":112}],"durl":[],"dash":{"video":[{"id":112,"codecid":13,"base_url":"https://media.invalid/video-112"},{"id":64,"codecid":7,"base_url":"https://media.invalid/video-64"}],"audio":[{"id":30280,"base_url":"https://media.invalid/audio-30280"}]}}}}};</script></html>
        """;

    private const string Ordinary1080EmbeddedBangumiPage =
        """
        <html><script>const playurlSSRData = {"data":{"code":0,"result":{"play_check":{"play_detail":"PLAY_WHOLE"},"video_info":{"quality":80,"accept_quality":[80,64],"support_formats":[{"quality":80},{"quality":64}],"durl":[],"dash":{"video":[{"id":80,"codecid":7,"base_url":"https://media.invalid/video-80"},{"id":64,"codecid":7,"base_url":"https://media.invalid/video-64"}],"audio":[{"id":30280,"base_url":"https://media.invalid/audio-30280"}]}}}}};</script></html>
        """;

    private const string BetterEmbeddedBangumiDurlPage =
        """
        <html><script>const playurlSSRData = {"data":{"code":0,"result":{"play_check":{"play_detail":"PLAY_WHOLE"},"video_info":{"quality":112,"video_codecid":7,"accept_quality":[112,64],"support_formats":[{"quality":112},{"quality":64}],"durl":[{"order":1,"url":"https://media.invalid/durl-112"}],"dash":{"video":[],"audio":[]}}}}};</script></html>
        """;

    private static StubBilibiliApiClient CreateClient(
        string sampleName,
        Action<BilibiliHttpRequest>? observeRequest = null)
    {
        var body = File.ReadAllText(Path.Combine(SampleDirectory, sampleName));
        return new StubBilibiliApiClient((request, _) =>
        {
            observeRequest?.Invoke(request);
            return Task.FromResult(body);
        });
    }

    private static StubBilibiliApiClient CreateClientFromBody(string body) =>
        new((_, _) => Task.FromResult(body));

    private sealed class StaticWbiKeyProvider(WbiKeys keys) : IWbiKeyProvider
    {
        public Task<WbiKeys> GetValidKeysAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(keys);
        }

        public Task<WbiKeys> RefreshAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(keys);
        }
    }

    private sealed class RecordingWbiKeyProvider(WbiKeys keys) : IWbiKeyProvider
    {
        public int ValidKeyRequestCount { get; private set; }

        public int RefreshCount { get; private set; }

        public Task<WbiKeys> GetValidKeysAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ValidKeyRequestCount++;
            return Task.FromResult(keys);
        }

        public Task<WbiKeys> RefreshAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            RefreshCount++;
            return Task.FromResult(keys);
        }
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null && !File.Exists(Path.Combine(directory.FullName, "DownKyi.sln")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName
               ?? throw new DirectoryNotFoundException("Could not locate the repository root.");
    }
}
