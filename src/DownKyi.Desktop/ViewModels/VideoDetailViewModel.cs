using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows.Input;
using CommunityToolkit.Mvvm.Input;
using DownKyi.Application.Desktop;
using DownKyi.Application.Diagnostics;
using DownKyi.Application.Media;
using DownKyi.Application.Settings;
using DownKyi.Commands;
using DownKyi.Images;
using DownKyi.Presentation;
using DownKyi.Services;
using DownKyi.Services.Download;
using DownKyi.Services.Video;
using DownKyi.Utils;
using DownKyi.ViewModels.Dialogs;
using DownKyi.ViewModels.UiState;
using Microsoft.Extensions.Logging;

namespace DownKyi.ViewModels;

internal sealed class VideoDetailViewModel : ViewModelBase, IVideoNavigationTarget
{
    public const string Tag = "PageVideoDetail";

    private readonly IClipboardService _clipboardService;
    private readonly IVideoDetailDownloadCoordinator _downloadCoordinator;
    private readonly ILogger<VideoDetailViewModel> _logger;
    private readonly ISettingsStore _settingsStore;
    private readonly IVideoDetailWorkflowCoordinator _workflow;
    private readonly DownKyiAsyncCommandGate _operationCommandGate;

    public VideoDetailViewModel(
        IDesktopInteractionContext desktopInteractions,
        IClipboardService clipboardService,
        ISettingsStore settingsStore,
        IVideoDetailWorkflowCoordinator workflow,
        IVideoDetailDownloadCoordinator downloadCoordinator,
        ILogger<VideoDetailViewModel> logger)
        : base(desktopInteractions)
    {
        _clipboardService = clipboardService ?? throw new ArgumentNullException(nameof(clipboardService));
        _settingsStore = settingsStore ?? throw new ArgumentNullException(nameof(settingsStore));
        _workflow = workflow ?? throw new ArgumentNullException(nameof(workflow));
        _downloadCoordinator = downloadCoordinator ?? throw new ArgumentNullException(nameof(downloadCoordinator));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _operationCommandGate = new DownKyiAsyncCommandGate(UiDispatcher);
        UiState.DownloadManage = CreateDownloadManageIcon();
        BackSpaceCommand = new RelayCommand(ExecuteBackSpace);
        DownloadManagerCommand = new RelayCommand(ExecuteDownloadManagerCommand);
        InputCommand = new DownKyiAsyncDelegateCommand(ExecuteInputCommandAsync, _logger, _ => !UiState.IsBusy, executionGate: _operationCommandGate);
        InputSearchCommand = new RelayCommand(() => _workflow.ApplySearch(UiState.InputSearchText));
        CopyCoverUrlCommand = new DownKyiAsyncDelegateCommand(ExecuteCopyCoverUrlCommandAsync, _logger);
        UpperCommand = new RelayCommand(ExecuteUpperCommand);
        SelectAllCommand = new RelayCommand(() => SetAllSelected(UiState.IsSelectAll));
        ClearSelectionCommand = new RelayCommand(() => SetAllSelected(isSelected: false));
        AddToDownloadCommand = new DownKyiAsyncDelegateCommand(AddToDownloadAsync, _logger, () => !UiState.IsBusy, executionGate: _operationCommandGate);
        UiState.IsBusyChanged += OnIsBusyChanged;
    }

    public VideoDetailUiState UiState { get; } = new();
    public RangeObservableCollection<VideoSection> VideoSections { get; } = new();

    public RelayCommand BackSpaceCommand { get; }
    public RelayCommand DownloadManagerCommand { get; }
    public DownKyiAsyncDelegateCommand InputCommand { get; }
    public ICommand InputSearchCommand { get; }
    public ICommand CopyCoverUrlCommand { get; }
    public RelayCommand UpperCommand { get; }
    public RelayCommand SelectAllCommand { get; }
    public RelayCommand ClearSelectionCommand { get; }
    public DownKyiAsyncDelegateCommand AddToDownloadCommand { get; }

    private void OnIsBusyChanged()
    {
        if (_operationCommandGate.IsExecuting)
        {
            return;
        }

        InputCommand.NotifyCanExecuteChanged();
        AddToDownloadCommand.NotifyCanExecuteChanged();
    }

    protected internal override void ExecuteBackSpace()
    {
        _workflow.Cancel();
        if (TryNavigateBack())
        {
            return;
        }

        NavigateToParent();
    }

    private void ExecuteDownloadManagerCommand()
    {
        Navigation.Navigate(new AppNavigationRequest(
            AppRoute.DownloadManager,
            ParentRoute));
    }

    private Task ExecuteInputCommandAsync(object? parameter)
    {
        if (IsDisposed)
        {
            return Task.CompletedTask;
        }

        var input = parameter as BilibiliMediaInput
            ?? SearchService.ParseInput(UiState.InputText) as BilibiliMediaInput;
        if (input == null)
        {
            if (string.IsNullOrWhiteSpace(UiState.InputText) && UiState.VideoInfoView == null)
            {
                UiState.DisplayState = VideoDetailDisplayState.Idle;
                UiState.SetOperationStatus(VideoDetailOperationStatus.None, string.Empty);
            }
            else
            {
                UiState.SetOperationStatus(
                    VideoDetailOperationStatus.Error,
                    StatusText("VideoDetailStatusNoContent", "没有找到可解析的视频内容。"));
            }

            return Task.CompletedTask;
        }

        return RunOperationAsync(async operation =>
        {
            var selection = UiState.VideoInfoView != null && VideoSelectionState.IsRefresh(_workflow.CurrentInput, input)
                ? _workflow.CaptureSelection()
                : null;

            _workflow.Reset();
            UiState.GridResetVersion++;
            UiState.DisplayState = VideoDetailDisplayState.Busy;
            UiState.VideoInfoView = null;
            UiState.SelectedVideoPage = null;
            if (VideoSections.Count > 0)
            {
                VideoSections.Clear();
            }

            UiState.SetOperationStatus(
                VideoDetailOperationStatus.Running,
                StatusText("VideoDetailStatusLoading", "正在读取视频信息……"));
            UiState.InputText = input.CanonicalUri.AbsoluteUri;
            _logger.LogDebugMessage("Processing captured video input.");
            var result = await _workflow.LoadDetailAsync(operation, input).ConfigureAwait(true);
            ApplyVideoDetailResult(result, operation, selection);
        }, VideoDetailDisplayState.Empty);
    }

    private async Task ExecuteCopyCoverUrlCommandAsync()
    {
        if (UiState.VideoInfoView?.CoverUrl is not { } coverUrl)
        {
            return;
        }

        await _clipboardService.SetTextAsync(coverUrl).ConfigureAwait(true);
        _logger.LogInformationMessage("Video cover URL copied to the clipboard.");
    }

    private void ExecuteUpperCommand()
    {
        if (UiState.VideoInfoView != null)
        {
            var route = _settingsStore.Current.User.Mid == UiState.VideoInfoView.UpperMid
                ? AppRoute.MySpace
                : AppRoute.UserSpace;
            Navigation.Navigate(new AppNavigationRequest(
                route,
                AppRoute.VideoDetail,
                UiState.VideoInfoView.UpperMid));
        }
    }

    private void SetAllSelected(bool isSelected)
    {
        VideoSelectionState.SetAllSelected(VideoSelectionState.GetSelectedSection(VideoSections), isSelected);
        UiState.IsSelectAll = isSelected;
    }

    private Task AddToDownloadAsync()
    {
        return RunOperationAsync(async operation =>
        {
            if (UiState.VideoInfoView is not { } videoInfo)
            {
                PublishAddResult(DownloadAddResult.Stopped(
                    DownloadAddOutcome.Rejected,
                    DownloadAddStopReason.NoPagesSelected));
                return;
            }

            var input = _workflow.CurrentInput;
            if (input == null)
            {
                PublishAddResult(DownloadAddResult.Stopped(
                    DownloadAddOutcome.Rejected,
                    DownloadAddStopReason.UnsupportedInput));
                return;
            }

            UiState.SetOperationStatus(
                VideoDetailOperationStatus.Running,
                StatusText("VideoDetailStatusAddingDownloads", "正在建立下载任务……"));
            var result = await _downloadCoordinator.AddAsync(
                input,
                videoInfo,
                VideoSections,
                isAll: false,
                operation.CancellationToken).ConfigureAwait(true);
            if (IsCurrent(operation))
            {
                PublishAddResult(result);
            }
        }, null);
    }

    private void ApplyVideoDetailResult(
        VideoDetailParseResult result,
        VideoDetailOperation operation,
        VideoSelectionSnapshot? selection)
    {
        if (!IsCurrent(operation))
        {
            return;
        }

        operation.CancellationToken.ThrowIfCancellationRequested();
        if (result.Outcome == VideoDetailParseOutcome.NoContent)
        {
            UiState.DisplayState = VideoDetailDisplayState.Empty;
            UiState.SetOperationStatus(
                VideoDetailOperationStatus.Error,
                StatusText(
                    "VideoDetailStatusNoContent",
                    "没有找到可解析的视频内容。"));
            return;
        }

        UiState.VideoInfoView = result.VideoInfoView;
        VideoSections.ReplaceRange(result.VideoSections);
        if (selection != null)
        {
            VideoSelectionState.Restore(VideoSections, selection);
        }
        else if (_workflow.CurrentInput is { } input)
        {
            UiState.SelectedVideoPage = VideoSelectionState.SelectInputPage(VideoSections, input);
        }
        UiState.DisplayState = VideoDetailDisplayState.Content;
        UiState.SetOperationStatus(
            VideoDetailOperationStatus.Success,
            StatusText("VideoDetailStatusLoaded", "视频信息已载入，可选择内容并下载。"));
    }

    private void PublishAddResult(DownloadAddResult result)
    {
        var notification = DownloadAddNotificationFormatter.Create(result);
        Notifications.Show(notification.Message);
        UiState.SetOperationStatus(notification.Kind switch
        {
            DownloadAddNotificationKind.Success => VideoDetailOperationStatus.Success,
            DownloadAddNotificationKind.Warning => VideoDetailOperationStatus.Warning,
            DownloadAddNotificationKind.Canceled => VideoDetailOperationStatus.Canceled,
            DownloadAddNotificationKind.Error => VideoDetailOperationStatus.Error,
            _ => throw new ArgumentOutOfRangeException(nameof(result), notification.Kind, null)
        }, notification.Message);
    }

    private async Task RunOperationAsync(
        Func<VideoDetailOperation, Task> action,
        VideoDetailDisplayState? failureState)
    {
        if (IsDisposed)
        {
            return;
        }

        var operation = _workflow.StartOperation();
        try
        {
            await action(operation).ConfigureAwait(true);
        }
        catch (DownloadAddCanceledException exception)
        {
            if (IsCurrent(operation))
            {
                UiState.DisplayState = RestingDisplayState;
                PublishAddResult(exception.PartialResult);
            }
        }
        catch (OperationCanceledException) when (operation.CancellationToken.IsCancellationRequested)
        {
            if (IsCurrent(operation))
            {
                UiState.DisplayState = RestingDisplayState;
                UiState.SetOperationStatus(
                    VideoDetailOperationStatus.Canceled,
                    StatusText("VideoDetailStatusCanceled", "操作已取消。"));
            }
        }
        catch (Exception exception) when (IsExpectedOperationException(exception))
        {
            if (IsCurrent(operation))
            {
                _logger.LogErrorMessage("Video detail operation failed.", exception);
                Notifications.Show(exception.Message);
                UiState.DisplayState = failureState ?? RestingDisplayState;
                UiState.SetOperationStatus(VideoDetailOperationStatus.Error, exception.Message);
            }
        }
        finally
        {
            if (UiState.IsOperationRunning && IsCurrent(operation))
            {
                UiState.DisplayState = failureState ?? RestingDisplayState;
                UiState.SetOperationStatus(
                    VideoDetailOperationStatus.Error,
                    StatusText("VideoDetailStatusFailed", "操作失败，请查看日志。"));
            }
        }
    }

    private bool IsCurrent(VideoDetailOperation operation) => !IsDisposed && _workflow.IsCurrent(operation);

    private VideoDetailDisplayState RestingDisplayState => UiState.VideoInfoView == null
        ? VideoDetailDisplayState.Idle
        : VideoDetailDisplayState.Content;

    private static bool IsExpectedOperationException(Exception exception)
    {
        return exception is System.Net.Http.HttpRequestException or InvalidOperationException
            or ArgumentException or FormatException or RegexMatchTimeoutException
            or Newtonsoft.Json.JsonException or System.IO.IOException
            or UnauthorizedAccessException;
    }

    private static string StatusText(string resourceKey, string fallback)
    {
        var text = DictionaryResource.GetString(resourceKey);
        return string.IsNullOrWhiteSpace(text) ? fallback : text;
    }

    private static VectorImage CreateDownloadManageIcon()
    {
        var icon = ButtonIcon.DownloadManage;
        icon.Height = 24;
        icon.Width = 24;
        return icon;
    }

    public bool ShouldSuppressNavigation(VideoNavigationPayload payload) =>
        payload.SuppressDuplicate && UiState.VideoInfoView != null && _workflow.CurrentInput == payload.Input;

    public override void OnNavigatedTo(AppNavigationContext navigationContext)
    {
        ArgumentNullException.ThrowIfNull(navigationContext);
        UiState.DownloadManage = CreateDownloadManageIcon();
        if (navigationContext.Parameter is VideoNavigationPayload payload && !ShouldSuppressNavigation(payload))
        {
            InputCommand.Execute(payload.Input);
        }

        base.OnNavigatedTo(navigationContext);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !IsDisposed)
        {
            UiState.IsBusyChanged -= OnIsBusyChanged;
            _workflow.Dispose();
        }

        base.Dispose(disposing);
    }
}
