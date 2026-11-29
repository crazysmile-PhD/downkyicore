using DownKyi.Application.Settings;
namespace DownKyi.Infrastructure.Settings;

public partial class SettingsManager
{
    public UiLanguage UiLanguage => _appSettings.Basic.UiLanguage;

    public bool SetUiLanguage(UiLanguage language)
    {
        return SetProperty(
            _appSettings.Basic.UiLanguage,
            language,
            value => _appSettings.Basic.UiLanguage = value);
    }

    private const AfterDownloadOperation AfterDownload = AfterDownloadOperation.None;

    private const AllowStatus IsListenClipboard = AllowStatus.Yes;

    private const DownloadFinishedSort FinishedSort = DownloadFinishedSort.DownloadAsc;

    public ThemeMode GetThemeMode()
    {
        if (_appSettings.Basic.ThemeMode == ThemeMode.Default)
        {
            SetThemeMode(ThemeMode.Default);
            return ThemeMode.Default;
        }

        return _appSettings.Basic.ThemeMode;
    }

    public bool SetThemeMode(ThemeMode themeMode)
    {
        return SetProperty(
            _appSettings.Basic.ThemeMode,
            themeMode,
            v => _appSettings.Basic.ThemeMode = v);
    }

    public AfterDownloadOperation GetAfterDownloadOperation()
    {
        if (_appSettings.Basic.AfterDownload == AfterDownloadOperation.NotSet)
        {
            SetAfterDownloadOperation(AfterDownload);
            return AfterDownload;
        }

        return _appSettings.Basic.AfterDownload;
    }

    public bool SetAfterDownloadOperation(AfterDownloadOperation afterDownload)
    {
        return SetProperty(
            _appSettings.Basic.AfterDownload,
            afterDownload,
            v => _appSettings.Basic.AfterDownload = v);
    }

    public AllowStatus GetIsListenClipboard()
    {
        if (_appSettings.Basic.IsListenClipboard == AllowStatus.None)
        {
            SetIsListenClipboard(IsListenClipboard);
            return IsListenClipboard;
        }

        return _appSettings.Basic.IsListenClipboard;
    }

    public bool SetIsListenClipboard(AllowStatus isListen)
    {
        return SetProperty(
            _appSettings.Basic.IsListenClipboard,
            isListen,
            v => _appSettings.Basic.IsListenClipboard = v);
    }

    public DownloadFinishedSort GetDownloadFinishedSort()
    {
        if (_appSettings.Basic.DownloadFinishedSort == DownloadFinishedSort.NotSet)
        {
            SetDownloadFinishedSort(FinishedSort);
            return FinishedSort;
        }

        return _appSettings.Basic.DownloadFinishedSort;
    }

    public bool SetDownloadFinishedSort(DownloadFinishedSort finishedSort)
    {
        return SetProperty(
            _appSettings.Basic.DownloadFinishedSort,
            finishedSort,
            v => _appSettings.Basic.DownloadFinishedSort = v);
    }
}
