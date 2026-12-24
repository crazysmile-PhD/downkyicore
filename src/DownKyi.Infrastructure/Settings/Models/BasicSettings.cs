using DownKyi.Application.Settings;
namespace DownKyi.Infrastructure.Settings.Models;

public class BasicSettings
{
    public ThemeMode ThemeMode { get; set; } = ThemeMode.Default;
    public HomePageTheme HomePageTheme { get; set; }
    public UiLanguage UiLanguage { get; set; } = UiLanguage.ChineseSimplified;
    public AfterDownloadOperation AfterDownload { get; set; } = AfterDownloadOperation.NotSet;
    public AllowStatus IsListenClipboard { get; set; } = AllowStatus.None;
    public DownloadFinishedSort DownloadFinishedSort { get; set; } = DownloadFinishedSort.NotSet;
}
