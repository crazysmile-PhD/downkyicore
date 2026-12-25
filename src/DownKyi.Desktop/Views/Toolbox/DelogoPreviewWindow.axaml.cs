using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using DownKyi.CustomControl;
using DownKyi.Utils;
using DownKyi.ViewModels.Toolbox;
using LibVLCSharp.Shared;

namespace DownKyi.Views.Toolbox;

internal partial class DelogoPreviewWindow : Window
{
    private readonly DispatcherTimer _playbackTimer = new() { Interval = TimeSpan.FromMilliseconds(50) };
    private readonly DispatcherTimer _seekTimer = new() { Interval = TimeSpan.FromMilliseconds(180) };
    private DelogoViewModel? _model;
    private DelogoPlaybackSession? _session;
    private CancellationTokenSource? _loadCancellation;
    private CancellationTokenSource? _assistCancellation;
    private bool _restoringPaintedMask;
    private long _duration;
    private long _position;
    private long _startPosition;
    private bool _started;
    private bool _starting;
    private bool _playing;
    private long? _restartPosition;
    private bool _updatingTimeline;
    private bool _closed;
    private bool _pointerOverPreview;
    private bool _spacePanActive;
    private int _seekGeneration;
    private int _assistGeneration;

    public DelogoPreviewWindow()
    {
        InitializeComponent();
        DelogoVideoDrop.Attach(PreviewDropZone, PreviewDropHighlight);
        _playbackTimer.Tick += PlaybackTimerTick;
        _seekTimer.Tick += SeekTimerTick;
        Preview.AddHandler(InputElement.PointerPressedEvent, PreviewPointerPressed, RoutingStrategies.Tunnel);
        Preview.PaintedMaskChanged += PaintedMaskChanged;
        Preview.AssistSelectionStarted += AssistSelectionStarted;
        Preview.AssistSelectionCompleted += AssistSelectionCompleted;
        Preview.PointerEntered += (_, _) => _pointerOverPreview = true;
        Preview.PointerExited += (_, _) => { _pointerOverPreview = false; Preview.StopKeyboardPan(); };
        Deactivated += PreviewDeactivated;
        RectangleMode.PropertyChanged += ToolSelectionChanged;
        AssistMode.PropertyChanged += ToolSelectionChanged;
        MaskPaintMode.PropertyChanged += ToolSelectionChanged;
        MaskEraseMode.PropertyChanged += ToolSelectionChanged;
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        _model = DataContext as DelogoViewModel;
        if (_model == null) return;
        _model.PropertyChanged += ModelPropertyChanged;
        if (_model.HasPaintedMask) MaskPaintMode.IsChecked = true;
        UpdateMaskInteraction();
        if (_model.GetPaintedMask() is { } mask)
        {
            _restoringPaintedMask = true;
            try { Preview.SetPaintedMask(mask.Width, mask.Height, mask.Pixels); }
            finally { _restoringPaintedMask = false; }
            MaskStatus.Text = DictionaryResource.GetString("DelogoMaskActive", "Painted mask applied at a fixed position for the whole video.");
        }
        LoadVideo((long)_model.PreviewPosition.TotalMilliseconds);
    }

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        _playbackTimer.Stop();
        CancelScheduledSeek();
        _loadCancellation?.Cancel();
        if (_model != null) _model.PropertyChanged -= ModelPropertyChanged;
        Preview.PaintedMaskChanged -= PaintedMaskChanged;
        Preview.AssistSelectionStarted -= AssistSelectionStarted;
        Preview.AssistSelectionCompleted -= AssistSelectionCompleted;
        Preview.Dispose();
        CancelAssistSelection();
        RetireSession();
        _model?.RestoreUnavailablePreview();
        base.OnClosed(e);
    }

    private void ModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_assistCancellation != null && (e.PropertyName == nameof(DelogoViewModel.FrameRevision) ||
            e.PropertyName == nameof(DelogoViewModel.VideoPath) ||
            (e.PropertyName == nameof(DelogoViewModel.CanEditWatermark) && _model?.CanEditWatermark != true)))
            CancelAssistSelection();
        if (e.PropertyName == nameof(DelogoViewModel.CanEditWatermark)) UpdateMaskInteraction();
        if (e.PropertyName == nameof(DelogoViewModel.IsMaskPreviewBusy)) UpdatePlaybackAvailability();
        if (e.PropertyName == nameof(DelogoViewModel.VideoPath)) LoadVideo();
        if (e.PropertyName == nameof(DelogoViewModel.IsDelogoRunning))
        {
            if (_model?.IsDelogoRunning == true)
            {
                CancelScheduledSeek();
                if (_playing) PausePlayback();
            }
            UpdatePlaybackAvailability();
        }
    }

    private void UpdatePlaybackAvailability()
    {
        var enabled = _session != null && _model is { IsDelogoRunning: false, IsMaskPreviewBusy: false };
        PlayPauseButton.IsEnabled = enabled;
        Timeline.IsEnabled = enabled;
    }

    private void LoadVideo(long startPosition = 0, bool startPlaying = false, bool resetZoom = true)
    {
        _loadCancellation?.Cancel();
        _loadCancellation = null;
        CancelScheduledSeek();
        _playbackTimer.Stop();
        RetireSession();
        _duration = 0;
        _position = 0;
        _started = false;
        _starting = false;
        _playing = false;
        _restartPosition = null;
        PlayPauseButton.IsEnabled = false;
        Timeline.IsEnabled = false;
        SetPosition(0);
        SetPlayButton();
        PlaybackStatus.Text = string.Empty;
        if (resetZoom) Preview.ResetZoom();

        if (_closed || _model?.VideoPath is not { Length: > 0 } path || _model.Source is not Bitmap frame) return;
        var cancellation = new CancellationTokenSource();
        _loadCancellation = cancellation;
        _model.SetPreviewSeeking(true);
        PlaybackStatus.Text = DictionaryResource.GetString("DelogoPlaybackLoading", "Preparing video playback…");
        _model.ObservePreviewTask(
            LoadVideoAsync(path, frame.PixelSize.Width, frame.PixelSize.Height, startPosition, startPlaying, cancellation),
            nameof(LoadVideoAsync));
    }

    private async Task LoadVideoAsync(string path, int width, int height, long startPosition, bool startPlaying,
        CancellationTokenSource cancellation)
    {
        DelogoPlaybackSession? candidate = null;
        try
        {
            candidate = await DelogoPlaybackSession.CreateAsync(path, width, height,
                (pixels, pixelWidth, pixelHeight, stride) =>
                    _model?.UpdatePlaybackFrame(path, pixels, pixelWidth, pixelHeight, stride),
                cancellation.Token).ConfigureAwait(true);
            if (_closed || cancellation.IsCancellationRequested || !ReferenceEquals(_loadCancellation, cancellation)) return;
            _session = candidate;
            candidate = null;
            _duration = _session.Duration;
            _updatingTimeline = true;
            Timeline.Maximum = _duration;
            _updatingTimeline = false;
            SetPosition(startPosition);
            SchedulePreviewSeek();
            UpdatePlaybackAvailability();
            _playbackTimer.Start();
            if (startPlaying) StartPlayback();
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            return;
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException or IOException
                                  or UnauthorizedAccessException or DllNotFoundException or BadImageFormatException
                                  or TypeInitializationException or EntryPointNotFoundException or VLCException
                                  or OverflowException or OutOfMemoryException)
        {
            Trace.TraceError("Could not initialize video preview playback: {0}", e.GetType().Name);
            if (!_closed && ReferenceEquals(_loadCancellation, cancellation))
            {
                _model?.SetPreviewSeeking(false);
                if (OperatingSystem.IsLinux() && IsNativeLibraryLoadFailure(e))
                    PlaybackStatus.Text = DictionaryResource.GetString("DelogoLinuxVlcUnavailable", "Video preview could not load LibVLC. Install your distribution's libvlc and VLC plugins, then restart the app.");
                else ShowPlaybackError();
            }
        }
        finally
        {
            try
            {
                if (candidate != null) await candidate.DisposeAsync().ConfigureAwait(true);
            }
            finally
            {
                if (ReferenceEquals(_loadCancellation, cancellation)) _loadCancellation = null;
                cancellation.Dispose();
            }
        }
    }

    private static bool IsNativeLibraryLoadFailure(Exception error)
    {
        while (error is TypeInitializationException { InnerException: { } inner }) error = inner;
        return error is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException;
    }

    private void PlayPauseClick(object? sender, RoutedEventArgs e)
    {
        if (_session == null) return;
        if (_playing)
        {
            PausePlayback();
            SetPosition(_position);
            SchedulePreviewSeek();
            return;
        }

        if (_restartPosition is { } restartAt)
        {
            _model?.CancelPreviewRequest();
            LoadVideo(restartAt, startPlaying: true, resetZoom: false);
            return;
        }

        StartPlayback();
    }

    private void StartPlayback()
    {
        if (_session == null) return;
        CancelScheduledSeek();
        if (_position >= _duration) SetPosition(0);
        if (!_started || _session.State != VLCState.Paused)
        {
            _session.SetRendering(false);
            _startPosition = _position;
            if (!_session.Play())
            {
                ShowPlaybackError();
                return;
            }
            _started = true;
            _starting = true;
        }
        else
        {
            _session.Seek(_position);
            _session.SetRendering(true);
            _session.Resume();
        }
        _model?.SetPreviewPosition(TimeSpan.FromMilliseconds(_position), isPlayback: true);
        _playing = true;
        SetPlayButton();
    }

    private void PausePlayback()
    {
        if (_session == null) return;
        _playing = false;
        _session.SetRendering(false);
        if (!_starting) _session.Pause();
        SetPlayButton();
    }

    private void PreviewPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!_playing || e.GetCurrentPoint(Preview).Properties.PointerUpdateKind != PointerUpdateKind.LeftButtonPressed) return;
        PausePlayback();
        SetPosition(_position);
        SchedulePreviewSeek();
        e.Handled = true;
    }

    private void TimelineChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        if (_updatingTimeline || _session == null) return;
        if (_playing) PausePlayback();
        _position = (long)Math.Clamp(e.NewValue, 0, _duration);
        if (_restartPosition.HasValue) _restartPosition = _position >= _duration ? 0 : _position;
        _model?.SetPreviewPosition(TimeSpan.FromMilliseconds(_position));
        UpdateTimeText();
        SchedulePreviewSeek();
    }

    private void SchedulePreviewSeek()
    {
        _seekGeneration++;
        _seekTimer.Stop();
        _model?.CancelPreviewRequest();
        _model?.SetPreviewSeeking(true);
        PlaybackStatus.Text = DictionaryResource.GetString("DelogoPreviewLoading", "Loading preview…");
        _seekTimer.Start();
    }

    private void CancelScheduledSeek()
    {
        _seekGeneration++;
        _seekTimer.Stop();
        _model?.CancelPreviewRequest();
        _model?.SetPreviewSeeking(false);
        if (PlaybackStatus.Text == DictionaryResource.GetString("DelogoPreviewLoading", "Loading preview…"))
            PlaybackStatus.Text = string.Empty;
    }

    private void SeekTimerTick(object? sender, EventArgs e)
    {
        _seekTimer.Stop();
        if (_session == null || _model == null)
        {
            CancelScheduledSeek();
            return;
        }
        var target = _position;
        if (_starting) _startPosition = target;
        else if (_started) _session.Seek(target);
        _model.ObservePreviewTask(SeekPreviewAndSyncPositionAsync(target, _seekGeneration), "SeekPreview");
    }

    private async Task SeekPreviewAndSyncPositionAsync(long target, int generation)
    {
        var model = _model;
        if (model == null) return;
        try
        {
            var retryEarlier = _duration > 0 && _duration - target <= 5000;
            var actual = await model.SeekPreviewAsync(TimeSpan.FromMilliseconds(target), retryEarlier).ConfigureAwait(true);
            if (actual == null || _closed || _model != model || _playing || model.IsDelogoRunning || _position != target) return;
            var actualMilliseconds = (long)actual.Value.TotalMilliseconds;
            if (actualMilliseconds == target) return;
            SetPosition(actualMilliseconds);
            if (_started && !_starting) _session?.Seek(actualMilliseconds);
        }
        finally
        {
            if (!_closed && _model == model && generation == _seekGeneration)
            {
                model.SetPreviewSeeking(false);
                if (PlaybackStatus.Text == DictionaryResource.GetString("DelogoPreviewLoading", "Loading preview…"))
                    PlaybackStatus.Text = string.Empty;
            }
        }
    }

    private void PlaybackTimerTick(object? sender, EventArgs e)
    {
        if (_session == null) return;
        if (_session.State == VLCState.Error)
        {
            _playbackTimer.Stop();
            _playing = false;
            SetPlayButton();
            ShowPlaybackError();
            return;
        }

        if (_starting && _session.IsPlaying)
        {
            _session.Seek(_startPosition);
            _starting = false;
            if (_playing) _session.SetRendering(true);
            else _session.Pause();
        }
        if (_playing && !_starting)
        {
            if (_session.State == VLCState.Ended)
            {
                _playing = false;
                _session.SetRendering(false);
                _restartPosition = 0;
                SetPosition(_duration);
                SetPlayButton();
                SchedulePreviewSeek();
            }
            else SetPosition(_session.Position, isPlayback: true);
        }
    }

    private void SetPosition(long milliseconds, bool isPlayback = false)
    {
        _position = Math.Clamp(milliseconds, 0, _duration);
        _updatingTimeline = true;
        Timeline.Value = _position;
        _updatingTimeline = false;
        _model?.SetPreviewPosition(TimeSpan.FromMilliseconds(_position), isPlayback);
        UpdateTimeText();
    }

    private void UpdateTimeText() => TimeText.Text = $"{FormatTime(_position, true)} / {FormatTime(_duration, false)}";

    private static string FormatTime(long milliseconds, bool showMilliseconds)
    {
        var time = TimeSpan.FromMilliseconds(milliseconds);
        var wholeSeconds = time.TotalHours >= 1
            ? $"{(long)time.TotalHours:00}:{time.Minutes:00}:{time.Seconds:00}"
            : $"{time.Minutes:00}:{time.Seconds:00}";
        return showMilliseconds ? $"{wholeSeconds}.{time.Milliseconds:000}" : wholeSeconds;
    }

    private void SetPlayButton() => PlayPauseButton.Content = _playing
        ? DictionaryResource.GetString("DelogoPause", "❚❚ Pause")
        : DictionaryResource.GetString("DelogoPlay", "▶ Play");

    private void ShowPlaybackError() => PlaybackStatus.Text = DictionaryResource.GetString(
        "DelogoPlaybackFailed", "The video or timeline could not be loaded.");

    private void RetireSession()
    {
        var previous = _session;
        _session = null;
        if (previous != null) _model?.ObservePreviewTask(previous.CloseAsync(), "ClosePlayback");
    }

    private void ZoomInClick(object? sender, RoutedEventArgs e) => Preview.ChangeZoom(1.25);
    private void ZoomOutClick(object? sender, RoutedEventArgs e) => Preview.ChangeZoom(0.8);
    private void FitClick(object? sender, RoutedEventArgs e) => Preview.ResetZoom();

    private void ToolSelectionChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property != ToggleButton.IsCheckedProperty || _model == null) return;
        CancelAssistSelection();
        UpdateMaskInteraction();
    }

    private void UpdateMaskInteraction()
    {
        var brush = MaskPaintMode.IsChecked == true;
        var eraser = MaskEraseMode.IsChecked == true;
        Preview.AssistSelectionEnabled = AssistMode.IsChecked == true && _model?.CanEditWatermark == true;
        Preview.MaskPaintingEnabled = (brush || eraser) && _model?.CanEditWatermark == true;
        Preview.MaskEraseEnabled = MaskEraseMode.IsChecked == true;
        Preview.ShowWatermarkRect = RectangleMode.IsChecked == true;
        BrushControls.IsVisible = brush || eraser;
        ToolHint.Text = AssistMode.IsChecked == true
            ? DictionaryResource.GetString("DelogoToolAssistHint", "Drag a box around the watermark to select it automatically. Refine with the brush or eraser.")
            : brush
            ? DictionaryResource.GetString("DelogoToolBrushHint", "Paint over the watermark. Use the wheel to zoom; right-drag or hold Space and drag to move.")
            : eraser ? DictionaryResource.GetString("DelogoToolEraseHint", "Erase extra paint. Use the wheel to zoom; right-drag or hold Space and drag to move.")
            : DictionaryResource.GetString("DelogoToolHint", "Drag to select the watermark. Use the wheel to zoom; right-drag or hold Space and drag to move.");
        if (RectangleMode.IsChecked == true)
            ToolHint.Text += " " + DictionaryResource.GetString("DelogoRectangleFixedHint", "The rectangle stays fixed for the entire video; it will not follow a moving watermark.");
        ToolHint.Text += " " + DictionaryResource.GetString("DelogoEdgePanHint", "When zoomed in, move the pointer near an edge to pan slowly. Panning pauses while drawing.");
        ToolHint.Text += " " + DictionaryResource.GetString("DelogoKeyboardPanHint", "Hold W, A, S or D to move the view.");
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (_model?.HasPreview == true && e.Source is not TextBox &&
            e.KeyModifiers == KeyModifiers.None && Preview.SetKeyboardPanKey(e.Key, true))
        {
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Space && _pointerOverPreview && _model?.HasPreview == true)
        {
            if (!_spacePanActive) { _spacePanActive = true; Preview.SetTemporaryPan(true); }
            e.Handled = true;
            return;
        }
        base.OnKeyDown(e);
    }

    protected override void OnKeyUp(KeyEventArgs e)
    {
        if (Preview.SetKeyboardPanKey(e.Key, false))
        {
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Space && _spacePanActive)
        {
            _spacePanActive = false;
            Preview.SetTemporaryPan(false);
            e.Handled = true;
            return;
        }
        base.OnKeyUp(e);
    }

    private void PreviewDeactivated(object? sender, EventArgs e)
    {
        Preview.StopKeyboardPan();
        _spacePanActive = false;
        Preview.SetTemporaryPan(false);
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        if (DetailsScroll != null) DetailsScroll.MaxHeight = Math.Clamp(e.NewSize.Height * .32, 90, 245);
    }

    private void MaskSizeChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        if (Preview != null) Preview.MaskBrushSize = e.NewValue;
    }

    private void PaintedMaskChanged(object? sender, EventArgs e)
    {
        CancelAssistSelection();
        if (_restoringPaintedMask || _model == null) return;
        var mask = Preview.GetPaintedMask();
        if (mask == null)
        {
            _model.ClearPaintedMask();
            MaskStatus.Text = string.Empty;
        }
        else if (_model.TakePaintedMaskSnapshot(mask))
        {
            MaskStatus.Text = DictionaryResource.GetString("DelogoMaskActive", "Painted mask applied at a fixed position for the whole video.");
        }
        else
        {
            _model.ClearPaintedMask();
            MaskStatus.Text = DictionaryResource.GetString("DelogoMaskEmpty", "Paint the watermark before applying.");
        }
    }

    private void ClearMaskClick(object? sender, RoutedEventArgs e)
    {
        Preview.ClearPaintedMask();
        _model?.ClearPaintedMask();
        MaskStatus.Text = string.Empty;
    }

    private void AssistSelectionStarted(object? sender, EventArgs e) => CancelAssistSelection();

    private void AssistSelectionCompleted(object? sender, Rect selection)
    {
        _model?.ObservePreviewTask(ApplyAssistSelectionAsync(selection), "AssistSelection");
    }

    private void CancelAssistSelection()
    {
        _assistGeneration++;
        var cancellation = _assistCancellation;
        _assistCancellation = null;
        if (cancellation == null) return;
        cancellation.Cancel();
        if (!_closed) MaskStatus.Text = string.Empty;
    }

    private async Task ApplyAssistSelectionAsync(Rect selection)
    {
        var model = _model;
        if (model?.CanEditWatermark != true || model.Source is not Bitmap source || AssistMode.IsChecked != true) return;
        CancelAssistSelection();
        var generation = _assistGeneration;
        var revision = model.FrameRevision;
        var sourceKey = model.MaskSourceKey;
        try
        {
            var size = source.PixelSize;
            var x = Math.Clamp((int)Math.Floor(selection.X), 0, size.Width - 1);
            var y0 = Math.Clamp((int)Math.Floor(selection.Y), 0, size.Height - 1);
            var right = Math.Clamp((int)Math.Ceiling(selection.Right), x + 1, size.Width);
            var bottom = Math.Clamp((int)Math.Ceiling(selection.Bottom), y0 + 1, size.Height);
            var region = new PixelRect(x, y0, right - x, bottom - y0);
            if (!WatermarkAssist.IsSupportedRegion(region.Width, region.Height))
            {
                MaskStatus.Text = (long)region.Width * region.Height > WatermarkAssist.MaxRegionPixels
                    ? DictionaryResource.GetString("DelogoAssistRegionTooLarge", "The selection is too large. Draw a smaller box around the watermark.")
                    : DictionaryResource.GetString("DelogoAssistNotFound", "Could not identify the watermark. Draw a tighter box or use the brush.");
                return;
            }
            var pixels = FrameRegionSnapshot.CopyBgra(source, region);
            MaskStatus.Text = DictionaryResource.GetString("DelogoAssistWorking", "Selecting watermark…");
            using var cancellation = new CancellationTokenSource();
            _assistCancellation = cancellation;
            byte[]? result;
            try
            {
                result = await Task.Run(() => WatermarkAssist.Detect(pixels, region.Width, region.Height,
                    checked(region.Width * 4), 0, 0, region.Width, region.Height, cancellation.Token), cancellation.Token).ConfigureAwait(true);
            }
            finally
            {
                if (ReferenceEquals(_assistCancellation, cancellation)) _assistCancellation = null;
            }
            if (_closed || generation != _assistGeneration) return;
            if (model != _model || !model.CanEditWatermark || model.FrameRevision != revision ||
                model.MaskSourceKey != sourceKey || AssistMode.IsChecked != true)
            {
                MaskStatus.Text = string.Empty;
                return;
            }
            if (result == null)
            {
                MaskStatus.Text = DictionaryResource.GetString("DelogoAssistNotFound", "Could not identify the watermark. Draw a tighter box or use the brush.");
                return;
            }
            var combined = Preview.GetPaintedMask()?.Pixels ?? new byte[checked(size.Width * size.Height)];
            for (var row = 0; row < region.Height; row++)
                for (var col = 0; col < region.Width; col++)
                    if (result[row * region.Width + col] != 0)
                        combined[(region.Y + row) * size.Width + region.X + col] = 255;
            Preview.SetPaintedMask(size.Width, size.Height, combined);
            MaskPaintMode.IsChecked = true;
            MaskStatus.Text = DictionaryResource.GetString("DelogoAssistReady", "Selection added. Refine it with the brush or eraser.");
        }
        catch (OperationCanceledException) when (generation != _assistGeneration || _closed)
        {
            return;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or NotSupportedException or OverflowException or OutOfMemoryException)
        {
            Trace.TraceError("Could not select watermark: {0}", ex.GetType().Name);
            if (!_closed && generation == _assistGeneration)
                MaskStatus.Text = DictionaryResource.GetString("DelogoAssistNotFound", "Could not identify the watermark. Draw a tighter box or use the brush.");
        }
    }

    private void PreviewMaskClick(object? sender, RoutedEventArgs e)
    {
        if (_model != null) _model.ObservePreviewTask(WithWindowCancellationAsync(ShowMaskedPreviewAsync), "MaskedPreview");
    }

    private async Task ShowMaskedPreviewAsync(CancellationToken cancellationToken)
    {
        if (_model == null) return;
        try
        {
            var result = await _model.CreateMaskedPreviewAsync(cancellationToken).ConfigureAwait(true);
            if (result == null) return;
            var originalStream = result.Value.Before;
            var repairedStream = result.Value.After;
            await using var originalLease = originalStream.ConfigureAwait(true);
            await using var repairedLease = repairedStream.ConfigureAwait(true);
            if (_closed) return;
            originalStream.Position = 0;
            repairedStream.Position = 0;
            OpenComparisonDialog(originalStream, repairedStream,
                DictionaryResource.GetString("DelogoMaskPreview", "Preview repair"),
                DictionaryResource.GetString("DelogoMaskPreviewHelp", "Preview checks this frame only. Covered text may not be restored."));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            Trace.TraceError("Could not preview painted-mask repair: {0}", ex.GetType().Name);
            if (!_closed) MaskStatus.Text = DelogoViewModel.PreviewFailureMessage(ex);
        }
    }

    private async Task WithWindowCancellationAsync(Func<CancellationToken, Task> operation)
    {
        using var cancellation = new CancellationTokenSource();
        void CancelOnClose(object? sender, EventArgs args) => cancellation.Cancel();
        Closed += CancelOnClose;
        try
        {
            if (!_closed) await operation(cancellation.Token).ConfigureAwait(true);
        }
        finally { Closed -= CancelOnClose; }
    }

    private void OpenComparisonDialog(Stream before, Stream after, string title, string help)
    {
        var original = new Bitmap(before);
        Bitmap? repaired = null;
        var transferred = false;
        try
        {
            repaired = new Bitmap(after);
            var panels = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*"), ColumnSpacing = 8 };
            panels.Children.Add(CreateComparisonPanel(DictionaryResource.GetString("DelogoMaskOriginal", "Original frame"), original, out var leftScroll));
            var resultPanel = CreateComparisonPanel(DictionaryResource.GetString("DelogoMaskResult", "Repair preview"), repaired, out var rightScroll);
            Grid.SetColumn(resultPanel, 1);
            panels.Children.Add(resultPanel);
            var content = new StackPanel { Margin = new Thickness(12), Spacing = 8 };
            content.Children.Add(new TextBlock { Text = help, TextWrapping = TextWrapping.Wrap });
            content.Children.Add(panels);
            var dialog = new Window { Title = title, Width = 1100, Height = 650, Content = content, WindowStartupLocation = WindowStartupLocation.CenterOwner };
            var origin = PaintedMaskOrigin();
            dialog.Opened += (_, _) => Dispatcher.UIThread.Post(() => { leftScroll.Offset = origin; rightScroll.Offset = origin; }, DispatcherPriority.Loaded);
            var ownedRepaired = repaired;
            dialog.Closed += (_, _) => { original.Dispose(); ownedRepaired.Dispose(); };
            dialog.Show(this);
            transferred = true;
        }
        finally
        {
            if (!transferred) { original.Dispose(); repaired?.Dispose(); }
        }
    }

    private Vector PaintedMaskOrigin()
    {
        if (_model?.GetPaintedMask() is not { } mask) return default;
        var minX = mask.Width;
        var minY = mask.Height;
        for (var y = 0; y < mask.Height; y++)
            for (var x = 0; x < mask.Width; x++)
                if (mask.Pixels[y * mask.Width + x] != 0) { minX = Math.Min(minX, x); minY = Math.Min(minY, y); }
        return new Vector(Math.Max(0, minX - 80), Math.Max(0, minY - 80));
    }

    private static StackPanel CreateComparisonPanel(string label, Bitmap image, out ScrollViewer scroll)
    {
        var panel = new StackPanel { Spacing = 6 };
        panel.Children.Add(new TextBlock { Text = label });
        scroll = new ScrollViewer
        {
            Height = 500,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = new Image { Source = image, Stretch = Stretch.None, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left }
        };
        panel.Children.Add(scroll);
        return panel;
    }

}
