using System;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DownKyi.Application.Desktop;
using DownKyi.Application.Media;
using DownKyi.Application.Settings;

namespace DownKyi.Presentation;

internal class ToViewMedia : ObservableObject
{
    private readonly ISettingsStore _settingsStore;
    private readonly IAppNavigationService _navigationService;
    private readonly AppRoute _parentRoute;

    public ToViewMedia(
        IAppNavigationService navigationService,
        AppRoute parentRoute,
        ISettingsStore settingsStore)
    {
        _navigationService = navigationService ?? throw new ArgumentNullException(nameof(navigationService));
        _parentRoute = parentRoute;
        _settingsStore = settingsStore ?? throw new ArgumentNullException(nameof(settingsStore));
    }

    public long Aid { get; set; }

    public string Bvid { get; set; } = string.Empty;

    public long UpMid { get; set; }

    #region 页面属性申明

    private bool _isSelected;

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }

    private string _cover = string.Empty;

    public string Cover
    {
        get => _cover;
        set => SetProperty(ref _cover, value);
    }

    private string _title = string.Empty;

    public string Title
    {
        get => _title;
        set => SetProperty(ref _title, value);
    }

    private string _upName = string.Empty;

    public string UpName
    {
        get => _upName;
        set => SetProperty(ref _upName, value);
    }

    private string _upHeader = string.Empty;

    public string UpHeader
    {
        get => _upHeader;
        set => SetProperty(ref _upHeader, value);
    }

    #endregion

    #region 命令申明

    private RelayCommand? _titleCommand;

    public RelayCommand TitleCommand => _titleCommand ??= new RelayCommand(ExecuteTitleCommand);

    private void ExecuteTitleCommand()
    {
        if (BilibiliInputParser.Parse(Bvid) is not BilibiliBvidInput input)
        {
            return;
        }

        _navigationService.Navigate(new AppNavigationRequest(
            AppRoute.VideoDetail,
            _parentRoute,
            new VideoNavigationPayload(input)));
    }

    private RelayCommand? _upCommand;

    public RelayCommand UpCommand => _upCommand ??= new RelayCommand(ExecuteUpCommand);

    private void ExecuteUpCommand()
    {
        var route = _settingsStore.Current.User.Mid == UpMid
            ? AppRoute.MySpace
            : AppRoute.UserSpace;
        _navigationService.Navigate(new AppNavigationRequest(route, _parentRoute, UpMid));
    }

    #endregion
}
