using DownKyi.Application.Settings;
using DownKyi.Core.BiliApi.BiliUtils;
using DownKyi.Core.BiliApi.VideoStream;
using DownKyi.Core.BiliApi.VideoStream.Models;
using DownKyi.Infrastructure.Settings;
using DownKyi.Presentation;
using DownKyi.Services.Video;

namespace DownKyi.Tests;

public sealed class VideoPagePlaybackMapperTests : IDisposable
{
    private readonly string _directory = Path.Combine(
        Path.GetTempPath(),
        "downkyi-video-page-playback-mapper-tests",
        Guid.NewGuid().ToString("N"));

    [Fact]
    public void DownloadSnapshotRetainsCompletedQualityProbes()
    {
        var page = new VideoPage
        {
            PlaybackAvailability = new PlayUrlAvailability(
                [new PlayUrlVideoAvailability(120, 12, PlayUrlStreamKind.Dash, "4K")],
                [])
            {
                ProbedVideoQualities = [80, 112, 116]
            }
        };
        var quality = new VideoQuality { Quality = 120, SelectedVideoCodec = "HEVC" };
        page.SetAutomaticVideoQuality(quality, new PlaybackQualityMatch(120, 120, PlaybackQualityMatchKind.Exact));
        page.SetAutomaticAudioQuality("FLAC", new PlaybackQualityMatch(30251, 30251, PlaybackQualityMatchKind.Exact));
        var notifications = 0;
        page.PropertyChanged += (_, _) => notifications++;
        var snapshot = VideoDownloadSnapshot.Capture(
            new VideoInfoView(),
            [new VideoSection { VideoPages = [page] }], isAll: true, out _);
        var copy = Assert.Single(Assert.Single(snapshot.Sections).VideoPages);
        var availability = copy.PlaybackAvailability;
        Assert.Equal(page.VideoQualityMatch, copy.VideoQualityMatch);
        Assert.Equal(page.AudioQualityMatch, copy.AudioQualityMatch);
        Assert.Equal("FLAC", copy.AudioQualityFormat);
        Assert.NotSame(quality, copy.VideoQuality);
        quality.Quality = 80;
        Assert.Equal(120, copy.VideoQuality!.Quality);
        copy.Name = "background";
        Assert.Equal(0, notifications);

        Assert.NotNull(availability);
        Assert.Equal([80, 112, 116], availability.ProbedVideoQualities);
        Assert.False(new PlaybackDiscoveryRequest(80, 30280, true, false).NeedsApiSupplement(availability));
    }

    [Fact]
    public void AudioOnlyPlaybackRemainsSelectableWithoutVideoQuality()
    {
        var page = new VideoPage();
        var playUrl = new PlayUrl
        {
            Dash = new PlayUrlDash
            {
                Audio = [new PlayUrlDashVideo
                {
                    Id = 30280,
                    BaseAddress = "https://media.invalid/audio.m4s"
                }]
            }
        };

        VideoPagePlaybackMapper.ApplyPlayUrl(
            playUrl,
            page,
            CreateSettings(videoQuality: 80, isVip: true));

        Assert.True(page.HasPlayback);
        Assert.Null(page.VideoQuality);
        Assert.Equal("高质量", page.AudioQualityFormat);
    }

    [Fact]
    public void PlaybackWithoutDurationKeepsDetailDuration()
    {
        var page = new VideoPage { Duration = "14m8s" };
        var playUrl = new PlayUrl
        {
            Dash = new PlayUrlDash
            {
                Audio = [new PlayUrlDashVideo
                {
                    Id = 30280,
                    BaseAddress = "https://media.invalid/audio.m4s"
                }]
            }
        };

        VideoPagePlaybackMapper.ApplyPlayUrl(
            playUrl,
            page,
            CreateSettings(videoQuality: 80, isVip: true));

        Assert.Equal("14m8s", page.Duration);
    }

    [Fact]
    public void ApplyPlayUrlFallsBackToHevcWhenAvcIsUnavailableAtHighestQuality()
    {
        Directory.CreateDirectory(_directory);
        using var settingsStore = new SettingsStore(Path.Combine(_directory, "settings.json"));
        var settings = settingsStore.Current with
        {
            Video = settingsStore.Current.Video with
            {
                Quality = 127,
                VideoCodecs = 7
            },
            User = settingsStore.Current.User with
            {
                Mid = 1,
                IsLogin = true,
                IsVip = true
            }
        };
        var playUrl = new PlayUrl
        {
            Dash = new PlayUrlDash
            {
                Video =
                [
                    new PlayUrlDashVideo
                    {
                        Id = 126,
                        CodecId = 12,
                        BaseAddress = "https://media.invalid/video-126"
                    },
                    new PlayUrlDashVideo
                    {
                        Id = 80,
                        CodecId = 7,
                        BaseAddress = "https://media.invalid/video-80"
                    }
                ]
            },
            SupportFormats =
            [
                new PlayUrlSupportFormat { Quality = 126, NewDescription = "杜比视界" },
                new PlayUrlSupportFormat { Quality = 80, NewDescription = "1080P 高清" }
            ]
        };
        var page = new VideoPage();

        VideoPagePlaybackMapper.ApplyPlayUrl(playUrl, page, settings);

        Assert.Equal(126, page.VideoQuality!.Quality);
        Assert.Equal("杜比视界", page.VideoQuality!.QualityFormat);
        Assert.Equal("H.265/HEVC", page.VideoQuality!.SelectedVideoCodec);
    }

    [Fact]
    public void ApplyPlayUrlPreservesHevcFallbackWhenAv1IsUnavailable()
    {
        Directory.CreateDirectory(_directory);
        using var settingsStore = new SettingsStore(Path.Combine(_directory, "settings.json"));
        var settings = settingsStore.Current with
        {
            Video = settingsStore.Current.Video with
            {
                Quality = 127,
                VideoCodecs = 13
            },
            User = settingsStore.Current.User with
            {
                Mid = 1,
                IsLogin = true,
                IsVip = true
            }
        };
        var playUrl = new PlayUrl
        {
            Dash = new PlayUrlDash
            {
                Video =
                [
                    new PlayUrlDashVideo
                    {
                        Id = 80,
                        CodecId = 7,
                        BaseAddress = "https://media.invalid/video-80-avc"
                    },
                    new PlayUrlDashVideo
                    {
                        Id = 80,
                        CodecId = 12,
                        BaseAddress = "https://media.invalid/video-80-hevc"
                    }
                ]
            },
            SupportFormats =
            [
                new PlayUrlSupportFormat { Quality = 80, NewDescription = "1080P 高清" }
            ]
        };
        var page = new VideoPage();

        VideoPagePlaybackMapper.ApplyPlayUrl(playUrl, page, settings);

        Assert.Equal(80, page.VideoQuality!.Quality);
        Assert.Equal("H.265/HEVC", page.VideoQuality!.SelectedVideoCodec);
    }

    [Fact]
    public void Preferred720PDoesNotHideHigherAvailableQualities()
    {
        var settings = CreateSettings(videoQuality: 64, isVip: true);
        var playUrl = CreatePlayUrl(120, 112, 80, 64);
        var page = new VideoPage();

        VideoPagePlaybackMapper.ApplyPlayUrl(playUrl, page, settings);

        Assert.Equal([120, 112, 80, 64], page.PlaybackAvailability!.Video.Select(video => video.Quality));
        Assert.Equal(64, page.VideoQuality!.Quality);
        Assert.Equal(PlaybackQualityMatchKind.Exact, page.VideoQualityMatch!.Kind);
    }

    [Fact]
    public void Preferred720PRemainsSelectedAfterHigherFallbackQualityIsMerged()
    {
        var settings = CreateSettings(videoQuality: 64, isVip: true);
        var page = new VideoPage();
        var playUrl = CreatePlayUrl(112, 64);

        VideoPagePlaybackMapper.ApplyPlayUrl(playUrl, page, settings);

        Assert.Equal(
            [112, 64],
            page.PlaybackAvailability!.Video.Select(video => video.Quality));
        Assert.Equal(64, page.VideoQuality!.Quality);
    }

    [Fact]
    public void HigherOnlyFallbackQualitySelectsNearestHigherWithoutConfirmation()
    {
        var settings = CreateSettings(videoQuality: 80, isVip: true);
        var page = new VideoPage();

        VideoPagePlaybackMapper.ApplyPlayUrl(CreatePlayUrl(116, 112), page, settings);

        Assert.Equal([116, 112], page.PlaybackAvailability!.Video.Select(video => video.Quality));
        Assert.Equal(112, page.VideoQuality!.Quality);
        Assert.Equal(PlaybackQualityMatchKind.Higher, page.VideoQualityMatch!.Kind);
        Assert.False(page.VideoQualityMatch.RequiresLowerQualityConfirmation);
    }

    [Fact]
    public void DurlPlaybackIsMappedWhenDashContainerIsEmpty()
    {
        var settings = CreateSettings(videoQuality: 112, isVip: true);
        var playUrl = new PlayUrl
        {
            Quality = 112,
            VideoCodecid = 7,
            Durl =
            [
                new PlayUrlDurl
                {
                    Order = 1,
                    SourceAddress = "https://media.invalid/video-112.flv"
                }
            ],
            Dash = new PlayUrlDash()
        };
        var page = new VideoPage();

        VideoPagePlaybackMapper.ApplyPlayUrl(playUrl, page, settings);

        Assert.Equal(112, Assert.Single(page.PlaybackAvailability!.Video).Quality);
        Assert.Equal(112, page.VideoQuality!.Quality);
        Assert.Equal("H.264/AVC", page.VideoQuality!.SelectedVideoCodec);
        Assert.True(page.VideoQuality!.IsDurl);
    }

    [Theory]
    [InlineData(120, PlaybackQualityMatchKind.Higher)]
    [InlineData(122, PlaybackQualityMatchKind.Exact)]
    public void LargeView4KIsSelectedAndNamedWhenOrdinary4KIsAbsent(
        int requestedQuality,
        PlaybackQualityMatchKind expectedKind)
    {
        var playUrl = CreatePlayUrl(122, 80);
        playUrl.SupportFormats = [];
        var page = new VideoPage();

        VideoPagePlaybackMapper.ApplyPlayUrl(
            playUrl,
            page,
            CreateSettings(requestedQuality, isVip: true));

        Assert.Equal(122, page.VideoQuality!.Quality);
        Assert.Equal("大视界 4K · SDR 增强", page.VideoQuality.QualityFormat);
        Assert.Equal("H.264/AVC", page.VideoQuality.SelectedVideoCodec);
        Assert.Equal(expectedKind, page.VideoQualityMatch!.Kind);
        Assert.False(page.VideoQualityMatch.RequiresLowerQualityConfirmation);
    }

    [Fact]
    public void AvailabilityMapsDashAndDurlWithoutMixingTheirManifests()
    {
        var settings = CreateSettings(videoQuality: 112, isVip: true);
        var playUrl = new PlayUrl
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
                ]
            },
            Availability = new PlayUrlAvailability(
            [
                new PlayUrlVideoAvailability(
                    112,
                    7,
                    PlayUrlStreamKind.Durl,
                    "1080P 高码率"),
                new PlayUrlVideoAvailability(
                    64,
                    7,
                    PlayUrlStreamKind.Dash,
                    "720P 高清")
            ],
            [30280])
        };
        var page = new VideoPage();

        VideoPagePlaybackMapper.ApplyPlayUrl(playUrl, page, settings);

        Assert.Equal([112, 64], page.PlaybackAvailability!.Video.Select(video => video.Quality));
        Assert.Equal(112, page.VideoQuality!.Quality);
        Assert.True(page.VideoQuality!.IsDurl);
        Assert.Empty(playUrl.Durl);
        Assert.Equal(64, Assert.Single(playUrl.Dash.Video).Id);
    }

    [Fact]
    public void EmptyAvailabilityDoesNotFallBackToUnverifiedRawStreams()
    {
        var settings = CreateSettings(videoQuality: 112, isVip: true);
        var playUrl = new PlayUrl
        {
            Dash = new PlayUrlDash
            {
                Video = [new PlayUrlDashVideo { Id = 112, CodecId = 13 }]
            },
            Availability = new PlayUrlAvailability([], [])
        };
        var page = new VideoPage();

        VideoPagePlaybackMapper.ApplyPlayUrl(playUrl, page, settings);

        Assert.Null(page.VideoQuality);
        Assert.Empty(page.PlaybackAvailability!.Video);
    }

    [Fact]
    public void MissingPreferredQualitySelectsHighestAvailableQualityBelowIt()
    {
        var settings = CreateSettings(videoQuality: 116, isVip: true);
        var page = new VideoPage();

        VideoPagePlaybackMapper.ApplyPlayUrl(CreatePlayUrl(112, 80, 64), page, settings);

        Assert.Equal(112, page.VideoQuality!.Quality);
        Assert.Equal(PlaybackQualityMatchKind.Lower, page.VideoQualityMatch!.Kind);
        Assert.True(page.VideoQualityMatch.RequiresLowerQualityConfirmation);
    }

    [Fact]
    public void SupplementationReappliesPreferredCodecAfterAutomaticFallback()
    {
        var baseline = CreateSettings(videoQuality: 80, isVip: true);
        var settings = baseline with
        {
            Video = baseline.Video with
            {
                VideoCodecs = 12
            }
        };
        var initial = CreatePlayUrl(80);
        initial.Dash.Video =
        [
            new PlayUrlDashVideo
            {
                Id = 80,
                CodecId = 7,
                BaseAddress = "https://media.invalid/video-80-avc"
            }
        ];
        var supplemented = CreatePlayUrl(80);
        supplemented.Dash.Video =
        [
            new PlayUrlDashVideo
            {
                Id = 80,
                CodecId = 7,
                BaseAddress = "https://media.invalid/video-80-avc"
            },
            new PlayUrlDashVideo
            {
                Id = 80,
                CodecId = 12,
                BaseAddress = "https://media.invalid/video-80-hevc"
            }
        ];
        var page = new VideoPage();

        VideoPagePlaybackMapper.ApplyPlayUrl(initial, page, settings);
        Assert.Equal("H.264/AVC", page.VideoQuality!.SelectedVideoCodec);

        VideoPagePlaybackMapper.ApplyPlayUrl(
            supplemented,
            page,
            settings);

        Assert.Equal("H.265/HEVC", page.VideoQuality!.SelectedVideoCodec);
    }

    [Fact]
    public void SupplementationReappliesPreferredAudioAfterAutomaticFallback()
    {
        var baseline = CreateSettings(videoQuality: 80, isVip: true);
        var settings = baseline with
        {
            Video = baseline.Video with { AudioQuality = 30280 }
        };
        var initial = CreatePlayUrl(80);
        initial.Dash.Audio =
        [
            new PlayUrlDashVideo
            {
                Id = 30232,
                BaseAddress = "https://media.invalid/audio-30232"
            }
        ];
        var supplemented = CreatePlayUrl(80);
        supplemented.Dash.Audio =
        [
            new PlayUrlDashVideo
            {
                Id = 30280,
                BaseAddress = "https://media.invalid/audio-30280"
            },
            new PlayUrlDashVideo
            {
                Id = 30232,
                BaseAddress = "https://media.invalid/audio-30232"
            }
        ];
        var page = new VideoPage();

        VideoPagePlaybackMapper.ApplyPlayUrl(initial, page, settings);
        Assert.Equal("中质量", page.AudioQualityFormat);
        Assert.NotNull(page.AudioQualityMatch);

        VideoPagePlaybackMapper.ApplyPlayUrl(
            supplemented,
            page,
            settings);

        Assert.Equal("高质量", page.AudioQualityFormat);
    }

    [Fact]
    public void ServerProvidedVipQualityIsNotHiddenByCachedAccountState()
    {
        var settings = CreateSettings(videoQuality: 127, isVip: false);
        var page = new VideoPage();

        VideoPagePlaybackMapper.ApplyPlayUrl(CreatePlayUrl(112), page, settings);

        Assert.Equal(112, Assert.Single(page.PlaybackAvailability!.Video).Quality);
        Assert.Equal(112, page.VideoQuality!.Quality);
    }

    [Fact]
    public void AudioPreferenceSelectsWithoutFilteringHigherAvailableQualities()
    {
        var baseline = CreateSettings(videoQuality: 80, isVip: true);
        var settings = baseline with
        {
            Video = baseline.Video with
            {
                AudioQuality = 30232
            }
        };
        var playUrl = CreatePlayUrl(80);
        playUrl.Dash.Audio =
        [
            new PlayUrlDashVideo
            {
                Id = 30280,
                BaseAddress = "https://media.invalid/audio-30280"
            },
            new PlayUrlDashVideo
            {
                Id = 30232,
                BaseAddress = "https://media.invalid/audio-30232"
            },
            new PlayUrlDashVideo
            {
                Id = 30216,
                BaseAddress = "https://media.invalid/audio-30216"
            }
        ];
        var page = new VideoPage();

        VideoPagePlaybackMapper.ApplyPlayUrl(playUrl, page, settings);

        Assert.Equal([30280, 30232, 30216], page.PlaybackAvailability!.Audio);
        Assert.Equal("中质量", page.AudioQualityFormat);
        Assert.Equal(PlaybackQualityMatchKind.Exact, page.AudioQualityMatch!.Kind);
    }

    [Fact]
    public void HigherOnlyAudioSelectsNearestHigherWithoutConfirmation()
    {
        var baseline = CreateSettings(videoQuality: 80, isVip: true);
        var settings = baseline with
        {
            Video = baseline.Video with { AudioQuality = 30232 }
        };
        var playUrl = CreatePlayUrl(80);
        playUrl.Dash.Audio =
        [
            new PlayUrlDashVideo
            {
                Id = 30280,
                BaseAddress = "https://media.invalid/audio-30280"
            },
            new PlayUrlDashVideo
            {
                Id = 30250,
                BaseAddress = "https://media.invalid/audio-30250"
            },
            new PlayUrlDashVideo
            {
                Id = 30251,
                BaseAddress = "https://media.invalid/audio-30251"
            }
        ];
        var page = new VideoPage();

        VideoPagePlaybackMapper.ApplyPlayUrl(playUrl, page, settings);

        Assert.Equal("高质量", page.AudioQualityFormat);
        Assert.Equal(PlaybackQualityMatchKind.Higher, page.AudioQualityMatch!.Kind);
        Assert.False(page.AudioQualityMatch.RequiresLowerQualityConfirmation);
    }

    [Fact]
    public void LowerOnlyAudioSelectsNearestLowerForConfirmation()
    {
        var settings = CreateSettings(videoQuality: 80, isVip: true);
        var playUrl = CreatePlayUrl(80);
        playUrl.Dash.Audio =
        [
            new PlayUrlDashVideo
            {
                Id = 30232,
                BaseAddress = "https://media.invalid/audio-30232"
            },
            new PlayUrlDashVideo
            {
                Id = 30216,
                BaseAddress = "https://media.invalid/audio-30216"
            }
        ];
        var page = new VideoPage();

        VideoPagePlaybackMapper.ApplyPlayUrl(playUrl, page, settings);

        Assert.Equal("中质量", page.AudioQualityFormat);
        Assert.Equal(PlaybackQualityMatchKind.Lower, page.AudioQualityMatch!.Kind);
        Assert.True(page.AudioQualityMatch.RequiresLowerQualityConfirmation);
    }

    [Theory]
    [InlineData(31250, 30250, "Dolby Atmos")]
    [InlineData(31251, 30251, "Hi-Res无损")]
    public void PersistedPremiumAudioPreferenceMatchesPlaybackQuality(
        int settingsQuality,
        int playbackQuality,
        string expectedName)
    {
        var baseline = CreateSettings(videoQuality: 80, isVip: true);
        var settings = baseline with
        {
            Video = baseline.Video with { AudioQuality = settingsQuality }
        };
        var playUrl = CreatePlayUrl(80);
        playUrl.Dash.Audio =
        [
            new PlayUrlDashVideo
            {
                Id = 30280,
                BaseAddress = "https://media.invalid/audio-30280"
            },
            new PlayUrlDashVideo
            {
                Id = playbackQuality,
                BaseAddress = $"https://media.invalid/audio-{playbackQuality}"
            }
        ];
        var page = new VideoPage();

        VideoPagePlaybackMapper.ApplyPlayUrl(playUrl, page, settings);

        Assert.Contains(
            PlaybackQualityCatalog.GetAudioPreferences(),
            quality => quality.Id == settingsQuality && quality.Name == expectedName);
        Assert.Equal(expectedName, page.AudioQualityFormat);
        Assert.Equal(playbackQuality, page.AudioQualityMatch!.RequestedQuality);
        Assert.Equal(playbackQuality, page.AudioQualityMatch.SelectedQuality);
        Assert.Equal(PlaybackQualityMatchKind.Exact, page.AudioQualityMatch.Kind);
    }

    [Fact]
    public void CapabilitySummaryContainsOnlySanitizedPlaybackMetadata()
    {
        var settings = CreateSettings(videoQuality: 64, isVip: true);
        var playUrl = CreatePlayUrl(64);
        playUrl.AcceptQuality = [112, 80, 64];
        playUrl.SupportFormats =
        [
            new PlayUrlSupportFormat
            {
                Quality = 112,
                NeedLogin = true,
                NeedVip = true
            }
        ];
        playUrl.Dash.Video =
        [
            new PlayUrlDashVideo
            {
                Id = 64,
                CodecId = 7,
                BaseAddress = "https://media.invalid/private-token"
            }
        ];
        playUrl.Diagnostics = new PlayUrlDiagnostics(
            127,
            4048,
            "PLAY_WHOLE\r\nforged",
            PlayUrlResolutionSource.Api,
            "embedded-playback-unavailable");
        playUrl.IsDrm = true;
        playUrl.DrmTechType = 2;
        playUrl.Dash.Video[0].WidevinePssh = "private-initialization-data";
        playUrl.Availability = new PlayUrlAvailability(
        [
            new PlayUrlVideoAvailability(
                112,
                13,
                PlayUrlStreamKind.Durl,
                "1080P+")
        ],
        []);

        var summary = VideoPagePlaybackMapper.BuildCapabilitySummary(playUrl, settings);

        Assert.Contains("configuredQuality=64", summary, StringComparison.Ordinal);
        Assert.Contains("requestedQuality=127", summary, StringComparison.Ordinal);
        Assert.Contains("playbackSource=Api", summary, StringComparison.Ordinal);
        Assert.Contains("resolution=embedded-playback-unavailable", summary, StringComparison.Ordinal);
        Assert.Contains("supportQuality=[112(login=True,vip=True)]", summary, StringComparison.Ordinal);
        Assert.Contains("dashVideoIds=[64]", summary, StringComparison.Ordinal);
        Assert.Contains("availableVideo=[112:13:Durl]", summary, StringComparison.Ordinal);
        Assert.Contains("protection=[Payload(isDrm=True,drmTechType=2,widevineVideo=[64],widevineAudio=[])]", summary, StringComparison.Ordinal);
        Assert.DoesNotContain("private-initialization-data", summary, StringComparison.Ordinal);
        Assert.DoesNotContain("media.invalid", summary, StringComparison.Ordinal);
        Assert.DoesNotContain('\r', summary);
        Assert.DoesNotContain('\n', summary);
    }

    [Fact]
    public void CapabilitySummaryDistinguishesProtectionMarkersFromDifferentSources()
    {
        var playUrl = CreatePlayUrl(80);
        var supplement = CreatePlayUrl(122);
        supplement.IsDrm = true;
        supplement.DrmTechType = 2;
        supplement.Dash.Video[0].WidevinePssh = "private-pssh";
        playUrl.Diagnostics = new PlayUrlDiagnostics(127, 4048, "PLAY_WHOLE", PlayUrlResolutionSource.Mixed, "api-supplement-selected")
        {
            Protection =
            [
                PlayUrlProtectionDiagnostics.From(playUrl, PlayUrlResolutionSource.WebPage),
                PlayUrlProtectionDiagnostics.From(supplement, PlayUrlResolutionSource.Api)
            ]
        };

        var summary = VideoPagePlaybackMapper.BuildCapabilitySummary(playUrl, CreateSettings(122, isVip: true));

        Assert.Contains("WebPage(isDrm=unknown,drmTechType=unknown,widevineVideo=[],widevineAudio=[])", summary, StringComparison.Ordinal);
        Assert.Contains("Api(isDrm=True,drmTechType=2,widevineVideo=[122],widevineAudio=[])", summary, StringComparison.Ordinal);
        Assert.DoesNotContain("private-pssh", summary, StringComparison.Ordinal);
        Assert.DoesNotContain("media.invalid", summary, StringComparison.Ordinal);
    }

    private ApplicationSettings CreateSettings(int videoQuality, bool isVip)
    {
        Directory.CreateDirectory(_directory);
        using var settingsStore = new SettingsStore(Path.Combine(_directory, $"settings-{Guid.NewGuid():N}.json"));
        return settingsStore.Current with
        {
            Video = settingsStore.Current.Video with
            {
                Quality = videoQuality,
                VideoCodecs = 7
            },
            User = settingsStore.Current.User with
            {
                Mid = isVip ? 1 : -1,
                IsLogin = isVip,
                IsVip = isVip
            }
        };
    }

    private static PlayUrl CreatePlayUrl(params int[] qualities)
    {
        return new PlayUrl
        {
            Dash = new PlayUrlDash
            {
                Video = qualities
                    .Select(quality => new PlayUrlDashVideo
                    {
                        Id = quality,
                        CodecId = 7,
                        BaseAddress = $"https://media.invalid/video-{quality}"
                    })
                    .ToArray()
            },
            SupportFormats = qualities
                .Select(quality => new PlayUrlSupportFormat
                {
                    Quality = quality,
                    NewDescription = $"Quality {quality}"
                })
                .ToArray()
        };
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }
}
