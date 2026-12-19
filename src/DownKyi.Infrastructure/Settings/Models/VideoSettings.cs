using DownKyi.Application.FileName;
using DownKyi.Application.Settings;

namespace DownKyi.Infrastructure.Settings.Models;

public class VideoSettings
{
    public int VideoCodecs { get; set; } = -1;
    public int Quality { get; set; } = -1;
    public int AudioQuality { get; set; } = -1;
    public bool AutoAcceptLowerQuality { get; set; }
    public bool ShowDownloadSettings { get; set; } = true;
    public AllowStatus IsTranscodingFlvToMp4 { get; set; } = AllowStatus.None;
    public bool EmbedCover { get; set; } = true;
    public FfmpegHardwareAcceleration FfmpegHardwareAcceleration { get; set; } = FfmpegHardwareAcceleration.NotSet;
    public int FfmpegMaxParallelJobs { get; set; } = -1;
    public string? SaveVideoRootPath { get; set; }
    public IReadOnlyList<string>? HistoryVideoRootPaths { get; set; }
    public AllowStatus IsUseSaveVideoRootPath { get; set; } = AllowStatus.None;
    public VideoContentSettings? VideoContent { get; set; }
    public IReadOnlyList<FileNamePart>? FileNameParts { get; set; }
    public string? FileNamePartTimeFormat { get; set; }
    public OrderFormat OrderFormat { get; set; } = OrderFormat.NotSet;
}
