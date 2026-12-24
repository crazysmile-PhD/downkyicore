using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Input;
using DownKyi.Application.Desktop;
using DownKyi.Application.Diagnostics;
using DownKyi.Application.Settings;
using DownKyi.Commands;
using DownKyi.Core.BiliApi.Favorites;
using DownKyi.Images;
using DownKyi.Presentation;
using DownKyi.Services;
using DownKyi.Services.Download;
using DownKyi.Services.Media;
using DownKyi.Utils;
using Microsoft.Extensions.Logging;

namespace DownKyi.ViewModels;

internal class PublicFavoritesViewModel : ViewModelBase
{
    private readonly IClipboardService _clipboardService;
    private readonly IContentDownloadCoordinator _downloadCoordinator;
    private readonly IFavoritesCoordinator _favoritesCoordinator;
    private readonly ILogger<PublicFavoritesViewModel> _logger;
    private readonly ISettingsStore _settingsStore;
    private CancellationTokenSource? _loadCancellation;
    private CancellationTokenSource? _downloadCancellation;

    public DownKyiAsyncCommandGate DownloadCommandGate { get; } = new();

    #region 页面属性申明

    private VectorImage _arrowBack = null!;

    public VectorImage ArrowBack
    {
        get => _arrowBack;
        set => SetProperty(ref _arrowBack, value);
    }

    private VectorImage _downloadManage = null!;

    public VectorImage DownloadManage
    {
        get => _downloadManage;
        set => SetProperty(ref _downloadManage, value);
    }

    private FavoritesPageItem _favorites = null!;

    public FavoritesPageItem Favorites
    {
        get => _favorites;
        set => SetProperty(ref _favorites, value);
    }

    private RangeObservableCollection<FavoritesMedia> _favoritesMedias = new();

    public RangeObservableCollection<FavoritesMedia> FavoritesMedias
    {
        get => _favoritesMedias;
        private set => SetProperty(ref _favoritesMedias, value);
    }

    private bool _contentVisibility;

    public bool ContentVisibility
    {
        get => _contentVisibility;
        set => SetProperty(ref _contentVisibility, value);
    }


    private bool _loading;

    public bool Loading
    {
        get => _loading;
        set => SetProperty(ref _loading, value);
    }

    private bool _loadingVisibility;

    public bool LoadingVisibility
    {
        get => _loadingVisibility;
        set => SetProperty(ref _loadingVisibility, value);
    }

    private bool _noDataVisibility;

    public bool NoDataVisibility
    {
        get => _noDataVisibility;
        set => SetProperty(ref _noDataVisibility, value);
    }

    private bool _mediaLoading;

    public bool MediaLoading
    {
        get => _mediaLoading;
        set => SetProperty(ref _mediaLoading, value);
    }

    private bool _mediaLoadingVisibility;

    public bool MediaLoadingVisibility
    {
        get => _mediaLoadingVisibility;
        set => SetProperty(ref _mediaLoadingVisibility, value);
    }

    private bool _mediaNoDataVisibility;

    public bool MediaNoDataVisibility
    {
        get => _mediaNoDataVisibility;
        set => SetProperty(ref _mediaNoDataVisibility, value);
    }

    #endregion

    public PublicFavoritesViewModel(
        IDesktopInteractionContext desktopInteractions,
        IClipboardService clipboardService,
        IContentDownloadCoordinator downloadCoordinator,
        IFavoritesCoordinator favoritesCoordinator,
        ISettingsStore settingsStore,
        ILogger<PublicFavoritesViewModel> logger) : base(desktopInteractions)
    {
        _clipboardService = clipboardService ?? throw new ArgumentNullException(nameof(clipboardService));
        _downloadCoordinator = downloadCoordinator ?? throw new ArgumentNullException(nameof(downloadCoordinator));
        _favoritesCoordinator = favoritesCoordinator ?? throw new ArgumentNullException(nameof(favoritesCoordinator));
        _settingsStore = settingsStore ?? throw new ArgumentNullException(nameof(settingsStore));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));

        #region 属性初始化

        Loading = true;
        LoadingVisibility = false;
        NoDataVisibility = false;

        MediaLoading = true;
        MediaLoadingVisibility = false;
        MediaNoDataVisibility = false;

        ArrowBack = NavigationIcon.CreateArrowBack();

        DownloadManage = ButtonIcon.DownloadManage;
        DownloadManage.Height = 24;
        DownloadManage.Width = 24;

        FavoritesMedias = new RangeObservableCollection<FavoritesMedia>();

        #endregion
    }

    #region 命令申明

    private RelayCommand? _backSpaceCommand;

    public RelayCommand BackSpaceCommand => _backSpaceCommand ??= new RelayCommand(ExecuteBackSpace);

    protected internal override void ExecuteBackSpace()
    {
        CancelOperations();

        if (TryNavigateBack())
        {
            return;
        }

        NavigateToParent();
    }

    private RelayCommand? _downloadManagerCommand;

    public RelayCommand DownloadManagerCommand => _downloadManagerCommand ??= new RelayCommand(ExecuteDownloadManagerCommand);

    private void ExecuteDownloadManagerCommand()
    {
        Navigation.Navigate(new AppNavigationRequest(
            AppRoute.DownloadManager,
            AppRoute.PublicFavorites));
    }

    private DownKyiAsyncDelegateCommand? _copyCoverUrlCommand;

    public DownKyiAsyncDelegateCommand CopyCoverUrlCommand => _copyCoverUrlCommand ??= new DownKyiAsyncDelegateCommand(ExecuteCopyCoverUrlCommand, _logger);

    private async Task ExecuteCopyCoverUrlCommand()
    {
        await _clipboardService.SetTextAsync(Favorites.CoverUrl).ConfigureAwait(true);
        _logger.LogInformationMessage("Favorites cover URL copied to the clipboard.");
    }

    private RelayCommand? _upperCommand;
    public RelayCommand UpperCommand => _upperCommand ??= new RelayCommand(ExecuteUpperCommand);

    private void ExecuteUpperCommand()
    {
        var route = _settingsStore.Current.User.Mid == Favorites.UpperMid
            ? AppRoute.MySpace
            : AppRoute.UserSpace;
        Navigation.Navigate(new AppNavigationRequest(
            route,
            AppRoute.PublicFavorites,
            Favorites.UpperMid));
    }

    private DownKyiAsyncDelegateCommand? _addToDownloadCommand;

    public DownKyiAsyncDelegateCommand AddToDownloadCommand => _addToDownloadCommand ??= new DownKyiAsyncDelegateCommand(
        () => AddToDownloadAsync(true),
        _logger,
        executionGate: DownloadCommandGate,
        executionRejected: ShowDownloadPreparationConflict);

    private DownKyiAsyncDelegateCommand? _addAllToDownloadCommand;

    public DownKyiAsyncDelegateCommand AddAllToDownloadCommand => _addAllToDownloadCommand ??= new DownKyiAsyncDelegateCommand(
        () => AddToDownloadAsync(false),
        _logger,
        executionGate: DownloadCommandGate,
        executionRejected: ShowDownloadPreparationConflict);

    private RelayCommand? _cancelDownloadPreparationCommand;

    public RelayCommand CancelDownloadPreparationCommand =>
        _cancelDownloadPreparationCommand ??= new RelayCommand(() => _downloadCancellation?.Cancel());

    private void ShowDownloadPreparationConflict()
    {
        Notifications.Show(DictionaryResource.GetString("TipDownloadPreparationAlreadyRunning"));
    }

    #endregion

    private async Task AddToDownloadAsync(bool isOnlySelected)
    {
        var cancellationToken = ReplaceCancellationSource(ref _downloadCancellation);
        var items = FavoritesSelectionPolicy.CreateDownloadItems(FavoritesMedias, isOnlySelected);
        try
        {
            var result = await _downloadCoordinator.AddAsync(
                items,
                isOnlySelected,
                cancellationToken).ConfigureAwait(true);
            cancellationToken.ThrowIfCancellationRequested();
            if (result == null)
            {
                return;
            }

            Notifications.Show(ContentDownloadNotificationFormatter.Format(result.Value));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception e) when (e is HttpRequestException or IOException or InvalidOperationException
            or ArgumentException or FormatException or Newtonsoft.Json.JsonException)
        {
            _logger.LogErrorMessage("Favorites download preparation failed.", e);
            Notifications.Show(e.Message);
        }
        finally
        {
            ReleaseCancellationSource(ref _downloadCancellation, cancellationToken);
        }
    }

    private void InitView()
    {
        _logger.LogDebugMessage("Initializing public favorites view.");

        DownloadManage = ButtonIcon.DownloadManage;
        DownloadManage.Height = 24;
        DownloadManage.Width = 24;

        ContentVisibility = false;
        LoadingVisibility = false;
        NoDataVisibility = false;
        MediaLoadingVisibility = false;
        MediaNoDataVisibility = false;

        FavoritesMedias.Clear();
    }

    public override void OnNavigatedTo(AppNavigationContext navigationContext)
    {
        ArgumentNullException.ThrowIfNull(navigationContext);
        base.OnNavigatedTo(navigationContext);
        RunFireAndForget(OnNavigatedToAsync(navigationContext), nameof(OnNavigatedToAsync), _logger);
    }

    private async Task OnNavigatedToAsync(AppNavigationContext navigationContext)
    {
        try
        {
            var parameter = navigationContext.Parameters.GetValue<long>("Parameter");
            if (parameter == 0)
            {
                return;
            }

            InitView();
            LoadingVisibility = true;
            var cancellationToken = ReplaceCancellationSource(ref _loadCancellation);
            var snapshot = await _favoritesCoordinator
                .LoadPublicFavoritesAsync(parameter, cancellationToken)
                .ConfigureAwait(true);
            cancellationToken.ThrowIfCancellationRequested();
            if (snapshot == null)
            {
                _logger.LogDebugMessage("Favorites response was empty.");
                LoadingVisibility = false;
                NoDataVisibility = true;
                return;
            }

            Favorites = snapshot.Favorites;
            ContentVisibility = true;
            LoadingVisibility = false;
            MediaLoadingVisibility = false;
            if (snapshot.Medias.Count == 0)
            {
                MediaNoDataVisibility = true;
                return;
            }

            FavoritesMedias.AddRange(snapshot.Medias);
        }
        catch (OperationCanceledException) when (_loadCancellation?.IsCancellationRequested != false)
        {
            return;
        }
        catch (Exception e) when (e is System.Net.Http.HttpRequestException or InvalidOperationException or ArgumentException
            or FormatException or Newtonsoft.Json.JsonException)
        {
            _logger.LogErrorMessage("Public favorites loading failed.", e);
        }
    }

    public override void OnNavigatedFrom(AppNavigationContext navigationContext)
    {
        CancelOperations();
        base.OnNavigatedFrom(navigationContext);
    }

    private void CancelOperations()
    {
        CancelAndDispose(ref _loadCancellation);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !IsDisposed)
        {
            CancelOperations();
        }

        base.Dispose(disposing);
    }
}
