using System;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using DownKyi.Application.Desktop;
using DownKyi.Application.Diagnostics;
using DownKyi.Application.Settings;
using DownKyi.CustomControl;
using DownKyi.Presentation;
using DownKyi.Services.Friends;
using DownKyi.Utils;
using Microsoft.Extensions.Logging;

namespace DownKyi.ViewModels.Friends;

internal class FollowerViewModel : ViewModelBase
{
    public const string Tag = "PageFriendsFollower";
    private readonly IFriendRelationCoordinator _friendRelationCoordinator;
    private readonly ILogger<FollowerViewModel> _logger;
    private readonly ISettingsStore _settingsStore;
    private CancellationTokenSource? _loadCancellation;

    private long _mid = -1;

    private const int NumberInPage = 20;

    private bool _isEnabled = true;

    public bool IsEnabled
    {
        get => _isEnabled;
        set => SetProperty(ref _isEnabled, value);
    }

    #region 页面属性申明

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

    private CustomPagerViewModel _pager = null!;

    public CustomPagerViewModel Pager
    {
        get => _pager;
        set => SetProperty(ref _pager, value);
    }

    private RangeObservableCollection<FriendInfo> _contents = new();

    public RangeObservableCollection<FriendInfo> Contents
    {
        get => _contents;
        private set => SetProperty(ref _contents, value);
    }

    #endregion

    public FollowerViewModel(
        IDesktopInteractionContext desktopInteractions,
        IFriendRelationCoordinator friendRelationCoordinator,
        ISettingsStore settingsStore,
        ILogger<FollowerViewModel> logger) : base(desktopInteractions)
    {
        _friendRelationCoordinator = friendRelationCoordinator
            ?? throw new ArgumentNullException(nameof(friendRelationCoordinator));
        _settingsStore = settingsStore ?? throw new ArgumentNullException(nameof(settingsStore));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        #region 属性初始化

        Loading = true;
        LoadingVisibility = false;
        NoDataVisibility = false;

        Contents = new RangeObservableCollection<FriendInfo>();

        #endregion
    }


    private async Task UpdateContentAsync(int current)
    {
        var cancellationToken = ReplaceCancellationSource(ref _loadCancellation);
        IsEnabled = false;

        Contents.Clear();
        ContentVisibility = false;
        LoadingVisibility = true;
        NoDataVisibility = false;

        try
        {
            var (pager, data) = await Pager.LoadAvailablePageAsync(current,
                (page, token) => _friendRelationCoordinator.LoadFollowerPageAsync(_mid, page, NumberInPage, token),
                result =>
                {
                    var count = (int)Math.Ceiling((double)(result?.Total ?? 0) / NumberInPage);
                    return _settingsStore.Current.User?.Mid == _mid ? count : Math.Min(5, count);
                },
                cancellationToken).ConfigureAwait(true);
            if (_loadCancellation?.Token != cancellationToken) return;
            if (!ReferenceEquals(Pager, pager)) ReplacePager(pager);
            if (data?.List is not { Count: > 0 }) return;

            Contents.AddRange(data.List.Select(item => new FriendInfo(
                Navigation,
                AppRoute.Friends)
            {
                Mid = item.Mid,
                Header = item.Face,
                Name = item.Name,
                Sign = item.Sign
            }));

            ContentVisibility = true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception e) when (e is HttpRequestException or IOException or InvalidOperationException
            or ArgumentException or FormatException or Newtonsoft.Json.JsonException)
        {
            _logger.LogErrorMessage("Follower page loading failed.", e);
        }
        finally
        {
            if (_loadCancellation?.Token == cancellationToken)
            {
                LoadingVisibility = false;
                NoDataVisibility = !ContentVisibility;
                IsEnabled = true;
            }
        }
    }

    private void ReplacePager(CustomPagerViewModel pager)
    {
        if (Pager != null)
        {
            Pager.CurrentChanging -= OnCurrentChangedPager;
        }

        Pager = pager;
        Pager.CurrentChanging += OnCurrentChangedPager;
    }

    private void OnCurrentChangedPager(object? sender, CancelEventArgs e)
    {
        if (!IsEnabled)
        {
            e.Cancel = true;
            return;
        }

        RunFireAndForget(UpdateContentAsync(((CustomPagerViewModel)sender!).ProposedCurrent), nameof(UpdateContentAsync), _logger);
    }

    private void InitView()
    {
        IsEnabled = true;
        ContentVisibility = false;
        LoadingVisibility = true;
        NoDataVisibility = false;

        Contents.Clear();
    }

    public override void OnNavigatedTo(AppNavigationContext navigationContext)
    {
        ArgumentNullException.ThrowIfNull(navigationContext);
        base.OnNavigatedTo(navigationContext);

        var parameter = navigationContext.Parameters.GetValue<long>("mid");
        if (parameter == 0)
        {
            return;
        }

        _mid = parameter;

        var isFirst = navigationContext.Parameters.GetValue<bool>("isFirst");
        if (!isFirst) return;
        InitView();


        ReplacePager(new CustomPagerViewModel(1, 1));
        Pager.Current = 1;
    }

    public override void OnNavigatedFrom(AppNavigationContext navigationContext)
    {
        CancelAndDispose(ref _loadCancellation);
        IsEnabled = true;
        LoadingVisibility = false;
        base.OnNavigatedFrom(navigationContext);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !IsDisposed)
        {
            CancelAndDispose(ref _loadCancellation);
            if (Pager != null)
            {
                Pager.CurrentChanging -= OnCurrentChangedPager;
            }
        }

        base.Dispose(disposing);
    }
}
