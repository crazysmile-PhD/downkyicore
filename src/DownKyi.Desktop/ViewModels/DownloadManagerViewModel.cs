using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.Input;
using DownKyi.Application.Desktop;
using DownKyi.Images;
using DownKyi.Presentation;
using DownKyi.Services.Download;
using DownKyi.Services.Media;
using DownKyi.Utils;
using DownKyi.ViewModels.DownloadManager;
using Microsoft.Extensions.Logging;

namespace DownKyi.ViewModels;

internal class DownloadManagerViewModel : ViewModelBase
{
    public const string Tag = "PageDownloadManager";

    private readonly IDownloadManagerCoordinator _downloadManagerCoordinator;
    private readonly ILogger<DownloadManagerViewModel> _logger;

    public DownloadListState DownloadLists { get; }

    public ObservableCollection<ContentDownloadBatch> PreparationBatches { get; }
    public ContentDownloadBatchOwner? PreparationOwner { get; }
    private int _visit;
    private bool _isPreparationSelected;
    public bool IsPreparationSelected
    {
        get => _isPreparationSelected;
        private set => SetProperty(ref _isPreparationSelected, value);
    }

    #region 页面属性申明

    private IReadOnlyList<TabHeader> _tabHeaders = Array.Empty<TabHeader>();

    public IReadOnlyList<TabHeader> TabHeaders
    {
        get => _tabHeaders;
        set => SetProperty(ref _tabHeaders, value);
    }

    private int _selectTabId;

    public int SelectTabId
    {
        get => _selectTabId;
        set
        {
            if (SetProperty(ref _selectTabId, value) && value >= 0) IsPreparationSelected = false;
        }
    }

    #endregion

    public DownloadManagerViewModel(
        IDesktopInteractionContext desktopInteractions,
        DownloadListState downloadLists,
        IDownloadManagerCoordinator downloadManagerCoordinator,
        ILogger<DownloadManagerViewModel> logger,
        ContentDownloadBatchOwner? batchOwner = null)
        : base(desktopInteractions)
    {
        DownloadLists = downloadLists ?? throw new ArgumentNullException(nameof(downloadLists));
        PreparationOwner = batchOwner;
        PreparationBatches = batchOwner?.Batches ?? [];
        _downloadManagerCoordinator = downloadManagerCoordinator ?? throw new ArgumentNullException(nameof(downloadManagerCoordinator));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        ObserveRegion(AppNavigationRegion.DownloadManager);
        #region 属性初始化

        TabHeaders = new List<TabHeader>
        {
            new()
            {
                Id = 0, Image = NormalIcon.Current.Downloading, Title = DictionaryResource.GetString("Downloading")
            },
            new()
            {
                Id = 1, Image = NormalIcon.Current.DownloadFinished,
                Title = DictionaryResource.GetString("DownloadFinished")
            }
        };

        #endregion
    }

    #region 命令申明

    private RelayCommand? _showPreparationCommand;
    public RelayCommand ShowPreparationCommand => _showPreparationCommand ??= new RelayCommand(() =>
    {
        SelectTabId = -1;
        IsPreparationSelected = true;
        Navigation.ClearRegion(AppNavigationRegion.DownloadManager);
    });

    private RelayCommand? _backSpaceCommand;

    public RelayCommand BackSpaceCommand => _backSpaceCommand ??= new RelayCommand(ExecuteBackSpace);

    protected internal override void ExecuteBackSpace()
    {
        if (TryNavigateBack())
        {
            return;
        }

        NavigateToParent();
    }

    private RelayCommand<object>? _leftTabHeadersCommand;

    public RelayCommand<object> LeftTabHeadersCommand => _leftTabHeadersCommand ??= RequiredParameterCommand.Create<object>(ExecuteLeftTabHeadersCommand);

    private void ExecuteLeftTabHeadersCommand(object parameter)
    {
        if (parameter is not TabHeader tabHeader)
        {
            return;
        }

        switch (tabHeader.Id)
        {
            case 0:
                Navigation.NavigateRegion(AppNavigationRegion.DownloadManager, AppRoute.Downloading);
                break;
            case 1:
                Navigation.NavigateRegion(AppNavigationRegion.DownloadManager, AppRoute.DownloadFinished);
                break;
            default:
                break;
        }
    }

    #endregion

    public override void OnNavigatedTo(AppNavigationContext navigationContext)
    {
        base.OnNavigatedTo(navigationContext);

        RunFireAndForget(_downloadManagerCoordinator.LoadDownloadedCountAsync(),
            nameof(IDownloadManagerCoordinator.LoadDownloadedCountAsync), _logger);

        SelectTabId = 0;

        var visit = ++_visit;
        PropertyChangeAsync(() =>
        {
            if (!IsDisposed && visit == _visit && SelectTabId == 0)
            {
                Navigation.NavigateRegion(AppNavigationRegion.DownloadManager, AppRoute.Downloading);
            }
        });
    }

    public override void OnNavigatedFrom(AppNavigationContext navigationContext)
    {
        _visit++;
        Navigation.ClearRegion(AppNavigationRegion.DownloadManager);
        base.OnNavigatedFrom(navigationContext);
    }
}
