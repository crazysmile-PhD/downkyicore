using DownKyi.Application.Settings;
namespace DownKyi.Infrastructure.Settings.Models;

public class AboutSettings
{
    public AllowStatus IsReceiveBetaVersion { get; set; } = AllowStatus.None;
    public AllowStatus AutoUpdateWhenLaunch { get; set; } = AllowStatus.None;

    public string SkipVersionOnLaunch { get; set; } = string.Empty;
}
