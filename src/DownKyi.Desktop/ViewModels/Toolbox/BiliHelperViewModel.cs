using System;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Input;
using DownKyi.Application.Desktop;
using DownKyi.Application.Diagnostics;
using DownKyi.Application.Media;
using DownKyi.Commands;
using DownKyi.Services.Toolbox;
using DownKyi.Utils;
using Microsoft.Extensions.Logging;

namespace DownKyi.ViewModels.Toolbox;

internal class BiliHelperViewModel : ViewModelBase
{
    public const string Tag = "PageToolboxBiliHelper";
    private readonly IBiliHelperCoordinator _coordinator;
    private readonly ILogger<BiliHelperViewModel> _logger;
    private readonly IPlatformLauncher _platformLauncher;
    private CancellationTokenSource? _lookupCancellation;
    private CancellationToken _pageLifetime;

    #region 页面属性申明

    private string _avid = string.Empty;

    public string Avid
    {
        get => _avid;
        set
        {
            if (SetProperty(ref _avid, value ?? string.Empty))
            {
                SetProperty(ref _bvid, _coordinator.ConvertAvidToBvid(_avid) ?? string.Empty, nameof(Bvid));
                GotoWebCommand.NotifyCanExecuteChanged();
            }
        }
    }

    private string _bvid = string.Empty;

    public string Bvid
    {
        get => _bvid;
        set
        {
            if (SetProperty(ref _bvid, value ?? string.Empty))
            {
                SetProperty(ref _avid, _coordinator.ConvertBvidToAvid(_bvid) ?? string.Empty, nameof(Avid));
                GotoWebCommand.NotifyCanExecuteChanged();
            }
        }
    }

    private string _danmakuUserId = string.Empty;

    public string DanmakuUserId
    {
        get => _danmakuUserId;
        set
        {
            if (!SetProperty(ref _danmakuUserId, value)) return;
            CancelAndDispose(ref _lookupCancellation);
            UserMid = null;
        }
    }

    private string? _userMid;

    public string? UserMid
    {
        get => _userMid;
        set => SetProperty(ref _userMid, value);
    }

    #endregion

    public BiliHelperViewModel(
        IDesktopInteractionContext desktopInteractions,
        IBiliHelperCoordinator coordinator,
        IPlatformLauncher platformLauncher,
        ILogger<BiliHelperViewModel> logger) : base(desktopInteractions)
    {
        _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
        _platformLauncher = platformLauncher ?? throw new ArgumentNullException(nameof(platformLauncher));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        GotoWebCommand = new DownKyiAsyncDelegateCommand(ExecuteGotoWebCommand, _logger,
            () => _coordinator.ConvertBvidToAvid(Bvid) != null);
    }

    #region 命令申明

    public DownKyiAsyncDelegateCommand GotoWebCommand { get; }

    private async Task ExecuteGotoWebCommand()
    {
        if (BilibiliInputParser.Parse(Bvid) is BilibiliBvidInput input
            && !await _platformLauncher.OpenUriAsync(input.CanonicalUri).ConfigureAwait(true))
        {
            Notifications.Show(DictionaryResource.GetString("OpenVideoPageFailed"));
        }
    }

    private DownKyiAsyncDelegateCommand? _findDanmakuSenderCommand;

    public DownKyiAsyncDelegateCommand FindDanmakuSenderCommand => _findDanmakuSenderCommand ??= new DownKyiAsyncDelegateCommand(ExecuteFindDanmakuSenderCommand, _logger);

    private async Task ExecuteFindDanmakuSenderCommand()
    {
        var cancellationToken = ReplaceCancellationSource(ref _lookupCancellation, _pageLifetime);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var userMid = await _coordinator
                .FindDanmakuSenderAsync(DanmakuUserId, cancellationToken)
                .ConfigureAwait(true);
            cancellationToken.ThrowIfCancellationRequested();
            if (_lookupCancellation?.Token == cancellationToken)
            {
                UserMid = userMid;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception e) when (e is ArgumentException or FormatException
            or InvalidOperationException or OverflowException)
        {
            if (cancellationToken.IsCancellationRequested) return;
            UserMid = null;
            _logger.LogErrorMessage($"Danmaku sender lookup failed ({e.GetType().Name}).");
        }
        finally
        {
            ReleaseCancellationSource(ref _lookupCancellation, cancellationToken);
        }
    }

    private DownKyiAsyncDelegateCommand? _visitUserSpaceCommand;

    public DownKyiAsyncDelegateCommand VisitUserSpaceCommand => _visitUserSpaceCommand ??= new DownKyiAsyncDelegateCommand(ExecuteVisitUserSpaceCommand, _logger);

    private async Task ExecuteVisitUserSpaceCommand()
    {
        if (UserMid == null)
        {
            return;
        }

        var userSpace = new Uri($"https://space.bilibili.com/{UserMid}");
        if (!await _platformLauncher.OpenUriAsync(userSpace).ConfigureAwait(true))
        {
            Notifications.Show(DictionaryResource.GetString("OpenUserSpaceFailed"));
        }
    }

    #endregion

    public override void OnNavigatedTo(AppNavigationContext navigationContext)
    {
        base.OnNavigatedTo(navigationContext);
        _pageLifetime = navigationContext.Parameters.GetValue<CancellationToken>("lifetime");
    }

    public override void OnNavigatedFrom(AppNavigationContext navigationContext)
    {
        CancelAndDispose(ref _lookupCancellation);
        base.OnNavigatedFrom(navigationContext);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !IsDisposed)
        {
            CancelAndDispose(ref _lookupCancellation);
        }

        base.Dispose(disposing);
    }
}
