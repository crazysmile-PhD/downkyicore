using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Collections.Specialized;
using System.Linq;
using CommunityToolkit.Mvvm.Input;
using DownKyi.Application.Desktop;
using DownKyi.Application.FileName;
using DownKyi.Application.Settings;
using DownKyi.Commands;
using DownKyi.Core.BiliApi.BiliUtils;
using DownKyi.Core.FileName;
using DownKyi.Domain.Downloads;
using DownKyi.Models;
using DownKyi.Utils;
using Microsoft.Extensions.Logging;

namespace DownKyi.ViewModels.Settings;

internal sealed class FfmpegHardwareAccelerationItem
{
    public string Name { get; init; } = string.Empty;
    public FfmpegHardwareAcceleration Value { get; init; }
}

internal partial class VideoViewModel : ViewModelBase
{
    public const string Tag = "PageSettingsVideo";

    private bool _isOnNavigatedTo;
    private readonly IFilePickerService _filePickerService;
    private readonly ILogger<VideoViewModel> _logger;
    private readonly ISettingsStore _settingsStore;

    public VideoViewModel(
        IDesktopInteractionContext desktopInteractions,
        IFilePickerService filePickerService,
        ISettingsStore settingsStore,
        ILogger<VideoViewModel> logger) : base(desktopInteractions)
    {
        _filePickerService = filePickerService ?? throw new ArgumentNullException(nameof(filePickerService));
        _settingsStore = settingsStore ?? throw new ArgumentNullException(nameof(settingsStore));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        #region 属性初始化

        VideoCodecs = PlaybackQualityCatalog.GetCodecIds();

        VideoQualityList = PlaybackQualityCatalog.GetResolutions();

        AudioQualityList = PlaybackQualityCatalog.GetAudioPreferences();

        SelectedFileName.CollectionChanged += OnFileNameChanged;

        foreach (var item in Enum.GetValues<FileNamePart>()
                     .Where(item => item != FileNamePart.None))
        {
            var display = DisplayFileNamePart(item);
            OptionalFields.Add(new DisplayFileNamePart { Id = item, Title = display });
        }

        SelectedOptionalField = -1;

        FileNamePartTimeFormatList = new List<string>
        {
            "yyyy-MM-dd",
            "yyyy.MM.dd",
        };

        OrderFormatList = new List<OrderFormatDisplay>
        {
            new() { Name = DictionaryResource.GetString("OrderFormatNatural"), OrderFormat = OrderFormat.Natural },
            new()
            {
                Name = DictionaryResource.GetString("OrderFormatLeadingZeros"), OrderFormat = OrderFormat.LeadingZeros
            },
        };

        FfmpegHardwareAccelerations = new List<FfmpegHardwareAccelerationItem>
        {
            new() { Name = DictionaryResource.GetString("HardwareAccelerationAuto"), Value = FfmpegHardwareAcceleration.Auto },
            new() { Name = DictionaryResource.GetString("HardwareAccelerationDisabled"), Value = FfmpegHardwareAcceleration.Disabled },
            new() { Name = "NVIDIA NVENC", Value = FfmpegHardwareAcceleration.NvidiaNvenc },
            new() { Name = "Intel QSV", Value = FfmpegHardwareAcceleration.IntelQsv },
            new() { Name = "AMD AMF", Value = FfmpegHardwareAcceleration.AmdAmf },
            new() { Name = "Linux VAAPI", Value = FfmpegHardwareAcceleration.Vaapi },
            new() { Name = "macOS VideoToolbox", Value = FfmpegHardwareAcceleration.VideoToolbox },
        };

        FfmpegMaxParallelJobs = new List<int> { 1, 2, 3, 4 };

        SubtitleLanguagePreferences = SubtitlePreferenceOptions.CreateLanguages();
        SubtitleTypePreferences = SubtitlePreferenceOptions.CreateTypes();

        #endregion
    }

    public override void OnNavigatedTo(AppNavigationContext navigationContext)
    {
        base.OnNavigatedTo(navigationContext);

        _isOnNavigatedTo = true;

        var videoSettings = _settingsStore.Current.Video;
        var videoCodecs = videoSettings.VideoCodecs;
        SelectedVideoCodec = VideoCodecs.FirstOrDefault(t => t.Id == videoCodecs) ?? VideoCodecs[0];

        var quality = videoSettings.Quality;
        SelectedVideoQuality = VideoQualityList.FirstOrDefault(t => t.Id == quality) ?? VideoQualityList[0];

        var audioQuality = videoSettings.AudioQuality;
        SelectedAudioQuality = AudioQualityList.FirstOrDefault(t => t.Id == audioQuality) ?? AudioQualityList[0];
        AutoAcceptLowerQuality = videoSettings.AutoAcceptLowerQuality;
        ShowDownloadSettings = videoSettings.ShowDownloadSettings;

        var isTranscodingFlvToMp4 = videoSettings.IsTranscodingFlvToMp4;
        IsTranscodingFlvToMp4 = isTranscodingFlvToMp4 == AllowStatus.Yes;
        EmbedCover = videoSettings.EmbedCover;

        var ffmpegHardwareAcceleration = videoSettings.FfmpegHardwareAcceleration;
        SelectedFfmpegHardwareAcceleration = FfmpegHardwareAccelerations
                                                 .FirstOrDefault(t => t.Value == ffmpegHardwareAcceleration) ??
                                             FfmpegHardwareAccelerations[0];

        SelectedFfmpegMaxParallelJob = videoSettings.FfmpegMaxParallelJobs;

        SaveVideoDirectory = videoSettings.SaveVideoRootPath;

        var videoContent = videoSettings.Content;

        DownloadAudio = videoContent.DownloadAudio;
        DownloadVideo = videoContent.DownloadVideo;
        DownloadDanmaku = videoContent.DownloadDanmaku;
        var hasSubtitlePreference =
            videoContent.PreferredSubtitleLanguage != SubtitleLanguagePreference.Unspecified;
        SelectedSubtitleLanguagePreference = SubtitleLanguagePreferences.First(item =>
            item.Value == SubtitlePreferenceOptions.EffectiveLanguage(
                videoContent.PreferredSubtitleLanguage));
        SelectedSubtitleTypePreference = SubtitleTypePreferences.First(item =>
            item.Value == videoContent.PreferredSubtitleType);
        DownloadSubtitle = hasSubtitlePreference && videoContent.DownloadSubtitle;
        DownloadCover = videoContent.DownloadCover;
        GenerateMovieMetadata = videoContent.GenerateMovieMetadata;
        if (DownloadAudio && DownloadVideo && DownloadDanmaku && DownloadSubtitle && DownloadCover)
        {
            DownloadAll = true;
        }
        else
        {
            DownloadAll = false;
        }

        LoadFileNameParts(videoSettings.FileNameParts);
        SelectedFileNamePartTimeFormat = videoSettings.FileNamePartTimeFormat;

        var orderFormat = videoSettings.OrderFormat;
        OrderFormatDisplay = OrderFormatList.FirstOrDefault(t => t.OrderFormat == orderFormat) ?? OrderFormatList[0];

        _isOnNavigatedTo = false;
    }

    #region 命令申明

    private RelayCommand<object>? _videoCodecsCommand;

    public RelayCommand<object> VideoCodecsCommand => _videoCodecsCommand ??= RequiredParameterCommand.Create<object>(ExecuteVideoCodecsCommand);

    private void ExecuteVideoCodecsCommand(object parameter)
    {
        if (parameter is not Quality videoCodecs)
        {
            return;
        }

        var isSucceed = UpdateVideo(settings => settings with { VideoCodecs = videoCodecs.Id }).VideoCodecs == videoCodecs.Id;
        PublishTip(isSucceed);
    }

    private RelayCommand<object>? _videoQualityCommand;

    public RelayCommand<object> VideoQualityCommand => _videoQualityCommand ??= RequiredParameterCommand.Create<object>(ExecuteVideoQualityCommand);

    private void ExecuteVideoQualityCommand(object parameter)
    {
        if (parameter is not Quality resolution)
        {
            return;
        }

        var isSucceed = UpdateVideo(settings => settings with { Quality = resolution.Id }).Quality == resolution.Id;
        PublishTip(isSucceed);
    }

    private RelayCommand<object>? _audioQualityCommand;

    public RelayCommand<object> AudioQualityCommand => _audioQualityCommand ??= RequiredParameterCommand.Create<object>(ExecuteAudioQualityCommand);

    private void ExecuteAudioQualityCommand(object parameter)
    {
        if (parameter is not Quality quality)
        {
            return;
        }

        var isSucceed = UpdateVideo(settings => settings with { AudioQuality = quality.Id }).AudioQuality == quality.Id;
        PublishTip(isSucceed);
    }

    private RelayCommand? _autoAcceptLowerQualityCommand;

    public RelayCommand AutoAcceptLowerQualityCommand =>
        _autoAcceptLowerQualityCommand ??= new RelayCommand(ExecuteAutoAcceptLowerQualityCommand);

    private void ExecuteAutoAcceptLowerQualityCommand()
    {
        var isSucceed = UpdateVideo(settings => settings with
        {
            AutoAcceptLowerQuality = AutoAcceptLowerQuality
        }).AutoAcceptLowerQuality == AutoAcceptLowerQuality;
        PublishTip(isSucceed);
    }

    private RelayCommand? _isTranscodingFlvToMp4Command;

    public RelayCommand IsTranscodingFlvToMp4Command => _isTranscodingFlvToMp4Command ??= new RelayCommand(ExecuteIsTranscodingFlvToMp4Command);

    private void ExecuteIsTranscodingFlvToMp4Command()
    {
        var isTranscodingFlvToMp4 = IsTranscodingFlvToMp4 ? AllowStatus.Yes : AllowStatus.No;

        var isSucceed = UpdateVideo(settings => settings with
        {
            IsTranscodingFlvToMp4 = isTranscodingFlvToMp4
        }).IsTranscodingFlvToMp4 == isTranscodingFlvToMp4;
        PublishTip(isSucceed);
    }

    private RelayCommand? _embedCoverCommand;

    public RelayCommand EmbedCoverCommand =>
        _embedCoverCommand ??= new RelayCommand(ExecuteEmbedCoverCommand);

    private void ExecuteEmbedCoverCommand()
    {
        var isSucceed = UpdateVideo(settings => settings with
        {
            EmbedCover = EmbedCover
        }).EmbedCover == EmbedCover;
        PublishTip(isSucceed);
    }

    private RelayCommand<object>? _ffmpegHardwareAccelerationCommand;

    public RelayCommand<object> FfmpegHardwareAccelerationCommand =>
        _ffmpegHardwareAccelerationCommand ??= RequiredParameterCommand.Create<object>(ExecuteFfmpegHardwareAccelerationCommand);

    private void ExecuteFfmpegHardwareAccelerationCommand(object parameter)
    {
        if (parameter is not FfmpegHardwareAccelerationItem acceleration)
        {
            return;
        }

        var isSucceed = UpdateVideo(settings => settings with
        {
            FfmpegHardwareAcceleration = acceleration.Value
        }).FfmpegHardwareAcceleration == acceleration.Value;
        PublishTip(isSucceed);
    }

    private RelayCommand<object>? _ffmpegMaxParallelJobsCommand;

    public RelayCommand<object> FfmpegMaxParallelJobsCommand =>
        _ffmpegMaxParallelJobsCommand ??= RequiredParameterCommand.Create<object>(ExecuteFfmpegMaxParallelJobsCommand);

    private void ExecuteFfmpegMaxParallelJobsCommand(object parameter)
    {
        if (parameter is not int maxParallelJobs)
        {
            return;
        }

        var isSucceed = UpdateVideo(settings => settings with
        {
            FfmpegMaxParallelJobs = maxParallelJobs
        }).FfmpegMaxParallelJobs == maxParallelJobs;
        PublishTip(isSucceed);
    }

    #endregion

    private void SetVideoContent()
    {
        VideoContentApplicationSettings SelectedContent(VideoContentApplicationSettings content)
        {
            var keepUnspecified = !DownloadSubtitle &&
                                  content.PreferredSubtitleLanguage == SubtitleLanguagePreference.Unspecified;
            return content with
            {
                DownloadAudio = DownloadAudio,
                DownloadVideo = DownloadVideo,
                DownloadDanmaku = DownloadDanmaku,
                DownloadSubtitle = keepUnspecified ? content.DownloadSubtitle : DownloadSubtitle,
                DownloadCover = DownloadCover,
                GenerateMovieMetadata = GenerateMovieMetadata,
                PreferredSubtitleLanguage = keepUnspecified ? content.PreferredSubtitleLanguage : SelectedSubtitleLanguagePreference.Value,
                PreferredSubtitleType = keepUnspecified ? content.PreferredSubtitleType : SelectedSubtitleTypePreference.Value
            };
        }

        var updated = UpdateVideo(settings => settings with { Content = SelectedContent(settings.Content) });
        PublishTip(updated.Content == SelectedContent(updated.Content));
    }

    private VideoApplicationSettings UpdateVideo(
        Func<VideoApplicationSettings, VideoApplicationSettings> update)
    {
        return _settingsStore.Update(settings => settings with
        {
            Video = update(settings.Video)
        }).Video;
    }

    private void LoadFileNameParts(ImmutableArray<FileNamePart> parts)
    {
        SelectedFileName.CollectionChanged -= OnFileNameChanged;
        try
        {
            SelectedFileName.ReplaceRange(parts.Select(part =>
                new DisplayFileNamePart { Id = part, Title = DisplayFileNamePart(part) }));
        }
        finally
        {
            SelectedFileName.CollectionChanged += OnFileNameChanged;
        }
    }

    private void OnFileNameChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        var parts = SelectedFileName.Select(item => item.Id).ToImmutableArray();
        var updated = UpdateVideo(settings => settings with { FileNameParts = parts });
        PublishTip(updated.FileNameParts.SequenceEqual(parts));
    }

    private static string DisplayFileNamePart(FileNamePart item)
    {
        var display = item switch
        {
            FileNamePart.Order => DictionaryResource.GetString("DisplayOrder"),
            FileNamePart.Section => DictionaryResource.GetString("DisplaySection"),
            FileNamePart.MainTitle => DictionaryResource.GetString("DisplayMainTitle"),
            FileNamePart.CollectionOrMainTitle => DictionaryResource.GetString("DisplayCollectionOrMainTitle"),
            FileNamePart.PageTitle => DictionaryResource.GetString("DisplayPageTitle"),
            FileNamePart.VideoZone => DictionaryResource.GetString("DisplayVideoZone"),
            FileNamePart.AudioQuality => DictionaryResource.GetString("DisplayAudioQuality"),
            FileNamePart.VideoQuality => DictionaryResource.GetString("DisplayVideoQuality"),
            FileNamePart.VideoCodec => DictionaryResource.GetString("DisplayVideoCodec"),
            FileNamePart.VideoPublishTime => DictionaryResource.GetString("DisplayVideoPublishTime"),
            FileNamePart.Avid => "avid",
            FileNamePart.Bvid => "bvid",
            FileNamePart.Cid => "cid",
            FileNamePart.UpMid => DictionaryResource.GetString("DisplayUpMid"),
            FileNamePart.UpName => DictionaryResource.GetString("DisplayUpName"),
            _ => string.Empty
        };

        if ((int)item >= 100)
        {
            display = HyphenSeparated.Hyphen[(int)item];
        }

        if (display == " ")
        {
            display = DictionaryResource.GetString("DisplaySpace");
        }

        return display;
    }

    private void PublishTip(bool isSucceed)
    {
        if (_isOnNavigatedTo)
        {
            return;
        }

        Notifications.Show(isSucceed ? DictionaryResource.GetString("TipSettingUpdated") : DictionaryResource.GetString("TipSettingFailed"));
    }
}
