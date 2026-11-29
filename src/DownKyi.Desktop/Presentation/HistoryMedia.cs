using System;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DownKyi.Application.Desktop;
using DownKyi.Application.Media;
using DownKyi.Application.Settings;
using DownKyi.Images;

namespace DownKyi.Presentation;

internal class HistoryMedia : ObservableObject
{
    private readonly ISettingsStore _settingsStore;
    private readonly IAppNavigationService _navigationService;
    private readonly AppRoute _parentRoute;

    public HistoryMedia(
        IAppNavigationService navigationService,
        AppRoute parentRoute,
        ISettingsStore settingsStore)
    {
        _navigationService = navigationService ?? throw new ArgumentNullException(nameof(navigationService));
        _parentRoute = parentRoute;
        _settingsStore = settingsStore ?? throw new ArgumentNullException(nameof(settingsStore));
    }

    public string Bvid { get; set; } = string.Empty;

    public string Url { get; set; } = string.Empty;

    public long UpMid { get; set; }

    public string Business { get; set; } = string.Empty;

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

    private string _subTitle = string.Empty;

    public string SubTitle
    {
        get => _subTitle;
        set => SetProperty(ref _subTitle, value);
    }

    private long _duration;

    public long Duration
    {
        get => _duration;
        set => SetProperty(ref _duration, value);
    }

    private string _tagName = string.Empty;

    public string TagName
    {
        get => _tagName;
        set => SetProperty(ref _tagName, value);
    }

    private string _partdesc = string.Empty;

    public string Partdesc
    {
        get => _partdesc;
        set => SetProperty(ref _partdesc, value);
    }

    private string _progress = string.Empty;

    public string Progress
    {
        get => _progress;
        set => SetProperty(ref _progress, value);
    }

    private VectorImage? _platform;

    public VectorImage? Platform
    {
        get => _platform;
        set => SetProperty(ref _platform, value);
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

    private bool _partdescVisibility;

    public bool PartdescVisibility
    {
        get => _partdescVisibility;
        set => SetProperty(ref _partdescVisibility, value);
    }

    private bool _upAndTagVisibility;

    public bool UpAndTagVisibility
    {
        get => _upAndTagVisibility;
        set => SetProperty(ref _upAndTagVisibility, value);
    }

    #endregion

    #region 命令申明

    private RelayCommand? _titleCommand;

    public RelayCommand TitleCommand => _titleCommand ??= new RelayCommand(ExecuteTitleCommand);

    private void ExecuteTitleCommand()
    {
        if (BilibiliInputParser.Parse(Url) is not BilibiliMediaInput input)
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
