using DownKyi.Application.FileName;
using DownKyi.Application.Settings;
using DownKyi.Infrastructure.Settings.Models;
using DownKyi.Infrastructure.Storage;

namespace DownKyi.Infrastructure.Settings;

public partial class SettingsManager
{
    private const int VideoCodecs = 7;

    private const int Quality = 120;

    private const int AudioQuality = 30280;

    private const AllowStatus IsTranscodingFlvToMp4 = AllowStatus.Yes;

    private readonly string _saveVideoRootPath = ApplicationStorage.GetMedia();

    private readonly List<string> _historyVideoRootPaths = new();

    private const AllowStatus IsUseSaveVideoRootPath = AllowStatus.No;

    private readonly VideoContentSettings _videoContent = new();

    private readonly IReadOnlyList<FileNamePart> _fileNameParts = ApplicationSettingsDefaults.FileNameParts;

    private const string FileNamePartTimeFormat = "yyyy-MM-dd";

    private const OrderFormat OrderFormat = DownKyi.Application.Settings.OrderFormat.Natural;

    public int GetVideoCodecs()
    {
        if (_appSettings.Video.VideoCodecs == -1)
        {
            SetVideoCodecs(VideoCodecs);
            return VideoCodecs;
        }

        return _appSettings.Video.VideoCodecs;
    }

    public bool SetVideoCodecs(int videoCodecs)
    {
        return SetProperty(
            _appSettings.Video.VideoCodecs,
            videoCodecs,
            v => _appSettings.Video.VideoCodecs = v);
    }

    public int GetQuality()
    {
        if (_appSettings.Video.Quality == -1)
        {
            SetQuality(Quality);
            return Quality;
        }

        return _appSettings.Video.Quality;
    }

    public bool SetQuality(int quality)
    {
        return SetProperty(
            _appSettings.Video.Quality,
            quality,
            v => _appSettings.Video.Quality = v);
    }

    public int GetAudioQuality()
    {
        if (_appSettings.Video.AudioQuality == -1)
        {
            SetAudioQuality(AudioQuality);
            return AudioQuality;
        }

        return _appSettings.Video.AudioQuality;
    }

    public bool SetAudioQuality(int quality)
    {
        return SetProperty(
            _appSettings.Video.AudioQuality,
            quality,
            v => _appSettings.Video.AudioQuality = v);
    }

    public AllowStatus GetIsTranscodingFlvToMp4()
    {
        if (_appSettings.Video.IsTranscodingFlvToMp4 == AllowStatus.None)
        {
            SetIsTranscodingFlvToMp4(IsTranscodingFlvToMp4);
            return IsTranscodingFlvToMp4;
        }

        return _appSettings.Video.IsTranscodingFlvToMp4;
    }

    public bool SetIsTranscodingFlvToMp4(AllowStatus isTranscodingFlvToMp4)
    {
        return SetProperty(
            _appSettings.Video.IsTranscodingFlvToMp4,
            isTranscodingFlvToMp4,
            v => _appSettings.Video.IsTranscodingFlvToMp4 = v);
    }

    public string GetSaveVideoRootPath()
    {
        if (_appSettings.Video.SaveVideoRootPath == null)
        {
            SetSaveVideoRootPath(_saveVideoRootPath);
            return _saveVideoRootPath;
        }

        return _appSettings.Video.SaveVideoRootPath;
    }

    public bool SetSaveVideoRootPath(string path)
    {
        return SetProperty(
            _appSettings.Video.SaveVideoRootPath,
            path,
            v => _appSettings.Video.SaveVideoRootPath = v);
    }

    public IReadOnlyList<string> GetHistoryVideoRootPaths()
    {
        if (_appSettings.Video.HistoryVideoRootPaths == null)
        {
            SetHistoryVideoRootPaths(_historyVideoRootPaths);
            return _historyVideoRootPaths;
        }

        return _appSettings.Video.HistoryVideoRootPaths;
    }

    public bool SetHistoryVideoRootPaths(IReadOnlyList<string> historyPaths)
    {
        return SetProperty(
            _appSettings.Video.HistoryVideoRootPaths,
            historyPaths,
            v => _appSettings.Video.HistoryVideoRootPaths = v);
    }

    public AllowStatus GetIsUseSaveVideoRootPath()
    {
        if (_appSettings.Video.IsUseSaveVideoRootPath == AllowStatus.None)
        {
            SetIsUseSaveVideoRootPath(IsUseSaveVideoRootPath);
            return IsUseSaveVideoRootPath;
        }

        return _appSettings.Video.IsUseSaveVideoRootPath;
    }

    public bool SetIsUseSaveVideoRootPath(AllowStatus isUseSaveVideoRootPath)
    {
        return SetProperty(
            _appSettings.Video.IsUseSaveVideoRootPath,
            isUseSaveVideoRootPath,
            v => _appSettings.Video.IsUseSaveVideoRootPath = v);
    }

    public VideoContentSettings GetVideoContent()
    {
        if (_appSettings.Video.VideoContent == null)
        {
            SetVideoContent(_videoContent);
            return _videoContent;
        }

        return _appSettings.Video.VideoContent;
    }

    public bool SetVideoContent(VideoContentSettings videoContent)
    {
        return SetProperty(
            _appSettings.Video.VideoContent,
            videoContent,
            v => _appSettings.Video.VideoContent = v);
    }

    public IReadOnlyList<FileNamePart> GetFileNameParts()
    {
        if (_appSettings.Video.FileNameParts == null || _appSettings.Video.FileNameParts.Count == 0)
        {
            SetFileNameParts(_fileNameParts);
            return _fileNameParts;
        }

        return _appSettings.Video.FileNameParts;
    }

    public bool SetFileNameParts(IReadOnlyList<FileNamePart>? fileNameParts)
    {
        var parts = fileNameParts is { Count: > 0 } ? fileNameParts : _fileNameParts;
        return SetProperty(
            _appSettings.Video.FileNameParts,
            parts,
            v => _appSettings.Video.FileNameParts = v);
    }

    public string GetFileNamePartTimeFormat()
    {
        if (string.IsNullOrEmpty(_appSettings.Video.FileNamePartTimeFormat))
        {
            SetFileNamePartTimeFormat(FileNamePartTimeFormat);
            return FileNamePartTimeFormat;
        }

        return _appSettings.Video.FileNamePartTimeFormat;
    }

    public bool SetFileNamePartTimeFormat(string fileNamePartTimeFormat)
    {
        return SetProperty(
            _appSettings.Video.FileNamePartTimeFormat,
            fileNamePartTimeFormat,
            v => _appSettings.Video.FileNamePartTimeFormat = v);
    }

    public OrderFormat GetOrderFormat()
    {
        if (_appSettings.Video.OrderFormat == OrderFormat.NotSet)
        {
            SetOrderFormat(OrderFormat);
            return OrderFormat;
        }

        return _appSettings.Video.OrderFormat;
    }

    public bool SetOrderFormat(OrderFormat orderFormat)
    {
        return SetProperty(
            _appSettings.Video.OrderFormat,
            orderFormat,
            v => _appSettings.Video.OrderFormat = v);
    }
}
