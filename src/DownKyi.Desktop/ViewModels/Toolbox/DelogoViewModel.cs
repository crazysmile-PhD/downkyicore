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
    private readonly Func<string, string, int, int, byte[], Action<string>?, CancellationToken, Task<bool>>? _delogoMaskedAsync;
    private readonly Func<string, TimeSpan, int, int, byte[], CancellationToken, Task<MemoryStream>>? _extractMaskedFrameAsync;
    private readonly ILogger<DelogoViewModel> _logger;
    private readonly ToolboxOutputBuffer _output;
    private CancellationToken _pageLifetime;
    private CancellationTokenSource? _previewCancellation;
    private CancellationTokenSource? _delogoCancellation;

    private Bitmap? _source;
    private int _frameRevision;
    private TimeSpan _previewPosition;
    private bool _previewIsPlayback;
    private bool _previewSeeking;
    private bool _maskPreviewBusy;
    private bool _previewFrameCurrent = true;
    private long _previewGeneration;
    private bool _previewSeekFailed;
    private byte[]? _paintedMaskPixels;
    private int _paintedMaskWidth;
    private int _paintedMaskHeight;
    private long _paintedMaskVersion;
    private long _videoSelectionVersion;

    public IImage? Source => _source;
    public bool HasPreview => _source != null;
    public int FrameRevision => _frameRevision;
    internal TimeSpan PreviewPosition => _previewPosition;
    public bool HasPaintedMask => _paintedMaskPixels != null;
    public bool CanPreviewPaintedMask => HasPaintedMask && CanEditWatermark;
    public bool CanUseRectangle => CanEditWatermark && !HasPaintedMask;
    public bool CanNavigatePreview => !IsDelogoRunning && !_previewSeeking && !_maskPreviewBusy;
    public bool IsMaskPreviewBusy => _maskPreviewBusy;
    public bool CanEditWatermark => CanNavigatePreview && _previewFrameCurrent;
    public bool CanStartDelogo => HasPreview && VideoPath is { Length: > 0 } && !IsDelogoRunning && !_maskPreviewBusy;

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
            if (!_updatingWatermarkArea && _source != null && !CanEditWatermark) return;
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
            if (!_updatingWatermarkArea && _source != null && !CanEditWatermark) return;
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
            if (!_updatingWatermarkArea && _source != null && !CanEditWatermark) return;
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
            if (!_updatingWatermarkArea && _source != null && !CanEditWatermark) return;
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
                OnPropertyChanged(nameof(CanNavigatePreview));
                OnPropertyChanged(nameof(CanEditWatermark));
                OnPropertyChanged(nameof(CanPreviewPaintedMask));

                OnPropertyChanged(nameof(CanUseRectangle));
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
            if (_source != null && !CanEditWatermark) return;
            if (_watermarkArea == value) return;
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
            ffmpegProcessor.DelogoAsync, logger, ffmpegProcessor.DelogoMaskedAsync, ffmpegProcessor.ExtractMaskedFrameAsync)
    {
    }

    internal DelogoViewModel(
        IDesktopInteractionContext desktopInteractions,
        IFilePickerService filePickerService,
        Func<string, TimeSpan, CancellationToken, Task<MemoryStream>> extractFrameAsync,
        Func<string, string, int, int, int, int, Action<string>?, CancellationToken, Task<bool>> delogoAsync,
        ILogger<DelogoViewModel> logger,
        Func<string, string, int, int, byte[], Action<string>?, CancellationToken, Task<bool>>? delogoMaskedAsync = null,
        Func<string, TimeSpan, int, int, byte[], CancellationToken, Task<MemoryStream>>? extractMaskedFrameAsync = null) : base(desktopInteractions)
    {
        _filePickerService = filePickerService ?? throw new ArgumentNullException(nameof(filePickerService));
        _extractFrameAsync = extractFrameAsync ?? throw new ArgumentNullException(nameof(extractFrameAsync));
        _delogoAsync = delogoAsync ?? throw new ArgumentNullException(nameof(delogoAsync));
        _delogoMaskedAsync = delogoMaskedAsync;
        _extractMaskedFrameAsync = extractMaskedFrameAsync;
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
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
            ProgressText = PreviewFailureMessage(e);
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
        OnPropertyChanged(nameof(CanEditWatermark));
        OnPropertyChanged(nameof(CanPreviewPaintedMask));

        OnPropertyChanged(nameof(CanUseRectangle));
        OnPropertyChanged(nameof(CanStartDelogo));
    }

    private void SetMaskPreviewBusy(bool value)
    {
        if (_maskPreviewBusy == value) return;
        _maskPreviewBusy = value;
        OnPropertyChanged(nameof(IsMaskPreviewBusy));
        OnPropertyChanged(nameof(CanNavigatePreview));
        OnPropertyChanged(nameof(CanEditWatermark));
        OnPropertyChanged(nameof(CanPreviewPaintedMask));

        OnPropertyChanged(nameof(CanUseRectangle));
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
        OnPropertyChanged(nameof(CanEditWatermark));
        OnPropertyChanged(nameof(CanPreviewPaintedMask));

        OnPropertyChanged(nameof(CanUseRectangle));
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
        if (IsDelogoRunning || !CanEditWatermark || _source is not { } source || width <= 0 || height <= 0 ||
            source.PixelSize.Width != width || source.PixelSize.Height != height ||
            (long)width * height != pixels.Length || !pixels.Any(value => value != 0)) return false;
        if (_paintedMaskWidth == width && _paintedMaskHeight == height && _paintedMaskPixels is { } existing &&
            existing.AsSpan().SequenceEqual(pixels)) return true;
        _paintedMaskPixels = takeOwnership ? pixels : pixels.ToArray();
        _paintedMaskVersion++;
        _paintedMaskWidth = width;
        _paintedMaskHeight = height;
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

        OnPropertyChanged(nameof(CanUseRectangle));
        OnPropertyChanged(nameof(CanStartDelogo));
    }

    internal async Task<(MemoryStream Before, MemoryStream After)?> CreateMaskedPreviewAsync(CancellationToken cancellationToken)
    {
        if (!CanEditWatermark || VideoPath is not { Length: > 0 } video ||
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

    internal void SetPreviewPosition(TimeSpan position, bool isPlayback = false)
    {
        position = position < TimeSpan.Zero ? TimeSpan.Zero : position;
        if (_previewPosition != position || isPlayback || _previewIsPlayback) InvalidatePreviewFrame();
        _previewPosition = position;
        _previewIsPlayback = isPlayback;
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
            if (_previewSeekFailed && IsPreviewFailureMessage(ProgressText))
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
            ProgressText = PreviewFailureMessage(e);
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
            catch (InvalidOperationException e) when (e is not FfmpegRuntimeCompatibilityException && retryEarlier && !cancellationToken.IsCancellationRequested &&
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

    public DownKyiAsyncDelegateCommand DelogoCommand => _delogoCommand ??= new DownKyiAsyncDelegateCommand(ExecuteDelogoCommand, _logger);

    private RelayCommand? _cancelDelogoCommand;
    public RelayCommand CancelDelogoCommand => _cancelDelogoCommand ??= new RelayCommand(
        () => _delogoCancellation?.Cancel());

    private async Task ExecuteDelogoCommand()
    {
        if (!ValidateDelogoRequest() || VideoPath is not { Length: > 0 } video) return;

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
        catch (FfmpegRuntimeCompatibilityException e)
        {
            ProgressText = CompatibilityMessage(e.Kind);
            appendOutput(ProgressText);
            Notifications.Show(ProgressText);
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
            RestoreUnavailablePreview();
        }
    }

    internal static string PreviewFailureMessage(Exception error) => error is FfmpegRuntimeCompatibilityException compatibility
        ? CompatibilityMessage(compatibility.Kind)
        : DictionaryResource.GetString("DelogoPreviewFailed", "Could not load the video preview.");

    private static bool IsPreviewFailureMessage(string message) =>
        message == DictionaryResource.GetString("DelogoPreviewFailed", "Could not load the video preview.") ||
        Enum.GetValues<FfmpegRuntimeCompatibilityKind>().Any(kind => message == CompatibilityMessage(kind));

    private static string CompatibilityMessage(FfmpegRuntimeCompatibilityKind kind) => kind switch
    {
        FfmpegRuntimeCompatibilityKind.Libva => DictionaryResource.GetString("DelogoFfmpegLibvaIncompatible",
            "FFmpeg could not load a compatible libva video library. Update libva from your system's official packages; if unavailable, upgrade your distribution, then restart the app."),
        FfmpegRuntimeCompatibilityKind.Glibc => DictionaryResource.GetString("DelogoFfmpegGlibcIncompatible",
            "FFmpeg requires a newer system C or C++ runtime. Update or upgrade your Linux distribution, then restart the app."),
        FfmpegRuntimeCompatibilityKind.MacLibrary => DictionaryResource.GetString("DelogoFfmpegMacIncompatible",
            "FFmpeg could not load a compatible system library. Update the app and macOS, then restart the app."),
        _ => DictionaryResource.GetString("DelogoFfmpegLibraryIncompatible",
            "FFmpeg could not load a required system library. Install or update the required libraries from your system's official packages; if needed, upgrade your system, then restart the app.")
    };

    private bool ValidateDelogoRequest()
    {
        if (IsDelogoRunning)
        {
            Notifications.Show(DictionaryResource.GetString("TipWaitTaskFinished"));
            return false;
        }
        if (!CanStartDelogo) return false;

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

        if (!HasPaintedMask && _source is { } frame &&
            (LogoX < 1 || LogoY < 1 || LogoWidth < 1 || LogoHeight < 1 ||
             (long)LogoX + LogoWidth >= frame.PixelSize.Width ||
             (long)LogoY + LogoHeight >= frame.PixelSize.Height))
        {
            var message = DictionaryResource.GetString("DelogoRectangleOutsideFrame",
                "Keep the rectangle at least one pixel inside each edge. For very small videos, use a painted mask.");
            ProgressText = message;
            Notifications.Show(message);
            return false;
        }

        if (HasPaintedMask && _delogoMaskedAsync == null)
        {
            ProgressText = DictionaryResource.GetString("DelogoMaskUnavailable", "Painted-mask processing is unavailable.");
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
