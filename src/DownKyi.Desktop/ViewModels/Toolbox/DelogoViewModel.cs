using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Shapes;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Input;
using DownKyi.Application.Desktop;
using DownKyi.Application.Diagnostics;
using DownKyi.Commands;
using DownKyi.Core.BiliApi.BiliUtils;
using DownKyi.Core.Utils.Validator;
using DownKyi.CustomControl;
using DownKyi.Infrastructure.FFmpeg;
using DownKyi.Utils;
using Microsoft.Extensions.Logging;
using Bitmap = Avalonia.Media.Imaging.Bitmap;
using Path = System.IO.Path;


namespace DownKyi.ViewModels.Toolbox;

internal class DelogoViewModel : ViewModelBase
{
    public const string Tag = "PageToolboxDelogo";

    private readonly IFilePickerService _filePickerService;
    private readonly Func<string, TimeSpan, CancellationToken, Task<MemoryStream>> _extractFrameAsync;
    private readonly Func<string, string, int, int, int, int, Action<string>?, CancellationToken, Task<bool>> _delogoAsync;
    private readonly Func<string, byte[], int, int, int, int, TimeSpan, Action<int>?, CancellationToken, Task<WatermarkTrack>> _trackWatermarkAsync;
    private readonly Func<string, byte[], int, int, int, int, TimeSpan, WatermarkTrack, bool, Action<int>?, CancellationToken, Task<WatermarkTrack>>? _resumeWatermarkAsync;
    private readonly Func<string, string, WatermarkTrack, Action<string>?, CancellationToken, Task<bool>>? _delogoTrackedAsync;
    private readonly Func<string, string, int, int, byte[], Action<string>?, CancellationToken, Task<bool>>? _delogoMaskedAsync;
    private readonly Func<string, TimeSpan, int, int, byte[], CancellationToken, Task<MemoryStream>>? _extractMaskedFrameAsync;
    private readonly ILogger<DelogoViewModel> _logger;
    private readonly ToolboxOutputBuffer _output;
    private CancellationToken _pageLifetime;
    private CancellationTokenSource? _previewCancellation;
    private CancellationTokenSource? _delogoCancellation;

    private Bitmap? _source;
    private int _frameRevision;
    private WatermarkTrack? _watermarkTrack;
    private TimeSpan _previewPosition;
    private bool _previewIsPlayback;
    private bool _previewSeeking;
    private bool _maskPreviewBusy;
    private bool _previewFrameCurrent = true;
    private long _previewGeneration;
    private bool _editingTrackedSelection;
    private bool _previewSeekFailed;
    private bool _followingTrack;
    private bool _trackingNeedsAttention;
    private bool _autoTrackMoving;
    private bool _markGapAbsent;
    private byte[]? _paintedMaskPixels;
    private int _paintedMaskWidth;
    private int _paintedMaskHeight;
    private long _paintedMaskVersion;
    private long _videoSelectionVersion;

    public IImage? Source => _source;
    public bool HasPreview => _source != null;
    public int FrameRevision => _frameRevision;
    internal TimeSpan PreviewPosition => _previewPosition;
    internal TimeSpan? AdjacentFrameTime(int direction) => _watermarkTrack?.AdjacentFrameTime(_previewPosition, direction);
    internal bool EditingTrackedSelection => _editingTrackedSelection;
    public bool HasWatermarkTrack => _watermarkTrack != null;
    public bool HasPaintedMask => _paintedMaskPixels != null;
    public bool CanPreviewPaintedMask => HasPaintedMask && CanTrackWatermark;
    public bool CanUseRectangleTracking => CanTrackWatermark && !HasPaintedMask;
    public bool CanToggleAutoTrack => !IsDelogoRunning && !_maskPreviewBusy && !HasPaintedMask;
    public bool HasTrackToClear => HasWatermarkTrack || _trackingNeedsAttention;
    public bool HasUnresolvedTrack => _watermarkTrack is { IsComplete: false };
    public bool CanNavigatePreview => !IsDelogoRunning && !_previewSeeking && !_maskPreviewBusy;
    public bool IsMaskPreviewBusy => _maskPreviewBusy;
    public bool CanTrackWatermark => CanNavigatePreview && _previewFrameCurrent;
    public bool CanMarkManualIssue => _watermarkTrack is { IsComplete: true } &&
                                      PreviewTrackFrame?.State != WatermarkFrameState.Absent && !IsDelogoRunning;
    public bool CanReopenAbsent => PreviewTrackFrame?.State == WatermarkFrameState.Absent && !IsDelogoRunning;
    public bool CanExportTracked => !HasPaintedMask && AutoTrackMoving && _watermarkTrack is { IsComplete: true } &&
                                    !_trackingNeedsAttention && !IsDelogoRunning;
    public bool CanStartDelogo => HasPreview && VideoPath is { Length: > 0 } && !IsDelogoRunning && !_maskPreviewBusy &&
                                  (CanTrackWatermark || !AutoTrackMoving || _watermarkTrack is { IsComplete: true });
    public string TrackButtonLabel => HasUnresolvedTrack
        ? DictionaryResource.GetString("DelogoTrackContinue", "Continue tracking")
        : DictionaryResource.GetString("DelogoTrackButton", "Track moving watermark");
    public IReadOnlyList<TimeSpan> TrackIssueTimes => _watermarkTrack?.IssueTimes ?? Array.Empty<TimeSpan>();
    public TimeSpan? FirstTrackIssue => _watermarkTrack?.FirstIssueTime;
    public string MarkAbsentLabel => _watermarkTrack?.FirstIssueIsBeforeTrack == true
        ? DictionaryResource.GetString("DelogoAbsentBefore", "No watermark before this point")
        : DictionaryResource.GetString("DelogoAbsentAfter", "No watermark after this point");
    public string PreviewTrackStatus => PreviewTrackFrame?.State switch
    {
        WatermarkFrameState.Tracked => DictionaryResource.GetString("DelogoFrameTracked", "This frame is tracked."),
        WatermarkFrameState.Absent => DictionaryResource.GetString("DelogoFrameAbsent", "No watermark: this frame will not be repaired."),
        WatermarkFrameState.Uncertain => DictionaryResource.GetString("DelogoFrameUncertain", "This frame needs review."),
        _ => string.Empty
    };
    public bool MarkGapAbsent
    {
        get => _markGapAbsent;
        set => SetProperty(ref _markGapAbsent, value);
    }
    public bool AutoTrackMoving
    {
        get => _autoTrackMoving;
        set
        {
            if (value && HasPaintedMask) return;
            if (SetProperty(ref _autoTrackMoving, value))
            {
                OnPropertyChanged(nameof(CanExportTracked));
                OnPropertyChanged(nameof(CanStartDelogo));
            }
        }
    }

    #region 页面属性申明

    private string? _videoPath = string.Empty;

    public string? VideoPath => _videoPath;
    public string MaskSourceKey => $"{_videoPath}\n{_videoSelectionVersion}";

    private int _logoWidth;

    public int LogoWidth
    {
        get => _logoWidth;
        set
        {
            if (!_updatingWatermarkArea && _source != null && !CanTrackWatermark) return;
            WatermarkArea = new Rect(_watermarkArea.X, _watermarkArea.Y, value, _watermarkArea.Height);
            SetProperty(ref _logoWidth, value);
        }
    }

    private int _logoHeight;

    public int LogoHeight
    {
        get => _logoHeight;
        set
        {
            if (!_updatingWatermarkArea && _source != null && !CanTrackWatermark) return;
            WatermarkArea = new Rect(_watermarkArea.X, _watermarkArea.Y, _watermarkArea.Width, value);
            SetProperty(ref _logoHeight, value);
        }
    }

    private int _logoX;

    public int LogoX
    {
        get => _logoX;
        set
        {
            if (!_updatingWatermarkArea && _source != null && !CanTrackWatermark) return;
            WatermarkArea = new Rect(value, _watermarkArea.Y, _watermarkArea.Width, _watermarkArea.Height);
            SetProperty(ref _logoX, value);
        }
    }

    private int _logoY;

    public int LogoY
    {
        get => _logoY;
        set
        {
            if (!_updatingWatermarkArea && _source != null && !CanTrackWatermark) return;
            WatermarkArea = new Rect(_watermarkArea.X, value, _watermarkArea.Width, _watermarkArea.Height);
            SetProperty(ref _logoY, value);
        }
    }

    private string _status = string.Empty;

    public string Status
    {
        get => _status;
        set => SetProperty(ref _status, value);
    }

    private bool _updatingWatermarkArea;
    private bool _isDelogoRunning;
    private string _progressText = string.Empty;

    public string ProgressText
    {
        get => _progressText;
        private set => SetProperty(ref _progressText, value);
    }

    public bool IsDelogoRunning
    {
        get => _isDelogoRunning;
        private set
        {
            if (SetProperty(ref _isDelogoRunning, value))
            {
                OnPropertyChanged(nameof(CanExportTracked));
                OnPropertyChanged(nameof(CanMarkManualIssue));
                OnPropertyChanged(nameof(CanReopenAbsent));
                OnPropertyChanged(nameof(CanNavigatePreview));
                OnPropertyChanged(nameof(CanTrackWatermark));
                OnPropertyChanged(nameof(CanPreviewPaintedMask));

                OnPropertyChanged(nameof(CanUseRectangleTracking));
                OnPropertyChanged(nameof(CanToggleAutoTrack));
                OnPropertyChanged(nameof(CanStartDelogo));
            }
        }
    }

    private Rect _watermarkArea;

    public Rect WatermarkArea
    {
        get => _watermarkArea;
        set
        {
            if (_updatingWatermarkArea) return;
            if (!_followingTrack && _source != null && !CanTrackWatermark) return;
            if (_watermarkArea == value) return;
            if (!_followingTrack && AutoTrackMoving && _watermarkTrack is { IsComplete: true } track)
            {
                _editingTrackedSelection = true;
                try
                {
                    MarkGapAbsent = false;
                    var partial = track.FrameAtOrAfter(_previewPosition).State == WatermarkFrameState.Absent
                        ? track.MarkFrameUncertainAt(_previewPosition)
                        : track.MarkUncertainFrom(_previewPosition);
                    SetWatermarkTrack(partial);
                    ProgressText = TrackResultMessage(partial);
                }
                finally { _editingTrackedSelection = false; }
            }
            else if (!_followingTrack && !HasUnresolvedTrack) ClearWatermarkTrack();
            _updatingWatermarkArea = true;
            LogoHeight = (int)Math.Round(value.Height);
            LogoWidth = (int)Math.Round(value.Width);
            LogoX = (int)Math.Round(value.X);
            LogoY = (int)Math.Round(value.Y);
            SetProperty(ref _watermarkArea, value);
            _updatingWatermarkArea = false;
        }
    }


    public IReadOnlyList<SolidColorBrush> AvailableColors { get; }


    private SolidColorBrush _selectedColor = null!;

    public SolidColorBrush SelectedColor
    {
        get => _selectedColor;
        set => SetProperty(ref _selectedColor, value);
    }

    #endregion

    public DelogoViewModel(
        IDesktopInteractionContext desktopInteractions,
        IFilePickerService filePickerService,
        FfmpegProcessor ffmpegProcessor,
        ILogger<DelogoViewModel> logger)
        : this(desktopInteractions, filePickerService,
            (ffmpegProcessor ?? throw new ArgumentNullException(nameof(ffmpegProcessor))).ExtractVideoFrameAsync,
            ffmpegProcessor.DelogoAsync, logger, FfmpegProcessor.TrackWatermarkAsync, ffmpegProcessor.DelogoTrackedAsync,
            ffmpegProcessor.DelogoMaskedAsync, ffmpegProcessor.ExtractMaskedFrameAsync, FfmpegProcessor.ResumeWatermarkAsync)
    {
    }

    internal DelogoViewModel(
        IDesktopInteractionContext desktopInteractions,
        IFilePickerService filePickerService,
        Func<string, TimeSpan, CancellationToken, Task<MemoryStream>> extractFrameAsync,
        Func<string, string, int, int, int, int, Action<string>?, CancellationToken, Task<bool>> delogoAsync,
        ILogger<DelogoViewModel> logger,
        Func<string, byte[], int, int, int, int, TimeSpan, Action<int>?, CancellationToken, Task<WatermarkTrack>>? trackWatermarkAsync = null,
        Func<string, string, WatermarkTrack, Action<string>?, CancellationToken, Task<bool>>? delogoTrackedAsync = null,
        Func<string, string, int, int, byte[], Action<string>?, CancellationToken, Task<bool>>? delogoMaskedAsync = null,
        Func<string, TimeSpan, int, int, byte[], CancellationToken, Task<MemoryStream>>? extractMaskedFrameAsync = null,
        Func<string, byte[], int, int, int, int, TimeSpan, WatermarkTrack, bool, Action<int>?, CancellationToken, Task<WatermarkTrack>>? resumeWatermarkAsync = null,
        bool? defaultAutoTrackMoving = null) : base(desktopInteractions)
    {
        _filePickerService = filePickerService ?? throw new ArgumentNullException(nameof(filePickerService));
        _extractFrameAsync = extractFrameAsync ?? throw new ArgumentNullException(nameof(extractFrameAsync));
        _delogoAsync = delogoAsync ?? throw new ArgumentNullException(nameof(delogoAsync));
        _trackWatermarkAsync = trackWatermarkAsync ?? FfmpegProcessor.TrackWatermarkAsync;
        _resumeWatermarkAsync = resumeWatermarkAsync;
        _delogoTrackedAsync = delogoTrackedAsync;
        _delogoMaskedAsync = delogoMaskedAsync;
        _extractMaskedFrameAsync = extractMaskedFrameAsync;
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _autoTrackMoving = defaultAutoTrackMoving ?? ShouldAutoTrackByDefault(
            RuntimeInformation.IsOSPlatform(OSPlatform.Windows), RuntimeInformation.ProcessArchitecture);
        _output = new ToolboxOutputBuffer(value => Status = value, PropertyChangeAsync);
        #region 属性初始化

        AvailableColors = new[]{
            new SolidColorBrush(Colors.Red),
            new SolidColorBrush(Colors.Green),
            new SolidColorBrush(Colors.Blue),
            new SolidColorBrush(Colors.White),
            new SolidColorBrush(Colors.Black),
            new SolidColorBrush(Colors.Gray),
            new SolidColorBrush(Colors.Fuchsia),
        };
        SelectedColor = AvailableColors[0];
        WatermarkArea = new Rect(20, 20, 100, 100);
        #endregion
    }

    internal static bool ShouldAutoTrackByDefault(bool isWindows, Architecture architecture) =>
        !isWindows || architecture != Architecture.X86;

    #region 命令申明

    private DownKyiAsyncDelegateCommand? _selectVideoCommand;

    public DownKyiAsyncDelegateCommand SelectVideoCommand => _selectVideoCommand ??= new DownKyiAsyncDelegateCommand(
        ExecuteSelectVideoCommand, _logger, () => !IsDisposed);

    private Task ExecuteSelectVideoCommand() => LoadVideoAsync(_filePickerService.SelectVideoAsync);

    internal void OpenDroppedVideo(string videoPath) =>
        RunFireAndForget(LoadDroppedVideoAsync(videoPath), nameof(OpenDroppedVideo), _logger);

    internal Task LoadDroppedVideoAsync(string videoPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(videoPath);
        return LoadVideoAsync(_ => Task.FromResult<string?>(videoPath));
    }

    internal void ReportInvalidVideoDrop()
    {
        var message = DictionaryResource.GetString("DelogoDropInvalid", "Drop one local video file.");
        ProgressText = message;
        Notifications.Show(message);
    }

    private async Task LoadVideoAsync(Func<CancellationToken, Task<string?>> getVideoPath)
    {
        if (IsDelogoRunning)
        {
            Notifications.Show(DictionaryResource.GetString("TipWaitTaskFinished"));
            return;
        }
        var cancellationToken = ReplaceCancellationSource(ref _previewCancellation, _pageLifetime);
        try
        {
            var videoPath = await getVideoPath(cancellationToken).ConfigureAwait(true);
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(videoPath))
            {
                return;
            }

            ProgressText = DictionaryResource.GetString("DelogoPreviewLoading", "Loading preview…");
            using var stream = await _extractFrameAsync(
                videoPath, TimeSpan.Zero, cancellationToken).ConfigureAwait(true);
            cancellationToken.ThrowIfCancellationRequested();
            Bitmap? frame = null;
            try
            {
                frame = new Bitmap(stream);
                cancellationToken.ThrowIfCancellationRequested();
                ReplacePreview(videoPath, ref frame);
                ProgressText = string.Empty;
                Status = string.Empty;
            }
            finally
            {
                frame?.Dispose();
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException
                                 or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            if (cancellationToken.IsCancellationRequested) return;
            _logger.LogErrorMessage("Delogo preview extraction failed.", e);
            ProgressText = DictionaryResource.GetString("DelogoPreviewFailed", "Could not load the video preview.");
            Notifications.Show(ProgressText);
        }
        finally
        {
            ReleaseCancellationSource(ref _previewCancellation, cancellationToken);
        }
    }

    private void ReplacePreview(string videoPath, ref Bitmap? frame)
    {
        var previous = _source;
        ClearWatermarkTrack();
        ClearPaintedMask();
        _previewPosition = TimeSpan.Zero;
        _previewIsPlayback = false;
        _previewSeekFailed = false;
        _previewGeneration = unchecked(_previewGeneration + 1);
        _videoSelectionVersion = unchecked(_videoSelectionVersion + 1);
        _videoPath = videoPath;
        _source = frame;
        frame = null;
        SetPreviewFrameCurrent(_source != null);
        try
        {
            OnPropertyChanged(nameof(VideoPath));
            OnPropertyChanged(nameof(MaskSourceKey));
            OnPropertyChanged(nameof(Source));
            OnPropertyChanged(nameof(HasPreview));
            OnPropertyChanged(nameof(CanStartDelogo));
        }
        finally
        {
            previous?.Dispose();
        }
    }

    internal void CancelPreviewRequest() => CancelAndDispose(ref _previewCancellation);

    internal void RestoreUnavailablePreview()
    {
        if (IsDisposed || _source == null || _previewFrameCurrent) return;
        SetPreviewPosition(_previewPosition);
        ObservePreviewTask(SeekPreviewAsync(_previewPosition, retryEarlier: true), nameof(RestoreUnavailablePreview));
    }

    internal void SetPreviewSeeking(bool value)
    {
        if (_previewSeeking == value) return;
        _previewSeeking = value;
        OnPropertyChanged(nameof(CanNavigatePreview));
        OnPropertyChanged(nameof(CanTrackWatermark));
        OnPropertyChanged(nameof(CanPreviewPaintedMask));

        OnPropertyChanged(nameof(CanUseRectangleTracking));
        OnPropertyChanged(nameof(CanToggleAutoTrack));
        OnPropertyChanged(nameof(CanStartDelogo));
    }

    private void SetMaskPreviewBusy(bool value)
    {
        if (_maskPreviewBusy == value) return;
        _maskPreviewBusy = value;
        OnPropertyChanged(nameof(IsMaskPreviewBusy));
        OnPropertyChanged(nameof(CanNavigatePreview));
        OnPropertyChanged(nameof(CanTrackWatermark));
        OnPropertyChanged(nameof(CanPreviewPaintedMask));

        OnPropertyChanged(nameof(CanUseRectangleTracking));
        OnPropertyChanged(nameof(CanToggleAutoTrack));
        OnPropertyChanged(nameof(CanStartDelogo));
    }

    private void InvalidatePreviewFrame()
    {
        _previewGeneration = unchecked(_previewGeneration + 1);
        SetPreviewFrameCurrent(false);
    }

    private void SetPreviewFrameCurrent(bool value)
    {
        if (_previewFrameCurrent == value) return;
        _previewFrameCurrent = value;
        OnPropertyChanged(nameof(CanTrackWatermark));
        OnPropertyChanged(nameof(CanPreviewPaintedMask));

        OnPropertyChanged(nameof(CanUseRectangleTracking));
        OnPropertyChanged(nameof(CanStartDelogo));
    }

    internal bool SetPaintedMask(int width, int height, byte[] pixels) =>
        SetPaintedMaskCore(width, height, pixels, takeOwnership: false);

    internal bool TakePaintedMaskSnapshot(PaintedMask snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return SetPaintedMaskCore(snapshot.Width, snapshot.Height, snapshot.Pixels, takeOwnership: true);
    }

    private bool SetPaintedMaskCore(int width, int height, byte[] pixels, bool takeOwnership)
    {
        ArgumentNullException.ThrowIfNull(pixels);
        if (IsDelogoRunning || !CanTrackWatermark || _source is not { } source || width <= 0 || height <= 0 ||
            source.PixelSize.Width != width || source.PixelSize.Height != height ||
            (long)width * height != pixels.Length || !pixels.Any(value => value != 0)) return false;
        if (_paintedMaskWidth == width && _paintedMaskHeight == height && _paintedMaskPixels is { } existing &&
            existing.AsSpan().SequenceEqual(pixels)) return true;
        _paintedMaskPixels = takeOwnership ? pixels : pixels.ToArray();
        _paintedMaskVersion++;
        _paintedMaskWidth = width;
        _paintedMaskHeight = height;
        AutoTrackMoving = false;
        ClearWatermarkTrack();
        NotifyPaintedMaskChanged();
        return true;
    }

    internal (int Width, int Height, byte[] Pixels)? GetPaintedMask() => _paintedMaskPixels is { } pixels
        ? (_paintedMaskWidth, _paintedMaskHeight, pixels.ToArray()) : null;

    internal void ClearPaintedMask()
    {
        if (IsDelogoRunning || _paintedMaskPixels == null) return;
        _paintedMaskPixels = null;
        _paintedMaskVersion++;
        _paintedMaskWidth = _paintedMaskHeight = 0;
        NotifyPaintedMaskChanged();
    }

    private void NotifyPaintedMaskChanged()
    {
        OnPropertyChanged(nameof(HasPaintedMask));
        OnPropertyChanged(nameof(CanPreviewPaintedMask));

        OnPropertyChanged(nameof(CanUseRectangleTracking));
        OnPropertyChanged(nameof(CanToggleAutoTrack));
        OnPropertyChanged(nameof(CanExportTracked));
        OnPropertyChanged(nameof(CanStartDelogo));
    }

    internal async Task<(MemoryStream Before, MemoryStream After)?> CreateMaskedPreviewAsync(CancellationToken cancellationToken)
    {
        if (!CanTrackWatermark || VideoPath is not { Length: > 0 } video ||
            GetPaintedMask() is not { } mask || _extractMaskedFrameAsync == null) return null;
        var position = _previewPosition;
        var generation = _previewGeneration;
        var maskVersion = _paintedMaskVersion;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _pageLifetime);
        MemoryStream? before = null;
        MemoryStream? after = null;
        SetMaskPreviewBusy(true);
        try
        {
            before = await _extractFrameAsync(video, position, linked.Token).ConfigureAwait(true);
            after = await _extractMaskedFrameAsync(video, position, mask.Width, mask.Height, mask.Pixels,
                linked.Token).ConfigureAwait(true);
            linked.Token.ThrowIfCancellationRequested();
            if (IsDisposed || VideoPath != video || _previewPosition != position || _previewGeneration != generation ||
                _paintedMaskVersion != maskVersion)
                return null;
            var result = (before, after);
            before = after = null;
            return result;
        }
        finally
        {
            if (before != null) await before.DisposeAsync().ConfigureAwait(true);
            if (after != null) await after.DisposeAsync().ConfigureAwait(true);
            SetMaskPreviewBusy(false);
        }
    }

    internal void ObservePreviewTask(Task task, string operation) => RunFireAndForget(task, operation, _logger);

    private WatermarkFrame? PreviewTrackFrame => _watermarkTrack is not { } track ? null
        : _previewIsPlayback ? track.FrameAt(_previewPosition) : track.FrameAtOrAfter(_previewPosition);

    internal void SetPreviewPosition(TimeSpan position, bool isPlayback = false)
    {
        position = position < TimeSpan.Zero ? TimeSpan.Zero : position;
        if (_previewPosition != position || isPlayback || _previewIsPlayback) InvalidatePreviewFrame();
        _previewPosition = position;
        _previewIsPlayback = isPlayback;
        OnPropertyChanged(nameof(PreviewTrackStatus));
        OnPropertyChanged(nameof(CanMarkManualIssue));
        OnPropertyChanged(nameof(CanReopenAbsent));
        if (PreviewTrackFrame is not { } frame) return;
        _followingTrack = true;
        try { WatermarkArea = new Rect(frame.Position.X, frame.Position.Y, frame.Width, frame.Height); }
        finally { _followingTrack = false; }
    }

    private void SetWatermarkTrack(WatermarkTrack? track)
    {
        _watermarkTrack = track;
        OnPropertyChanged(nameof(HasWatermarkTrack));
        OnPropertyChanged(nameof(HasTrackToClear));
        OnPropertyChanged(nameof(HasUnresolvedTrack));
        OnPropertyChanged(nameof(CanExportTracked));
        OnPropertyChanged(nameof(CanStartDelogo));
        OnPropertyChanged(nameof(CanMarkManualIssue));
        OnPropertyChanged(nameof(CanReopenAbsent));
        OnPropertyChanged(nameof(TrackButtonLabel));
        OnPropertyChanged(nameof(MarkAbsentLabel));
        OnPropertyChanged(nameof(PreviewTrackStatus));
        OnPropertyChanged(nameof(TrackIssueTimes));
        OnPropertyChanged(nameof(FirstTrackIssue));
    }

    private void ClearWatermarkTrack()
    {
        if (_watermarkTrack == null && !_trackingNeedsAttention) return;
        _trackingNeedsAttention = false;
        MarkGapAbsent = false;
        SetWatermarkTrack(null);
        ProgressText = string.Empty;
    }

    internal async Task<TimeSpan?> SeekPreviewAsync(TimeSpan position, bool retryEarlier = false)
    {
        var videoPath = _videoPath;
        if (string.IsNullOrEmpty(videoPath) || IsDisposed) return null;
        position = position < TimeSpan.Zero ? TimeSpan.Zero : position;
        if (_previewPosition != position || _previewIsPlayback) SetPreviewPosition(position);
        InvalidatePreviewFrame();
        var generation = _previewGeneration;
        var cancellationToken = ReplaceCancellationSource(ref _previewCancellation, _pageLifetime);
        try
        {
            var (frameStream, requestedPosition) = await ExtractPreviewFrameAsync(
                videoPath, position, retryEarlier, cancellationToken).ConfigureAwait(true);
            using var stream = frameStream;
            cancellationToken.ThrowIfCancellationRequested();
            if (generation != _previewGeneration || !string.Equals(videoPath, _videoPath, StringComparison.Ordinal)) return null;
            if (requestedPosition != _previewPosition) SetPreviewPosition(requestedPosition);
            generation = _previewGeneration;
            Bitmap? frame = new Bitmap(stream);
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (generation != _previewGeneration) return null;
                ReplaceFrame(ref frame);
            }
            finally
            {
                frame?.Dispose();
            }
            if (generation != _previewGeneration) return null;
            SetPreviewFrameCurrent(true);
            if (_previewSeekFailed && ProgressText == DictionaryResource.GetString("DelogoPreviewFailed", "Could not load the video preview."))
                ProgressText = string.Empty;
            _previewSeekFailed = false;
            return requestedPosition;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException
                                 or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            if (cancellationToken.IsCancellationRequested || generation != _previewGeneration ||
                !string.Equals(videoPath, _videoPath, StringComparison.Ordinal)) return null;
            _logger.LogErrorMessage("Delogo frame seek failed.", e);
            _previewSeekFailed = true;
            ProgressText = DictionaryResource.GetString("DelogoPreviewFailed", "Could not load the video preview.");
            Notifications.Show(ProgressText);
            return null;
        }
        finally
        {
            ReleaseCancellationSource(ref _previewCancellation, cancellationToken);
        }
    }

    private async Task<(MemoryStream Frame, TimeSpan Position)> ExtractPreviewFrameAsync(
        string videoPath, TimeSpan position, bool retryEarlier, CancellationToken cancellationToken)
    {
        var requested = position;
        for (var backoff = 10; ; backoff *= 2)
        {
            try
            {
                return (await _extractFrameAsync(videoPath, requested, cancellationToken).ConfigureAwait(true), requested);
            }
            catch (InvalidOperationException) when (retryEarlier && !cancellationToken.IsCancellationRequested &&
                                                     requested > TimeSpan.Zero && backoff <= 5120)
            {
                requested = TimeSpan.FromMilliseconds(Math.Max(0, position.TotalMilliseconds - backoff));
            }
        }
    }

    internal void UpdatePlaybackFrame(string videoPath, byte[] pixels, int width, int height, int sourceStride)
    {
        if (IsDisposed || !string.Equals(videoPath, _videoPath, StringComparison.Ordinal)) return;
        InvalidatePreviewFrame();
        var frame = _source as WriteableBitmap;
        var size = new PixelSize(width, height);
        if (frame == null || frame.PixelSize != size)
        {
            Bitmap? replacement = new WriteableBitmap(size, new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Opaque);
            frame = (WriteableBitmap)replacement;
            ReplaceFrame(ref replacement);
        }

        using var locked = frame.Lock();
        var rowBytes = checked(width * 4);
        for (var row = 0; row < height; row++)
        {
            Marshal.Copy(pixels, row * sourceStride, IntPtr.Add(locked.Address, row * locked.RowBytes), rowBytes);
        }

        _frameRevision = unchecked(_frameRevision + 1);
        OnPropertyChanged(nameof(FrameRevision));
    }

    private void ReplaceFrame(ref Bitmap? frame)
    {
        var previous = _source;
        _source = frame;
        frame = null;
        try
        {
            OnPropertyChanged(nameof(Source));
            OnPropertyChanged(nameof(HasPreview));
        }
        finally
        {
            previous?.Dispose();
        }
    }

    private DownKyiAsyncDelegateCommand? _delogoCommand;

    private RelayCommand<string>? _logoWidthCommand;
    private RelayCommand<string>? _logoHeightCommand;
    private RelayCommand<string>? _logoXCommand;
    private RelayCommand<string>? _logoYCommand;

    public RelayCommand<string> LogoWidthCommand =>
        _logoWidthCommand ??= RequiredParameterCommand.Create<string>(parameter =>
            ApplyGeometryInput(parameter, allowZero: false, value => LogoWidth = value,
                nameof(LogoWidth), "TipInputRightLogoWidth"));

    public RelayCommand<string> LogoHeightCommand =>
        _logoHeightCommand ??= RequiredParameterCommand.Create<string>(parameter =>
            ApplyGeometryInput(parameter, allowZero: false, value => LogoHeight = value,
                nameof(LogoHeight), "TipInputRightLogoHeight"));

    public RelayCommand<string> LogoXCommand =>
        _logoXCommand ??= RequiredParameterCommand.Create<string>(parameter =>
            ApplyGeometryInput(parameter, allowZero: true, value => LogoX = value,
                nameof(LogoX), "TipInputRightLogoX"));

    public RelayCommand<string> LogoYCommand =>
        _logoYCommand ??= RequiredParameterCommand.Create<string>(parameter =>
            ApplyGeometryInput(parameter, allowZero: true, value => LogoY = value,
                nameof(LogoY), "TipInputRightLogoY"));

    private DownKyiAsyncDelegateCommand? _trackWatermarkCommand;
    public DownKyiAsyncDelegateCommand TrackWatermarkCommand => _trackWatermarkCommand ??=
        new DownKyiAsyncDelegateCommand(ExecuteTrackWatermarkCommand, _logger);

    private RelayCommand? _clearWatermarkTrackCommand;
    public RelayCommand ClearWatermarkTrackCommand => _clearWatermarkTrackCommand ??= new RelayCommand(ClearWatermarkTrack);

    private RelayCommand? _markAbsentCommand;
    public RelayCommand MarkAbsentCommand => _markAbsentCommand ??= new RelayCommand(MarkAbsentFromIssue);

    private RelayCommand? _markIssueHereCommand;
    public RelayCommand MarkIssueHereCommand => _markIssueHereCommand ??= new RelayCommand(MarkIssueHere);

    private RelayCommand? _reopenAbsentCommand;
    public RelayCommand ReopenAbsentCommand => _reopenAbsentCommand ??= new RelayCommand(ReopenAbsent);

    private void ReopenAbsent()
    {
        if (!CanTrackWatermark || !CanReopenAbsent || _watermarkTrack is not { } track) return;
        var partial = track.MarkAllUncertainFrom(_previewPosition);
        MarkGapAbsent = false;
        SetWatermarkTrack(partial);
        ProgressText = TrackResultMessage(partial);
    }

    private void MarkIssueHere()
    {
        if (!CanTrackWatermark || !CanMarkManualIssue || _watermarkTrack is not { IsComplete: true } track) return;
        var partial = track.MarkUncertainFrom(_previewPosition);
        MarkGapAbsent = false;
        SetWatermarkTrack(partial);
        ProgressText = TrackResultMessage(partial);
    }

    private void MarkAbsentFromIssue()
    {
        if (!CanTrackWatermark || _watermarkTrack is not { IsComplete: false } track) return;
        _trackingNeedsAttention = false;
        MarkGapAbsent = false;
        var repaired = track.MarkAbsentFromFirstIssue();
        SetWatermarkTrack(repaired);
        SetPreviewPosition(_previewPosition);
        ProgressText = TrackResultMessage(repaired);
    }

    private static string TrackResultMessage(WatermarkTrack track) => track.IsComplete
        ? DictionaryResource.GetString("DelogoTrackCompleted", "Positions are estimated and may drift or miss gaps. Play or scrub through the video to review them before exporting.")
        : DictionaryResource.Format("DelogoTrackNeedsReview", "Review the marked position at {0}.",
            track.FirstIssueTime!.Value.ToString(@"hh\:mm\:ss\.fff", CultureInfo.InvariantCulture));

    private async Task ExecuteTrackWatermarkCommand()
    {
        if (!CanUseRectangleTracking) return;
        if (VideoPath is not { Length: > 0 } video || _source is null)
        {
            Notifications.Show(DictionaryResource.GetString("TipNoSelectedVideo"));
            return;
        }

        AutoTrackMoving = true;

        var area = _watermarkArea;
        var position = _previewPosition;
        var prior = _watermarkTrack is { IsComplete: false } ? _watermarkTrack : null;
        var markGapAbsent = MarkGapAbsent;
        var previousNeedsAttention = _trackingNeedsAttention;
        if (prior != null && !prior.CanResumeAt(position))
        {
            ProgressText = DictionaryResource.GetString("DelogoResumeDirection", "Select a frame in the direction of the marked issue.");
            Notifications.Show(ProgressText);
            return;
        }
        if (prior != null && markGapAbsent && !prior.CanMarkGapAbsentUntil(position))
        {
            ProgressText = DictionaryResource.GetString("DelogoGapCrossesResolved", "The interval contains reviewed frames. Choose a point before them or leave the interval unchanged.");
            Notifications.Show(ProgressText);
            return;
        }
        if (prior == null && _watermarkTrack == null) ClearWatermarkTrack();
        _trackingNeedsAttention = true;
        OnPropertyChanged(nameof(HasTrackToClear));
        var appendOutput = _output.BeginOperation();
        ProgressText = TrackStartingMessage(prior);
        appendOutput(ProgressText);
        IsDelogoRunning = true;
        _delogoCancellation = new CancellationTokenSource();
        try
        {
            using var stream = await _extractFrameAsync(video, position, _delogoCancellation.Token).ConfigureAwait(true);
            _delogoCancellation.Token.ThrowIfCancellationRequested();
            if (!string.Equals(VideoPath, video, StringComparison.Ordinal) || _watermarkArea != area) return;
            var preview = stream.ToArray();
            void ReportProgress(int count)
            {
                var message = DictionaryResource.Format("DelogoTrackProgress", "Analyzed {0} frames…", count);
                PropertyChangeAsync(() => { if (IsDelogoRunning) ProgressText = message; });
            }
            var track = prior != null && _resumeWatermarkAsync != null
                ? await _resumeWatermarkAsync(video, preview, (int)Math.Round(area.X), (int)Math.Round(area.Y),
                    (int)Math.Round(area.Width), (int)Math.Round(area.Height), position, prior, markGapAbsent,
                    ReportProgress, _delogoCancellation.Token).ConfigureAwait(true)
                : await _trackWatermarkAsync(video, preview, (int)Math.Round(area.X), (int)Math.Round(area.Y),
                    (int)Math.Round(area.Width), (int)Math.Round(area.Height), position,
                    ReportProgress, _delogoCancellation.Token).ConfigureAwait(true);
            _delogoCancellation.Token.ThrowIfCancellationRequested();
            if (!string.Equals(VideoPath, video, StringComparison.Ordinal) || _watermarkArea != area) return;
            var combined = prior == null ? track : prior.ResumeWith(track, position, markGapAbsent);
            _trackingNeedsAttention = false;
            MarkGapAbsent = false;
            SetWatermarkTrack(combined);
            SetPreviewPosition(_previewPosition);
            ProgressText = TrackResultMessage(combined);
            appendOutput(ProgressText);
        }
        catch (Exception e) when (_delogoCancellation.IsCancellationRequested &&
                                  e is OperationCanceledException or WatermarkTrackingException or IOException or InvalidOperationException)
        {
            if (string.Equals(VideoPath, video, StringComparison.Ordinal) && _watermarkArea == area)
            {
                _trackingNeedsAttention = previousNeedsAttention;
                OnPropertyChanged(nameof(HasTrackToClear));
                OnPropertyChanged(nameof(CanExportTracked));
            }
            ProgressText = DictionaryResource.GetString("DelogoCanceled", "Processing canceled.");
            appendOutput(ProgressText);
        }
        catch (WatermarkTrackingException e)
        {
            ProgressText = DictionaryResource.GetString("DelogoTrackFailed", "Tracking was uncertain. Select the watermark again on a clearer frame.");
            appendOutput(ProgressText);
            if (e.FrameNumber is int number)
                appendOutput(DictionaryResource.Format("DelogoTrackFailedFrame", "Could not locate the watermark at frame {0}.", number));
            else appendOutput(e.Message);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or
                                  DllNotFoundException or BadImageFormatException or TypeInitializationException or EntryPointNotFoundException or
                                  System.ComponentModel.Win32Exception)
        {
            _logger.LogErrorMessage("Watermark tracking failed.", e);
            ProgressText = IsMissingNativeTrackingDependency(e)
                ? DictionaryResource.GetString("DelogoTrackingNativeUnavailable", "Tracking's native library could not be loaded. Turn off tracking to use the fixed rectangle or brush.")
                : DictionaryResource.GetString("DelogoTrackFailed", "Tracking was uncertain. Select the watermark again on a clearer frame.");
            appendOutput(ProgressText);
        }
        finally
        {
            _delogoCancellation.Dispose();
            _delogoCancellation = null;
            IsDelogoRunning = false;
        }
    }

    private static bool IsMissingNativeTrackingDependency(Exception error) =>
        error is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException ||
        error is TypeInitializationException { InnerException: { } inner } && IsMissingNativeTrackingDependency(inner);

    private string TrackStartingMessage(WatermarkTrack? prior) => prior != null && _resumeWatermarkAsync != null
        ? DictionaryResource.GetString("DelogoTrackResuming", "Analyzing the unresolved section; earlier results are retained…")
        : DictionaryResource.GetString("DelogoTrackStarting", "Analyzing watermark movement…");

    public DownKyiAsyncDelegateCommand DelogoCommand => _delogoCommand ??= new DownKyiAsyncDelegateCommand(ExecuteDelogoCommand, _logger);

    private RelayCommand? _cancelDelogoCommand;
    public RelayCommand CancelDelogoCommand => _cancelDelogoCommand ??= new RelayCommand(
        () => _delogoCancellation?.Cancel());

    private async Task ExecuteDelogoCommand()
    {
        if (!ValidateDelogoRequest() || VideoPath is not { Length: > 0 } video) return;

        if (!HasPaintedMask && AutoTrackMoving && _watermarkTrack == null)
        {
            await ExecuteTrackWatermarkCommand().ConfigureAwait(true);
            if (_watermarkTrack is not { IsComplete: true }) return;
        }

        var newFileName = GetAvailableOutputPath(video);
        var appendOutput = _output.BeginOperation();
        ProgressText = DictionaryResource.GetString("DelogoStarting", "Preparing to process.");
        appendOutput(ProgressText);
        var progressFormat = DictionaryResource.GetString("DelogoProgress", "Processed {0}, speed {1}");
        string? diagnostic = null;
        void OnOutput(string output)
        {
            if (output.StartsWith("frame=", StringComparison.Ordinal))
            {
                appendOutput(output);
                var time = ReadProgressValue(output, "time=");
                var speed = ReadProgressValue(output, "speed=");
                if (!string.IsNullOrEmpty(time))
                {
                    var message = string.Format(CultureInfo.CurrentCulture, progressFormat, time, speed);
                    PropertyChangeAsync(() =>
                    {
                        if (IsDelogoRunning) ProgressText = message;
                    });
                }
            }
            else
            {
                diagnostic = output;
            }
        }

        IsDelogoRunning = true;
        _delogoCancellation = new CancellationTokenSource();
        CancelAndDispose(ref _previewCancellation);
        try
        {
            var succeeded = await ProcessSelectedWatermarkAsync(video, newFileName, OnOutput,
                _delogoCancellation.Token).ConfigureAwait(true);
            if (succeeded)
            {
                ProgressText = DictionaryResource.Format("DelogoCompleted", "Completed: {0}", newFileName);
                appendOutput(ProgressText);
            }
            else
            {
                ProgressText = DictionaryResource.GetString("DelogoFailed", "Processing failed.");
                appendOutput(ProgressText);
                if (!string.IsNullOrWhiteSpace(diagnostic)) appendOutput(diagnostic);
            }
        }
        catch (OperationCanceledException) when (_delogoCancellation.IsCancellationRequested)
        {
            ProgressText = DictionaryResource.GetString("DelogoCanceled", "Processing canceled.");
            appendOutput(ProgressText);
        }
        finally
        {
            _delogoCancellation.Dispose();
            _delogoCancellation = null;
            IsDelogoRunning = false;
        }
    }

    private bool ValidateDelogoRequest()
    {
        if (IsDelogoRunning)
        {
            Notifications.Show(DictionaryResource.GetString("TipWaitTaskFinished"));
            return false;
        }
        if (!CanStartDelogo) return false;

        if (!HasPaintedMask && (_trackingNeedsAttention || HasUnresolvedTrack) && AutoTrackMoving)
        {
            Notifications.Show(HasUnresolvedTrack
                ? DictionaryResource.GetString("DelogoTrackReviewBeforeExport", "Review the marked interval before exporting.")
                : DictionaryResource.GetString("DelogoTrackFailed", "Tracking was uncertain. Select the watermark again on a clearer frame."));
            return false;
        }

        if (VideoPath is null or "")
        {
            Notifications.Show(DictionaryResource.GetString("TipNoSelectedVideo"));
            return false;
        }

        if (!HasPaintedMask && LogoWidth == -1)
        {
            Notifications.Show(DictionaryResource.GetString("TipInputRightLogoWidth"));
            return false;
        }

        if (!HasPaintedMask && LogoHeight == -1)
        {
            Notifications.Show(DictionaryResource.GetString("TipInputRightLogoHeight"));
            return false;
        }

        if (!HasPaintedMask && LogoX == -1)
        {
            Notifications.Show(DictionaryResource.GetString("TipInputRightLogoX"));
            return false;
        }

        if (!HasPaintedMask && LogoY == -1)
        {
            Notifications.Show(DictionaryResource.GetString("TipInputRightLogoY"));
            return false;
        }

        if (HasPaintedMask && _delogoMaskedAsync == null)
        {
            ProgressText = DictionaryResource.GetString("DelogoMaskUnavailable", "Painted-mask processing is unavailable.");
            Notifications.Show(ProgressText);
            return false;
        }

        if (!HasPaintedMask && AutoTrackMoving && _delogoTrackedAsync == null)
        {
            ProgressText = DictionaryResource.GetString("DelogoTrackFailed", "Tracking was uncertain. Select the watermark again on a clearer frame.");
            Notifications.Show(ProgressText);
            return false;
        }

        return true;
    }

    private Task<bool> ProcessSelectedWatermarkAsync(string video, string destination, Action<string> output,
        CancellationToken cancellationToken)
    {
        if (GetPaintedMask() is { } mask)
        {
            return (_delogoMaskedAsync ?? throw new InvalidOperationException("Painted mask processing is unavailable."))(
                video, destination, mask.Width, mask.Height, mask.Pixels, output, cancellationToken);
        }
        if (AutoTrackMoving && _watermarkTrack is { } track && _delogoTrackedAsync != null)
            return _delogoTrackedAsync(video, destination, track, output, cancellationToken);
        return _delogoAsync(video, destination, _logoX, _logoY, _logoWidth, _logoHeight, output, cancellationToken);
    }

    private static string ReadProgressValue(string output, string key)
    {
        var index = output.IndexOf(key, StringComparison.Ordinal);
        if (index < 0) return "—";
        var value = output.AsSpan(index + key.Length).TrimStart();
        var end = value.IndexOf(' ');
        return (end < 0 ? value : value[..end]).ToString();
    }

    private static string GetAvailableOutputPath(string videoPath)
    {
        var directory = Path.GetDirectoryName(videoPath) ?? string.Empty;
        var name = Path.GetFileNameWithoutExtension(videoPath) + "_delogo";
        var extension = Path.GetExtension(videoPath);
        var candidate = Path.Combine(directory, name + extension);
        for (var index = 2; File.Exists(candidate); index++)
        {
            candidate = Path.Combine(directory, $"{name}_{index}{extension}");
        }

        return candidate;
    }

    private void ApplyGeometryInput(
        string parameter,
        bool allowZero,
        Action<int> apply,
        string propertyName,
        string validationMessageKey)
    {
        var parsed = Number.GetInt(parameter);
        var minimum = allowZero ? 0 : 1;
        if (parsed is >= 0 and <= int.MaxValue && parsed >= minimum)
        {
            apply((int)parsed);
        }
        else
        {
            Notifications.Show(DictionaryResource.GetString(validationMessageKey));
        }

        OnPropertyChanged(propertyName);
    }

    private RelayCommand<object>? _statusCommand;

    public RelayCommand<object> StatusCommand => _statusCommand ??= RequiredParameterCommand.Create<object>(ExecuteStatusCommand);

    private void ExecuteStatusCommand(object parameter)
    {
        if (parameter is not TextBox output)
        {
            return;
        }

        var scrollViewer = output.GetVisualDescendants()
            .OfType<ScrollViewer>()
            .FirstOrDefault();

        scrollViewer?.ScrollToEnd();
    }

    #endregion

    public override void OnNavigatedTo(AppNavigationContext navigationContext)
    {
        base.OnNavigatedTo(navigationContext);
        CancelAndDispose(ref _previewCancellation);
        _pageLifetime = navigationContext.Parameters.GetValue<CancellationToken>("lifetime");
    }

    public override void OnNavigatedFrom(AppNavigationContext navigationContext)
    {
        CancelAndDispose(ref _previewCancellation);
        base.OnNavigatedFrom(navigationContext);
    }

    protected override void Dispose(bool disposing)
    {
        if (IsDisposed)
        {
            return;
        }

        base.Dispose(disposing);
        if (disposing)
        {
            CancelAndDispose(ref _previewCancellation);
            if (!IsDelogoRunning)
            {
                _delogoCancellation?.Dispose();
                _delogoCancellation = null;
            }
            Bitmap? empty = null;
            ReplacePreview(string.Empty, ref empty);
        }
    }
}
