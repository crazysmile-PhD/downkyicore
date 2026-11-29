using System;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DownKyi.Application.Desktop;
using DownKyi.Application.Media;

namespace DownKyi.Presentation;

internal class BangumiFollowMedia : ObservableObject
{
    private readonly IAppNavigationService _navigationService;
    private readonly AppRoute _parentRoute;

    public BangumiFollowMedia(IAppNavigationService navigationService, AppRoute parentRoute)
    {
        _navigationService = navigationService ?? throw new ArgumentNullException(nameof(navigationService));
        _parentRoute = parentRoute;
    }

    public long MediaId { get; set; }

    public long SeasonId { get; set; }

    public BilibiliMediaInput? Input => SeasonId > 0
        ? new BilibiliBangumiSeasonInput(SeasonId)
        : MediaId > 0
            ? new BilibiliBangumiMediaInput(MediaId)
            : null;

    #region 页面属性申明

    private bool isSelected;

    public bool IsSelected
    {
        get => isSelected;
        set => SetProperty(ref isSelected, value);
    }

    private string cover = string.Empty;

    public string Cover
    {
        get => cover;
        set => SetProperty(ref cover, value);
    }

    private string title = string.Empty;

    public string Title
    {
        get => title;
        set => SetProperty(ref title, value);
    }

    private string seasonTypeName = string.Empty;

    public string SeasonTypeName
    {
        get => seasonTypeName;
        set => SetProperty(ref seasonTypeName, value);
    }

    private string area = string.Empty;

    public string Area
    {
        get => area;
        set => SetProperty(ref area, value);
    }

    private string badge = string.Empty;

    public string Badge
    {
        get => badge;
        set => SetProperty(ref badge, value);
    }

    private string evaluate = string.Empty;

    public string Evaluate
    {
        get => evaluate;
        set => SetProperty(ref evaluate, value);
    }

    private string indexShow = string.Empty;

    public string IndexShow
    {
        get => indexShow;
        set => SetProperty(ref indexShow, value);
    }

    private string progress = string.Empty;

    public string Progress
    {
        get => progress;
        set => SetProperty(ref progress, value);
    }

    #endregion

    #region 命令申明

    private RelayCommand? titleCommand;

    public RelayCommand TitleCommand =>
        titleCommand ?? (titleCommand = new RelayCommand(ExecuteTitleCommand));

    private void ExecuteTitleCommand()
    {
        if (Input is not { } input)
        {
            return;
        }

        _navigationService.Navigate(new AppNavigationRequest(
            AppRoute.VideoDetail,
            _parentRoute,
            new VideoNavigationPayload(input)));
    }

    #endregion
}
