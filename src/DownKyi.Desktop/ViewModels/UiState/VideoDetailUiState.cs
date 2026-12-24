using System;
using CommunityToolkit.Mvvm.ComponentModel;
using DownKyi.Images;
using DownKyi.Presentation;

namespace DownKyi.ViewModels.UiState;

internal enum VideoDetailDisplayState
{
    Idle,
    Busy,
    Content,
    Empty
}

internal enum VideoDetailOperationStatus
{
    None,
    Running,
    Success,
    Warning,
    Canceled,
    Error
}

internal sealed partial class VideoDetailUiState : ObservableObject
{
    public event Action? IsBusyChanged;

    [ObservableProperty]
    private string? _inputText;

    [ObservableProperty]
    private string _inputSearchText = string.Empty;

    [ObservableProperty]
    private VectorImage _downloadManage = ButtonIcon.DownloadManage;

    public string OperationStatusText { get; private set; } = string.Empty;

    public VideoDetailOperationStatus OperationStatus { get; private set; }

    public VectorImage OperationStatusIcon => OperationStatus switch
    {
        VideoDetailOperationStatus.Error => SystemIcon.Current.Error,
        VideoDetailOperationStatus.Warning => SystemIcon.Current.Warning,
        _ => SystemIcon.Current.Info
    };

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsContentVisible))]
    private VideoInfoView? _videoInfoView;

    [ObservableProperty]
    private bool _isSelectAll;

    [ObservableProperty]
    private int _gridResetVersion;

    [ObservableProperty]
    private VideoPage? _selectedVideoPage;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsContentVisible))]
    [NotifyPropertyChangedFor(nameof(IsEmptyVisible))]
    private VideoDetailDisplayState _displayState;

    public bool IsBusy => DisplayState == VideoDetailDisplayState.Busy;

    public bool IsOperationStatusVisible => OperationStatus != VideoDetailOperationStatus.None
                                            && !string.IsNullOrWhiteSpace(OperationStatusText);

    public bool IsOperationRunning => OperationStatus == VideoDetailOperationStatus.Running;

    public bool IsOperationSettled => OperationStatus is not VideoDetailOperationStatus.None
        and not VideoDetailOperationStatus.Running;

    public void SetOperationStatus(VideoDetailOperationStatus status, string message)
    {
        if (OperationStatus == status && OperationStatusText == message) return;

        var previousStatus = OperationStatus;
        var previousText = OperationStatusText;
        var previousIcon = OperationStatusIcon;
        var wasVisible = IsOperationStatusVisible;
        var wasRunning = IsOperationRunning;
        var wasSettled = IsOperationSettled;

        OperationStatus = status;
        OperationStatusText = message;

        if (previousStatus != status) OnPropertyChanged(nameof(OperationStatus));
        if (previousText != message) OnPropertyChanged(nameof(OperationStatusText));
        if (previousIcon != OperationStatusIcon) OnPropertyChanged(nameof(OperationStatusIcon));
        if (wasVisible != IsOperationStatusVisible) OnPropertyChanged(nameof(IsOperationStatusVisible));
        if (wasRunning != IsOperationRunning) OnPropertyChanged(nameof(IsOperationRunning));
        if (wasSettled != IsOperationSettled) OnPropertyChanged(nameof(IsOperationSettled));
    }

    public bool IsContentVisible => DisplayState == VideoDetailDisplayState.Content
                                    || (DisplayState == VideoDetailDisplayState.Busy && VideoInfoView != null);

    public bool IsEmptyVisible => DisplayState == VideoDetailDisplayState.Empty;

    partial void OnDisplayStateChanged(VideoDetailDisplayState oldValue, VideoDetailDisplayState newValue)
    {
        if ((oldValue == VideoDetailDisplayState.Busy) != (newValue == VideoDetailDisplayState.Busy))
        {
            IsBusyChanged?.Invoke();
            OnPropertyChanged(nameof(IsBusy));
        }
    }
}
